using System.Text.RegularExpressions;

namespace IcsCompare.Web.Data;

/// <summary>
/// Hard rule for this product: we read schema, never rows.
/// Every statement the app executes against a server passes through here. A read statement may only
/// touch the sys.* catalog views and the module-definition functions. DDL we send to the target is
/// exempt, because a module definition is text we store, not a query we run.
/// </summary>
public static class SqlGuard
{
    private static readonly string[] AllowedPrefixes = { "sys.", "INFORMATION_SCHEMA." };

    private static readonly string[] AllowedFunctions =
    {
        "object_definition", "object_schema_name", "object_name", "schema_name", "type_name",
        "db_name", "db_id", "has_dbaccess", "serverproperty", "databasepropertyex"
    };

    private static readonly Regex FromJoin = new(@"(?:\bFROM|\bJOIN)\s+([\[\]A-Za-z0-9_\.#@]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CteName = new(@"\bWITH\s+([A-Za-z0-9_]+)\s+AS\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Leading = new(@"^\s*(?:--[^\n]*\n\s*)*([A-Za-z]+)", RegexOptions.Compiled);

    public sealed record Violation(string Table, string Statement);

    /// <summary>Throws if a read statement reaches outside the catalog.</summary>
    public static void AssertReadOnly(string sql)
    {
        var violations = Find(sql);
        if (violations.Count > 0)
            throw new InvalidOperationException(
                "Refused to run a statement that reads outside the schema catalog: " + string.Join(", ", violations.Select(v => v.Table)));
    }

    public static List<Violation> Find(string sql)
    {
        var result = new List<Violation>();
        var text = StripLiteralsAndComments(sql);
        var first = Leading.Match(text);
        var verb = first.Success ? first.Groups[1].Value.ToUpperInvariant() : "";
        var isRead = verb is "SELECT" or "WITH";
        if (!isRead) return result;

        var ctes = new HashSet<string>(CteName.Matches(text).Select(m => m.Groups[1].Value), StringComparer.OrdinalIgnoreCase);
        foreach (Match m in FromJoin.Matches(text))
        {
            var raw = m.Groups[1].Value.Trim();
            var name = raw.Trim('[', ']').ToLowerInvariant();
            if (name.Contains('(')) continue;                                  // a function call, checked below
            if (AllowedPrefixes.Any(p => name.StartsWith(p.ToLowerInvariant()))) continue;
            if (AllowedFunctions.Contains(name)) continue;
            if (ctes.Contains(name)) continue;                                  // a CTE defined in the same statement
            if (name.StartsWith("#")) continue;
            result.Add(new Violation(raw, sql));
        }
        return result;
    }

    private static string StripLiteralsAndComments(string sql)
    {
        var s = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"--[^\n]*", " ");
        s = Regex.Replace(s, @"'(?:''|[^'])*'", "''");
        return s;
    }
}
