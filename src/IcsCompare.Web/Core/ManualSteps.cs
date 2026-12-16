using System.Text.RegularExpressions;
using IcsCompare.Web.Data;
using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Core;

/// <summary>
/// The statements that cannot be run as generated, found before the run instead of during it.
/// The one that matters in practice: a column added NOT NULL to a table that already holds rows is
/// refused by SQL Server, and the DEFAULT that would have satisfied it comes as its own statement
/// afterwards, so the whole group fails. It is marked here, kept unticked, and explained, because the
/// fix is a decision only the owner can make - backfill the column, or give it a default, or leave it
/// nullable. None of those is the tool's to choose.
/// </summary>
public static class ManualSteps
{
    public sealed record Finding(int Index, string ObjectName, string Why);

    private static readonly Regex ColumnAdd = new(
        @"^\s*ALTER\s+TABLE\s+(?<table>(?:\[[^\]]+\]|\w+)\.(?:\[[^\]]+\]|\w+))\s+ADD\s+(?<rest>[\s\S]+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AddColumnName = new(
        @"^\s*(?:\[(?<name>[^\]]+)\]|(?<name>\w+))",
        RegexOptions.Compiled);

    /// <summary>True when the text adds a column that cannot be null, and carries no default of its own.</summary>
    public static bool IsNotNullColumnAdd(string? text, out string table)
    {
        table = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = ColumnAdd.Match(text);
        if (!m.Success) return false;
        var rest = m.Groups["rest"].Value;
        // ADD CONSTRAINT / ADD PRIMARY KEY / ADD INDEX are not column adds
        if (Regex.IsMatch(rest, @"^\s*(CONSTRAINT|PRIMARY|UNIQUE|FOREIGN|CHECK|INDEX)\b", RegexOptions.IgnoreCase)) return false;
        if (!Regex.IsMatch(rest, @"\bNOT\s+NULL\b", RegexOptions.IgnoreCase)) return false;
        // a default written into the same statement is what makes a NOT NULL add possible
        if (Regex.IsMatch(rest, @"\bDEFAULT\b", RegexOptions.IgnoreCase)) return false;
        table = Normalize(m.Groups["table"].Value);
        return true;
    }

