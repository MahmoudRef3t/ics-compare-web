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
        IReadOnlySet<string> nonEmptyTables)
    {
        var list = chosen.ToList();
        var findings = new List<Finding>();
        var blockedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (index, st) in list)
        {
            if (!IsNotNullColumnAdd(st.Text, out var table)) continue;
            if (!nonEmptyTables.Contains(table)) continue;
            var column = ColumnNameOf(st.Text) ?? "the column";
            findings.Add(new Finding(index, st.ObjectName,
                $"{column} is added NOT NULL and {table} already holds rows, so the server will refuse it. " +
                "Add it nullable or with a default, fill it, then make it NOT NULL, or run this one by hand."));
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

    /// <summary>Which of these tables already hold rows, asked of the target itself.</summary>
    public static async Task<IReadOnlySet<string>> NonEmptyTablesAsync(
        ConnectionRequest target, IEnumerable<string> tables, CancellationToken ct = default)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wanted = tables.Select(Normalize).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0) return found;

        await using var conn = await SqlSession.OpenAsync(target.Build(), ct);
        foreach (var table in wanted)
        {
            var (schema, name) = Split(table);
            if (schema == null) continue;
            var sql = $"SELECT TOP (1) 1 FROM {Quote(schema)}.{Quote(name)}";
            SqlGuard.AssertReadOnly(sql);
            try
            {
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 15 };
                var got = await cmd.ExecuteScalarAsync(ct);
                if (got != null) found.Add(table);
            }
            catch (SqlException)
            {
                // a table that cannot be read (permissions, or gone since the compare) is treated as
                // holding rows: refusing to run the statement is the safe answer
                found.Add(table);
            }
        }
        return found;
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
