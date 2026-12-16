using System.Text;
using System.Text.RegularExpressions;
using IcsCompare.Web.Data;

namespace IcsCompare.Web.Core;

/// <summary>
/// The way back. A run commits each statement on its own, so this lists the inverse of every statement
/// that actually applied: a CREATE is undone by a DROP, an ALTER by putting the target's own previous
/// definition back. A statement whose inverse cannot be worked out from what the tool holds is named as
/// having no automatic undo instead of being quietly left out.
/// </summary>
public static class UndoScript
{
    /// <summary>One line of the undo script: either a statement to run, or the reason there is none.</summary>
    public sealed record Undo(int Index, string Kind, string ObjectName, string? Text, string? Why)
    {
        public bool HasText => !string.IsNullOrWhiteSpace(Text);
    }

    private static readonly HashSet<string> Droppable = new(StringComparer.OrdinalIgnoreCase)
    {
        "TABLE", "VIEW", "PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "SYNONYM", "SEQUENCE", "TYPE"
    };

    private static readonly Regex ModuleHead = new(
        @"^(CREATE(\s+OR\s+ALTER)?|ALTER)\s+(PROC(EDURE)?|VIEW|FUNCTION|TRIGGER)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Builds the undo for a selection. <paramref name="previousDefinitions"/> maps an object name
    /// ("schema.name") to the definition the target held before the run, which is what an ALTER is
    /// undone with.
    /// </summary>
    public static IReadOnlyList<Undo> Build(
        IEnumerable<(int Index, ScriptStatement Statement)> chosen,
        IReadOnlyDictionary<string, string?>? previousDefinitions = null)
    {
        var list = new List<Undo>();
        foreach (var (index, st) in chosen)
        {
            var verb = SchemaStatementGuard.FirstVerb(st.Text);
            var kind = Canonical(st.Kind);
            var name = st.ObjectName ?? "";

            if (verb == "CREATE")
            {
                var (schema, bare) = Split(name, st.Schema, st.Name);
                if (Droppable.Contains(kind) && schema != null && bare != null)
                    list.Add(new Undo(index, kind, name, $"DROP {SqlKind(kind)} {Quote(schema, bare)};\nGO", null));
                else
                    list.Add(new Undo(index, kind, name, null,
                        "a CREATE of this kind cannot be undone automatically; undo it by hand from the log"));
                continue;
            }

            if (verb == "ALTER")
            {
                var previous = name.Length > 0 && previousDefinitions != null &&
                               previousDefinitions.TryGetValue(name, out var p) ? p : null;
                var restore = ToAlter(previous, kind);
                list.Add(restore == null
                    ? new Undo(index, kind, name, null,
                        "the target's definition before the change was not recorded, so this cannot be put back automatically")
                    : new Undo(index, kind, name, restore, null));
                continue;
            }

            list.Add(new Undo(index, kind, name, null, "a " + verb + " statement has no automatic undo"));
        }
        return list;
    }

    /// <summary>The undo script as text: what will be put back, and what has to be handled by hand.</summary>
    public static string Render(IEnumerable<Undo> undo, string header)
    {
        var list = undo.ToList();
        var sb = new StringBuilder();
        sb.AppendLine(header.TrimEnd());
        var put = list.Count(u => u.HasText);
        var manual = list.Count - put;
        sb.AppendLine($"-- undo statements: {put}");
        if (manual > 0) sb.AppendLine($"-- statements with no automatic undo: {manual}");
        sb.AppendLine();
        if (list.Count == 0)
        {
            sb.AppendLine("-- nothing to undo");
            return sb.ToString();
        }
        foreach (var u in list)
        {
            sb.AppendLine($"-- [{u.Index}] {u.Kind} {u.ObjectName}");
            if (u.HasText)
            {
                sb.AppendLine(u.Text!.TrimEnd());
            }
            else
            {
                sb.AppendLine("-- NOT UNDONE: " + u.Why);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>The target's previous definition, with its verb turned into ALTER so it can be re-applied in place.</summary>
    public static string? ToAlter(string? previous, string kind)
    {
        if (string.IsNullOrWhiteSpace(previous)) return null;
        var text = previous!.TrimStart();
        var comments = new StringBuilder();
        while (true)
        {
            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                int nl = text.IndexOf('\n');
                if (nl < 0) return null;
                comments.Append(text[..(nl + 1)]);
                text = text[(nl + 1)..].TrimStart();
                continue;
            }
            if (text.StartsWith("/*", StringComparison.Ordinal))
            {
                int end = text.IndexOf("*/", StringComparison.Ordinal);
                if (end < 0) return null;
                comments.Append(text[..(end + 2)]).Append('\n');
                text = text[(end + 2)..].TrimStart();
                continue;
            }
            break;
        }
        var m = ModuleHead.Match(text);
        if (!m.Success) return null;
        var head = "ALTER " + SqlKind(kind) + " ";
        return comments + head + text[m.Length..].TrimStart();
    }

    private static string Canonical(string? kind)
    {
        var k = (kind ?? "").Trim().ToUpperInvariant();
        return k switch
        {
            "PROC" => "PROCEDURE",
            "TABLES" => "TABLE",
            _ => k
        };
    }

    private static string SqlKind(string kind) => kind switch
    {
        "PROCEDURE" => "PROCEDURE",
        "TABLE" => "TABLE",
        "VIEW" => "VIEW",
        "FUNCTION" => "FUNCTION",
        "TRIGGER" => "TRIGGER",
        "SYNONYM" => "SYNONYM",
        "SEQUENCE" => "SEQUENCE",
        "TYPE" => "TYPE",
        _ => kind
    };

    private static (string? Schema, string? Name) Split(string objectName, string? schema, string? name)
    {
        if (!string.IsNullOrWhiteSpace(schema) && !string.IsNullOrWhiteSpace(name)) return (schema, name);
        var dot = objectName.IndexOf('.');
        if (dot <= 0 || dot == objectName.Length - 1) return (null, null);
        return (objectName[..dot], objectName[(dot + 1)..]);
    }

    private static string Quote(string schema, string name) =>
        "[" + schema.Replace("]", "]]") + "].[" + name.Replace("]", "]]") + "]";
}
