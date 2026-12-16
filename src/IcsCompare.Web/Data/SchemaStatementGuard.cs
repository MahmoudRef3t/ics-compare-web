namespace IcsCompare.Web.Data;

/// <summary>
/// The sync stage will only run statements this program produced itself, and only if the statement
/// verb is schema DDL. Anything else throws before a connection is opened.
/// </summary>
public static class SchemaStatementGuard
{
    private static readonly HashSet<string> AllowedVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "CREATE", "ALTER", "DROP", "GRANT", "DENY", "REVOKE", "ENABLE", "DISABLE"
    };

    /// <summary>Reads the first word of a statement, skipping leading line and block comments.</summary>
    public static string FirstVerb(string sql)
    {
        var text = sql ?? "";
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i + 1 < text.Length && text[i] == '-' && text[i + 1] == '-')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                continue;
            }
            break;
        }
        var start = i;
        while (i < text.Length && (char.IsLetter(text[i]) || text[i] == '_')) i++;
        return text[start..i].ToUpperInvariant();
    }

    /// <summary>Throws unless the text is one the comparison generated and starts with a schema verb.</summary>
    public static void AssertGenerated(string sql, IReadOnlyCollection<string> generated)
    {
        if (string.IsNullOrWhiteSpace(sql))
            throw new InvalidOperationException("An empty statement cannot be run.");
        if (!generated.Contains(sql, StringComparer.Ordinal))
            throw new InvalidOperationException("A statement that this comparison did not generate will not be run.");
        var verb = FirstVerb(sql);
        if (!AllowedVerbs.Contains(verb))
            throw new InvalidOperationException($"'{verb}' is not a schema statement, so it will not be run.");
    }
}