    /// <summary>The bare column name of an add-column statement, for the sentence shown to the user.</summary>
    public static string? ColumnNameOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = ColumnAdd.Match(text);
        if (!m.Success) return null;
        var n = AddColumnName.Match(m.Groups["rest"].Value);
        return n.Success ? n.Groups["name"].Value : null;
    }

    /// <summary>
    /// Marks the statements that need a hand, and the statements on the same table that would fail
    /// behind them. Pure, so it can be tested without a server.
    /// </summary>
    public static IReadOnlyList<Finding> Find(
        IEnumerable<(int Index, ScriptStatement Statement)> chosen,
        IReadOnlySet<string> nonEmptyTables,
        IReadOnlyDictionary<string, string>? unknownWhy = null)
    {
        var list = chosen.ToList();
        var findings = new List<Finding>();
        var blockedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (index, st) in list)
        {
            if (!IsNotNullColumnAdd(st.Text, out var table)) continue;
            if (!nonEmptyTables.Contains(table)) continue;
            var column = ColumnNameOf(st.Text) ?? "the column";
            var why = unknownWhy != null && unknownWhy.TryGetValue(table, out var unknown)
                ? $"{column} is added NOT NULL and {table} could not be checked for rows on the target ({unknown}), " +
                  "so the server may refuse it. Add it nullable or with a default, fill it, then make it NOT NULL, " +
                  "or run this one by hand."
                : $"{column} is added NOT NULL and {table} already holds rows, so the server will refuse it. " +
                  "Add it nullable or with a default, fill it, then make it NOT NULL, or run this one by hand.";
            findings.Add(new Finding(index, st.ObjectName, why));
            blockedTables.Add(table);
        }

        // the statements that follow on the same table fail behind it: the default that would have
        // satisfied the column, the index built on it, the constraint that depends on it
        var already = findings.Select(f => f.Index).ToHashSet();
        foreach (var (index, st) in list)
        {
            if (already.Contains(index)) continue;
            if (!blockedTables.Contains(Normalize(st.ObjectName))) continue;
            findings.Add(new Finding(index, st.ObjectName,
                "it belongs to a table where a column is added NOT NULL, so it fails behind that statement. " +
                "Run it after the column is in place."));
        }
        return findings.OrderBy(f => f.Index).ToList();
    }

    /// <summary>What the catalog says about one table's rows: true, false, or null when it cannot say.</summary>
    public sealed record TableRows(string Table, bool? HasRows, string? Why);

    /// <summary>
    /// Which of these tables already hold rows, answered from the catalog alone.
    /// The product reads schema and never rows, and SqlGuard enforces that, so the question is put to
    /// sys.partitions - the row count of the heap or the clustered index - rather than by selecting a
    /// row from the table. Where the catalog cannot answer (no such table, no permission, a view) the
    /// answer is null, "unknown", never "empty": unknown has to hold the statement back, because
    /// running it on a table that does hold rows is what the server refuses.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, TableRows>> TableRowStatesAsync(
        ConnectionRequest target, IEnumerable<string> tables, CancellationToken ct = default)
    {
        var wanted = tables.Select(Normalize).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var states = new Dictionary<string, TableRows>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return states;

        SqlConnection? conn = null;
        try
        {
            conn = await SqlSession.OpenAsync(target.Build(), ct);
        }
        catch (Exception e)
        {
            // the target cannot be reached at all: every table is unknown, and the caller still gets
            // an answer instead of an exception
            foreach (var t in wanted) states[t] = new TableRows(t, null, "the target could not be read: " + Short(e.Message));
            return states;
        }

        await using (conn)
        {
            foreach (var table in wanted)
            {
                var (schema, name) = Split(table);
                if (schema == null)
                {
                    states[table] = new TableRows(table, null, "the table name could not be split into schema and name");
                    continue;
                }
                states[table] = await ProbeAsync(conn, table, schema, name, ct);
            }
        }
        return states;
    }

    /// <summary>
    /// One probe, never throwing. Any failure here is answered as "unknown" for that one table, so a
    /// refused or failing probe can never abort a compare or a run.
    /// </summary>
    private static async Task<TableRows> ProbeAsync(SqlConnection conn, string table, string schema, string name, CancellationToken ct)
    {
        const string sql = @"
SELECT SUM(p.[rows])
FROM sys.partitions AS p
INNER JOIN sys.tables AS t ON t.[object_id] = p.[object_id]
INNER JOIN sys.schemas AS s ON s.[schema_id] = t.[schema_id]
WHERE s.[name] = @schema AND t.[name] = @name AND p.[index_id] IN (0, 1)";
        try
        {
            SqlGuard.AssertReadOnly(sql);
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@name", name);
            var got = await cmd.ExecuteScalarAsync(ct);
            if (got == null || got is DBNull)
                return new TableRows(table, null, "the catalog has no rows figure for it, so it may be a view or it may not exist");
            var rows = Convert.ToInt64(got);
            return rows > 0
                ? new TableRows(table, true, null)
                : new TableRows(table, false, null);
        }
        catch (Exception e)
        {
            return new TableRows(table, null, "the catalog could not answer: " + Short(e.Message));
        }
    }

    /// <summary>
    /// The tables a NOT NULL column add must be held back on: those that hold rows, and those the
    /// catalog could not answer for. Never throws.
    /// </summary>
    public static async Task<IReadOnlySet<string>> NonEmptyTablesAsync(
        ConnectionRequest target, IEnumerable<string> tables, CancellationToken ct = default)
    {
        var states = await TableRowStatesAsync(target, tables, ct);
        return new HashSet<string>(states.Where(kv => kv.Value.HasRows != false).Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The reasons behind an "unknown" answer, keyed by table, for the sentence shown to the user.</summary>
    public static IReadOnlyDictionary<string, string> UnknownReasons(IReadOnlyDictionary<string, TableRows> states)
        => states.Where(kv => kv.Value.HasRows == null)
                 .ToDictionary(kv => kv.Key, kv => kv.Value.Why ?? "the catalog could not answer for it", StringComparer.OrdinalIgnoreCase);

    private static string Short(string message)
    {
        var m = (message ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return m.Length > 140 ? m[..140] + "..." : m;
    }

    private static (string? Schema, string? Name) Split(string table)
    {
        var dot = table.IndexOf('.');
        if (dot <= 0 || dot == table.Length - 1) return (null, null);
        return (table[..dot], table[(dot + 1)..]);
    }

    public static string Normalize(string? table)
    {
        var t = (table ?? "").Trim();
        t = t.Replace("[", "").Replace("]", "");
        return t.ToLowerInvariant();
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
}
