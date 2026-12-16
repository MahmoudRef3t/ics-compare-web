using System.Security.Cryptography;
using System.Text;

namespace IcsCompare.Web.Core;

public enum ObjectKind { Table, View, Procedure, Function, Trigger, Sequence, Synonym, Permission }

public enum DiffStatus { Same, Different, OnlyInSource, OnlyInTarget, Failed }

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
    /// Normalised text used for comparison.
    public string? Normalized { get; set; }
    public string Hash { get; set; } = "";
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
        Normalized = TextNormalizer.Normalize(raw, ignoreFormatting);
        Hash = TextNormalizer.Hash(ignoreFormatting ? TextNormalizer.Flatten(raw) : Normalized);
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
    public int Same, Different, OnlyInSource, OnlyInTarget, Failed;
    public int Total => Same + Different + OnlyInSource + OnlyInTarget + Failed;
    public void Add(DiffStatus s)
    {
        switch (s)
        {
            case DiffStatus.Same: Same++; break;
            case DiffStatus.Different: Different++; break;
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
        bool inLiteral = false;
        bool pendingSpace = false;
        foreach (var c in s)
        {
            if (inLiteral)
            {
                sb.Append(c);
                if (c == '\'') inLiteral = false;
                continue;
            }
            if (c == '\'') { if (pendingSpace && sb.Length > 0) sb.Append(' '); pendingSpace = false; sb.Append(c); inLiteral = true; continue; }
            if (char.IsWhiteSpace(c)) { pendingSpace = true; continue; }
            if (pendingSpace && sb.Length > 0) sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Collapse(string line)
    {
        line = line.Trim();
        var sb = new StringBuilder(line.Length);
        bool inLiteral = false;
        bool pendingSpace = false;
        foreach (var c in line)
        {
            if (inLiteral)
            {
                sb.Append(c);
                if (c == '\'') inLiteral = false;
                continue;
            }
            if (c == '\'') { if (pendingSpace && sb.Length > 0) sb.Append(' '); pendingSpace = false; sb.Append(c); inLiteral = true; continue; }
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
