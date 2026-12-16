using System.Security.Cryptography;
using System.Text;

namespace IcsCompare.Web.Core;

public enum ObjectKind { Table, View, Procedure, Function, Trigger, Sequence, Synonym, Permission }

public enum DiffStatus { Same, Different, FormattingOnly, OnlyInSource, OnlyInTarget, Failed }

public enum FacetStatus { Same, Added, Removed, Changed }

public sealed class SchemaObject
{
    public required ObjectKind Kind { get; init; }
    public required string Schema { get; init; }
    public required string Name { get; init; }

    public string DisplayName => Schema + "." + Name;
    public string Key => SchemaKey(Kind, Schema, Name);

    /// Raw text of a code object (procedure, view, function, trigger), as the server returned it.
    public string? Definition { get; set; }
    /// Normalised text used for comparison: layout removed outside literals, so two modules that
    /// differ only in formatting compare equal.
    public string? Normalized { get; set; }
    /// The same text with its layout kept (line endings normalised, trailing blanks trimmed).
    /// This is what the panes show, and it is what tells a formatting-only difference from none.
    public string? Exact { get; set; }
    /// The normalised text with every run of whitespace outside literals collapsed, newlines
    /// included. The comparison decides on this string itself, not on a hash of it.
    public string? Flat { get; set; }
    public string Hash { get; set; } = "";
    /// Hash of the exact text: equal when the object is the same down to its layout.
    public string HashExact { get; set; } = "";
    /// Set when the object could not be read. It is then reported as Failed, never as Same.
    public string? Error { get; set; }
    /// True when the server marks the object as shipped by SQL Server. Such an object is still read,
    /// because a real object can carry that flag and hiding it would make the comparison claim it is
    /// missing from the target.
    public bool IsMsShipped { get; init; }
    /// Extra scalar facts shown in the header (e.g. "disabled" for a trigger).
    public Dictionary<string, string> Notes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// Named comparable parts. Code objects use the single facet "definition";
    /// tables use one facet per column, index, key and constraint.
    public Dictionary<string, string> Facets { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// Group each facet belongs to, for the property grid.
    public Dictionary<string, string> FacetGroups { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// Ordinal for facets where position matters (columns). Never part of the compared text.
    public Dictionary<string, int> FacetOrder { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// Objects this one refers to, as "schema.name" lower-cased, from sys.sql_expression_dependencies.
    /// The script is ordered by these so a dependent object is never created before what it needs.
    public List<string> DependsOn { get; } = new();

    public void SetDefinition(string raw, bool ignoreFormatting)
    {
        Definition = raw;
        Exact = TextNormalizer.Normalize(raw, false);
        HashExact = TextNormalizer.Hash(Exact);
        Flat = TextNormalizer.Flatten(raw);
        Normalized = TextNormalizer.Normalize(raw, ignoreFormatting);
        Hash = TextNormalizer.Hash(ignoreFormatting ? Flat : Normalized);
        Facets["definition"] = Normalized;
        FacetGroups["definition"] = "Definition";
    }

    public static string SchemaKey(ObjectKind kind, string schema, string name) => kind + "|" + schema + "|" + name;
}

public sealed class ReadStats
{
    public long CountPhaseMs { get; set; }
    public long ReadPhaseMs { get; set; }
    public int ObjectsRead { get; set; }
    public int ObjectsFailed { get; set; }
    public int Batches { get; set; }
    public int Bytes { get; set; }
}

public sealed class DatabaseSnapshot
{
    public string Server { get; init; } = "";
    public string Database { get; init; } = "";
    public int MajorVersion { get; init; }
    public Dictionary<string, SchemaObject> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ReadStats Stats { get; } = new();
    public DateTime CompletedUtc { get; set; }

    public IEnumerable<SchemaObject> OfKind(ObjectKind kind) => Objects.Values.Where(o => o.Kind == kind);

    public int CountOf(ObjectKind kind) => Objects.Values.Count(o => o.Kind == kind);
}

public sealed class FacetDiff
{
    public required string Group { get; init; }
    public required string Name { get; init; }
    public string? SourceText { get; init; }
    public string? TargetText { get; init; }
    public FacetStatus Status { get; init; }
}

public sealed class ObjectDiff
{
    public required ObjectKind Kind { get; init; }
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public DiffStatus Status { get; set; }
    public string Summary { get; set; } = "";
    public string? ErrorSource { get; set; }
    public string? ErrorTarget { get; set; }
    public List<FacetDiff> Facets { get; } = new();
    public Dictionary<string, string> Notes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string DisplayName => Schema + "." + Name;
    public string Key => SchemaObject.SchemaKey(Kind, Schema, Name);
}

public sealed class StatusCounts
{
    public int Same, Different, FormattingOnly, OnlyInSource, OnlyInTarget, Failed;
    /// <summary>
    /// The headline the screen shows: objects that really differ. Formatting only is not one of
    /// them, and this is the only place the number is worked out.
    /// </summary>
    public int Changed => Different + OnlyInSource + OnlyInTarget + Failed;
    /// <summary>Every object compared, once: the four change states, the same ones and formatting only.</summary>
    public int Total => Same + Different + FormattingOnly + OnlyInSource + OnlyInTarget + Failed;
    public void Add(DiffStatus s)
    {
        switch (s)
        {
            case DiffStatus.Same: Same++; break;
            case DiffStatus.Different: Different++; break;
            case DiffStatus.FormattingOnly: FormattingOnly++; break;
            case DiffStatus.OnlyInSource: OnlyInSource++; break;
            case DiffStatus.OnlyInTarget: OnlyInTarget++; break;
            default: Failed++; break;
        }
    }
}

public sealed class ComparisonResult
{
    public required DatabaseSnapshot Source { get; init; }
    public required DatabaseSnapshot Target { get; init; }
    public List<ObjectDiff> Objects { get; } = new();
    public StatusCounts Counts { get; } = new();
    public Dictionary<ObjectKind, StatusCounts> ByKind { get; } = new();
    public long CompareMs { get; set; }

    public StatusCounts For(ObjectKind kind)
    {
        if (!ByKind.TryGetValue(kind, out var c)) { c = new StatusCounts(); ByKind[kind] = c; }
        return c;
    }
}

public static class TextNormalizer
{
    /// Line structure kept, runs of spaces collapsed outside string literals. Used for display and diffing.
    public static string Normalize(string text, bool ignoreFormatting)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = s.Split('\n');
        var sb = new StringBuilder(s.Length);
        var blank = 0;
        foreach (var raw in lines)
        {
            var line = ignoreFormatting ? Collapse(raw) : raw.TrimEnd();
            if (ignoreFormatting && line.Length == 0)
            {
                if (++blank > 1) continue;
            }
            else blank = 0;
            sb.Append(line).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// Everything collapsed to single spaces outside string literals, newlines included.
    /// Two modules that differ only in layout produce the same key.
    public static string Flatten(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(s.Length);
        bool pendingSpace = false;
        for (int i = 0; i < s.Length; i++)
        {
            var end = LiteralEnd(s, i);
            if (end > i)
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                pendingSpace = false;
                sb.Append(s, i, end - i);
                i = end - 1;
                continue;
            }
            var c = s[i];
            if (char.IsWhiteSpace(c)) { pendingSpace = true; continue; }
            if (pendingSpace && sb.Length > 0) sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Where a literal or a quoted identifier ends, starting at i, or -1 when i does not open one.
    /// Inside them every character counts, so whitespace is never touched there: 'a  b' is not
    /// 'a b', and neither is [a  b]. A doubled quote inside a literal is an escaped quote, not the
    /// end of it, so 'it''s' stays one literal.
    /// </summary>
    private static int LiteralEnd(string s, int i)
    {
        var c = s[i];
        if (c == '\'')
        {
            for (int j = i + 1; j < s.Length; j++)
            {
                if (s[j] != '\'') continue;
                if (j + 1 < s.Length && s[j + 1] == '\'') { j++; continue; }
                return j + 1;
            }
            return s.Length;
        }
        if (c == '[')
        {
            var j = s.IndexOf(']', i + 1);
            return j < 0 ? s.Length : j + 1;
        }
        if (c == '"')
        {
            for (int j = i + 1; j < s.Length; j++)
            {
                if (s[j] != '"') continue;
                if (j + 1 < s.Length && s[j + 1] == '"') { j++; continue; }
                return j + 1;
            }
            return s.Length;
        }
        return -1;
    }

    private static string Collapse(string line)
    {
        line = line.Trim();
        var sb = new StringBuilder(line.Length);
        bool pendingSpace = false;
        for (int i = 0; i < line.Length; i++)
        {
            var end = LiteralEnd(line, i);
            if (end > i)
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                pendingSpace = false;
                sb.Append(line, i, end - i);
                i = end - 1;
                continue;
            }
            var c = line[i];
            if (char.IsWhiteSpace(c)) { pendingSpace = true; continue; }
            if (pendingSpace && sb.Length > 0) sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string Hash(string normalized)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes);
    }
}
