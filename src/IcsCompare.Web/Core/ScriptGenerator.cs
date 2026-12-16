using System.Text;
using System.Text.RegularExpressions;

namespace IcsCompare.Web.Core;

public sealed class ScriptOptions
{
    public bool IncludeDestructive { get; set; }
    public HashSet<string>? OnlyKeys { get; set; }
}

public sealed class ScriptStatement
{
    public required string Group { get; init; }
    public required string ObjectName { get; init; }
    public required string Kind { get; init; }
    public required string Text { get; init; }
    public bool Destructive { get; init; }
    public string? Note { get; init; }
    /// <summary>Set when the statement cannot be run as generated and needs a hand on the server first.</summary>
    public bool NeedsManualStep { get; init; }
    public string? ManualWhy { get; init; }
    /// Schema and bare name of the object a CREATE statement would bring into being, so the
    /// pre-flight check can look it up on the target before anything runs.
    public string? Schema { get; init; }
    public string? Name { get; init; }
}

public sealed class SyncScript
{
    public List<ScriptStatement> Statements { get; } = new();
    public List<ScriptStatement> DestructiveExcluded { get; } = new();
    public List<string> Warnings { get; } = new();
    public int Count => Statements.Count;
    public static readonly string[] Groups = { "Drop", "Create", "Alter", "Index and keys", "Permissions" };
}

public static class ScriptGenerator
{
    public static SyncScript Generate(ComparisonResult result, ScriptOptions options)
    {
        var script = new SyncScript();
        // only what really differs brings a statement: an object that differs in layout alone is
        // the same object, so it produces nothing to run
        var diffs = result.Objects
            .Where(d => d.Status is DiffStatus.Different or DiffStatus.OnlyInSource
                        or DiffStatus.OnlyInTarget or DiffStatus.Failed)
            .Where(d => options.OnlyKeys == null || options.OnlyKeys.Contains(d.Key))
            .OrderBy(d => SchemaComparer.KindOrder(d.Kind))
            .ThenBy(d => d.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // SQL Server cannot hold an identifier longer than 128 characters: say so here rather than
        // let the server refuse a generated statement mid-run.
        foreach (var tooLong in diffs.Where(d => d.Schema.Length > 128 || d.Name.Length > 128).ToList())
        {
            script.Warnings.Add(tooLong.DisplayName +
                ": identifier longer than 128 characters, which SQL Server cannot hold; skipped");
            diffs.Remove(tooLong);
        }

        foreach (var d in diffs)
        {
            switch (d.Kind)
            {
                case ObjectKind.Permission: AddPermission(script, d, options); break;
                case ObjectKind.Table: AddTable(script, d, result, options); break;
                case ObjectKind.Sequence: AddSequence(script, d, options); break;
                case ObjectKind.Synonym: AddSynonym(script, d, options); break;
                default: AddCodeObject(script, d, options); break;
            }
        }

        // Order by real dependency inside each group: a view over a view, a procedure over the
        // function it calls. Without this the server answers "invalid object name" on a real database.
        var deps = result.Source.Objects.Values
            .ToDictionary(o => o.DisplayName.ToLowerInvariant(), o => (IReadOnlyList<string>)o.DependsOn);
        var ordered = new List<ScriptStatement>();
        foreach (var group in SyncScript.Groups)
            ordered.AddRange(OrderByDependency(script.Statements.Where(s => s.Group == group), deps));
        // Then by phase, and this is the fix for a real run: a CREATE PROCEDURE and the
        // ALTER TABLE that adds the column it reads used to sit in different groups, so the
        // procedure could run first and the server answered "Invalid column name". A stable sort
        // keeps the dependency order inside each phase.
        ordered = ordered.OrderBy(Phase).ToList();
        script.Statements.Clear();
        script.Statements.AddRange(ordered);
        return script;
    }

    /// <summary>
    /// Stable topological sort of the statements in one group, using the server's dependency edges.
    /// Objects with no edge keep their incoming order; a cycle keeps the incoming order for its members
    /// instead of throwing, so a badly recorded catalog can never hang or empty the script.
    /// </summary>
    public static List<ScriptStatement> OrderByDependency(
        IEnumerable<ScriptStatement> statements, IReadOnlyDictionary<string, IReadOnlyList<string>> dependsOn)
    {
        var list = statements.ToList();
        if (list.Count < 2) return list;

        var position = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
            position.TryAdd(list[i].ObjectName, i);

        var edges = new List<HashSet<int>>();
        var incoming = new int[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            edges.Add(new HashSet<int>());
            var name = list[i].ObjectName.ToLowerInvariant();
            if (!dependsOn.TryGetValue(name, out var deps)) continue;
            foreach (var dep in deps)
            {
                if (position.TryGetValue(dep, out var j) && j != i && edges[i].Add(j)) incoming[i]++;
            }
        }

        var result = new List<ScriptStatement>(list.Count);
        var placed = new bool[list.Count];
        while (result.Count < list.Count)
        {
            var next = -1;
            for (int i = 0; i < list.Count; i++)
                if (!placed[i] && incoming[i] == 0) { next = i; break; }
            if (next < 0)
            {
                for (int i = 0; i < list.Count; i++)
                    if (!placed[i]) { next = i; break; }
            }
            placed[next] = true;
            result.Add(list[next]);
            for (int i = 0; i < list.Count; i++)
                if (!placed[i] && edges[i].Contains(next)) incoming[i]--;
        }
        return result;
    }

    /// <summary>
    /// What has to exist before what. Drops of the things that point at a table go first, then the
    /// table's own columns, then the keys and indexes over them, then views, then procedures,
    /// functions and triggers (which the server compiles against the columns it can see), then
    /// permissions.
    /// </summary>
    public static int Phase(ScriptStatement s)
    {
        if (s.Group == "Permissions") return 90;

        // What matters is the operation, not the group name: a DROP CONSTRAINT lives in the same
        // group as the ALTER TABLE that adds a column, and running the column drop first left the
        // constraint bound to a column that no longer existed ("The object 'DF_...' is dependent on
        // column '...'"). So the phase is read from the statement itself.
        var text = s.Text.TrimStart();
        var isDrop = text.StartsWith("DROP", StringComparison.OrdinalIgnoreCase)
                     || text.Contains("DROP CONSTRAINT", StringComparison.OrdinalIgnoreCase)
                     || text.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase)
                     || text.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase);
        if (isDrop)
        {
            if (s.Kind is "PROCEDURE" or "VIEW" or "FUNCTION" or "TRIGGER" or "SYNONYM") return 10;
            if (s.Kind is "COLUMN") return 14;   // after every constraint and index bound to it
            if (s.Kind is "TABLE") return 16;    // a dropped table takes its own dependents with it
            return 12;                            // constraints and indexes over a column
        }

        return s.Kind switch
        {
            "TABLE" or "COLUMN" or "SEQUENCE" or "SYNONYM" => 20,
            "DEFAULT" or "PRIMARY KEY" or "UNIQUE" or "FOREIGN KEY" or "CHECK" or "INDEX" => 30,
            "VIEW" => 40,
            "PROCEDURE" or "FUNCTION" or "TRIGGER" => 50,
            _ => 60
        };
    }

    /// <summary>The column a DEFAULT constraint is bound to, read from "DEFAULT (x) FOR [COL]".</summary>
    private static string DefaultColumnOf(FacetDiff f)
    {
        var text = f.SourceText ?? f.TargetText ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(text, @"FOR\s+\[?([^\]]+?)\]?\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    private static void Add(SyncScript script, ScriptStatement st, ScriptOptions options)
    {
        if (st.Destructive && !options.IncludeDestructive) script.DestructiveExcluded.Add(st);
        else script.Statements.Add(st);
    }

    private static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
    private static string Q(string schema, string name) => Quote(schema) + "." + Quote(name);

    private static string KindWord(ObjectKind k) => k switch
    {
        ObjectKind.View => "VIEW",
        ObjectKind.Function => "FUNCTION",
        ObjectKind.Trigger => "TRIGGER",
        _ => "PROCEDURE"
    };

    private static void AddCodeObject(SyncScript script, ObjectDiff d, ScriptOptions options)
    {
        var word = KindWord(d.Kind);
        var name = Q(d.Schema, d.Name);

        if (d.Status == DiffStatus.OnlyInTarget)
        {
            Add(script, new ScriptStatement
            {
                Group = "Drop", ObjectName = d.DisplayName, Kind = word,
                Text = $"DROP {word} {name};\nGO", Destructive = true, Note = "exists only in the target"
            }, options);
            return;
        }

        var definition = d.Facets.FirstOrDefault(f => f.Name == "definition")?.SourceText;
        if (definition == null)
        {
            script.Warnings.Add(d.DisplayName + ": no source definition available, skipped");
            return;
        }

        // The comparison row decides the verb, not a second lookup that could disagree with the
        // counters. An object the target already has must be ALTERed: a plain CREATE on it fails the
        // whole transaction with "There is already an object named ...". CREATE OR ALTER is not used,
        // because the target may be older than SQL Server 2016 SP1.
        var existsOnTarget = d.Status == DiffStatus.Different;
        Add(script, new ScriptStatement
        {
            Group = existsOnTarget ? "Alter" : "Create",
            ObjectName = d.DisplayName,
            Kind = word,
            Schema = d.Schema,
            Name = d.Name,
            Text = RewriteHeader(definition, word, existsOnTarget) + "\nGO"
        }, options);
    }

    /// Rewrites the module header for the target, tolerating leading comments:
    /// a module read back from SQL Server can start with the comment lines that sat above CREATE.
    /// <paramref name="existsOnTarget"/> picks ALTER (the object is there) or CREATE (it is not).
    private static string RewriteHeader(string definition, string kind, bool existsOnTarget)
    {
        var text = definition.TrimStart();
        var comments = new StringBuilder();
        while (true)
        {
            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                int nl = text.IndexOf('\n');
                if (nl < 0) { comments.Append(text); text = ""; break; }
                comments.Append(text[..(nl + 1)]);
                text = text[(nl + 1)..].TrimStart();
                continue;
            }
            if (text.StartsWith("/*", StringComparison.Ordinal))
            {
                int end = text.IndexOf("*/", StringComparison.Ordinal);
                if (end < 0) break;
                comments.Append(text[..(end + 2)]).Append('\n');
                text = text[(end + 2)..].TrimStart();
                continue;
            }
            break;
        }
        var match = Regex.Match(text, @"^(CREATE(\s+OR\s+ALTER)?|ALTER)\s+(PROC(EDURE)?|VIEW|FUNCTION|TRIGGER)\b", RegexOptions.IgnoreCase);
        if (!match.Success) return "-- WARNING: header not recognised, review before running\n" + definition;
        var head = existsOnTarget ? "ALTER " + kind : "CREATE " + kind;
        return comments + head + text[match.Length..];
    }

    private static void AddTable(SyncScript script, ObjectDiff d, ComparisonResult result, ScriptOptions options)
    {
        var table = Q(d.Schema, d.Name);
        var createdTable = false;
        var droppedDefaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handledIndexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (d.Status == DiffStatus.OnlyInTarget)
        {
            Add(script, new ScriptStatement
            {
                Group = "Drop", ObjectName = d.DisplayName, Kind = "TABLE",
                Text = $"DROP TABLE {table};\nGO", Destructive = true, Note = "table exists only in the target"
            }, options);
            return;
        }

        if (d.Status == DiffStatus.OnlyInSource)
        {
            var source = result.Source.Objects[d.Key];
            var columns = source.Facets
                .Where(f => f.Key.StartsWith("column:", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => source.FacetOrder.GetValueOrDefault(f.Key, 0))
                .Select(f => "    " + Quote(f.Key["column:".Length..]) + " " + StripOrder(f.Value))
                .ToList();
            var text = $"CREATE TABLE {table} (\n{string.Join(",\n", columns)}\n);\nGO";
            Add(script, new ScriptStatement
            {
                Group = "Create", ObjectName = d.DisplayName, Kind = "TABLE", Text = text,
                Schema = d.Schema, Name = d.Name,
                Note = "columns only; keys and indexes follow in their own group"
            }, options);
            // fall through: the columns are in the CREATE, but the keys, foreign keys and indexes
            // of the new table still have to be scripted from their facets.
            createdTable = true;
        }

        foreach (var f in d.Facets)
        {
            if (f.Name == "definition") continue;
            var (prefix, name) = Split(f.Name);
            var col = Quote(name);
            if (createdTable && prefix == "column") continue;
            switch (prefix)
            {
                case "column":
                    if (f.Status == FacetStatus.Added && f.SourceText == null)
                    {
                        script.Warnings.Add(d.DisplayName + ": facet " + f.Name + " is Added with no source text");
                        break;
                    }
                    if (f.Status == FacetStatus.Added)
                        Add(script, new ScriptStatement
                        {
                            Group = "Alter", ObjectName = d.DisplayName, Kind = "COLUMN",
                            Text = $"ALTER TABLE {table} ADD {col} {StripOrder(f.SourceText!)};\nGO"
                        }, options);
                    else if (f.Status == FacetStatus.Removed)
                    {
                        // A default constraint on the column has to go first, or SQL Server refuses the drop.
                        foreach (var def in d.Facets.Where(x => x.Name.StartsWith("default:", StringComparison.OrdinalIgnoreCase)
                                                                && (x.TargetText ?? "").Contains("FOR [" + name + "]", StringComparison.OrdinalIgnoreCase)))
                        {
                            var constraint = Quote(def.Name["default:".Length..]);
                            droppedDefaults.Add(def.Name);
                            Add(script, new ScriptStatement
                            {
                                Group = "Alter", ObjectName = d.DisplayName, Kind = "DEFAULT",
                                Text = $"ALTER TABLE {table} DROP CONSTRAINT {constraint};\nGO"
                            }, options);
                        }
                        Add(script, new ScriptStatement
                        {
                            Group = "Alter", ObjectName = d.DisplayName, Kind = "COLUMN",
                            Text = $"ALTER TABLE {table} DROP COLUMN {col};\nGO",
                            Destructive = true, Note = "the column and its data are removed from the target"
                        }, options);
                    }
                    else if (f.Status == FacetStatus.Changed)
                    {
                        if (Contains(f.SourceText, "IDENTITY") || Contains(f.TargetText, "IDENTITY"))
                        {
                            script.Warnings.Add(d.DisplayName + "." + name +
                                ": identity column changed, which ALTER COLUMN cannot do; review by hand");
                            continue;
                        }
                        var narrowing = IsNarrowing(StripOrder(f.TargetText!), StripOrder(f.SourceText!))
                            || (!StripOrder(f.TargetText!).Contains("NOT NULL", StringComparison.OrdinalIgnoreCase)
                                && StripOrder(f.SourceText!).Contains("NOT NULL", StringComparison.OrdinalIgnoreCase));

                        // An index that references the column blocks ALTER COLUMN, so drop it first
                        // and put back the source version once the column is changed. The drop, the alter
                        // and the recreate carry the same destructive flag so they never split across passes.
                        // The index that blocks the ALTER may not itself be different, so the lookup is
                        // against the source snapshot, not against the changed facets.
                        var srcObj = result.Source.Objects.GetValueOrDefault(d.Key);
                        var tgtObj = result.Target.Objects.GetValueOrDefault(d.Key);
                        var dependent = srcObj == null
                            ? new List<FacetDiff>()
                            : srcObj.Facets
                                .Where(kv => kv.Key.StartsWith("index:", StringComparison.OrdinalIgnoreCase) && Mentions(kv.Value, name))
                                .Select(kv => new FacetDiff
                                {
                                    Group = "Indexes",
                                    Name = kv.Key,
                                    SourceText = kv.Value,
                                    TargetText = tgtObj?.Facets.GetValueOrDefault(kv.Key),
                                    Status = FacetStatus.Changed
                                })
                                .ToList();
                        foreach (var ix in dependent)
                        {
                            handledIndexes.Add(ix.Name);
                            Add(script, new ScriptStatement
                            {
                                Group = "Alter", ObjectName = d.DisplayName, Kind = "INDEX",
                                Text = $"DROP INDEX {Quote(ix.Name["index:".Length..])} ON {table};\nGO",
                                Destructive = narrowing,
                                Note = "dropped so the column can be altered, recreated below"
                            }, options);
                        }

                        Add(script, new ScriptStatement
                        {
                            Group = "Alter", ObjectName = d.DisplayName, Kind = "COLUMN",
                            Text = $"ALTER TABLE {table} ALTER COLUMN {col} {StripOrder(f.SourceText!)};\nGO",
                            Destructive = narrowing,
                            Note = narrowing ? "narrower type or NULL to NOT NULL: existing data may block this or be truncated" : null
                        }, options);

                        foreach (var ix in dependent.Where(x => x.SourceText != null))
                            Add(script, new ScriptStatement
                            {
                                Group = "Alter", ObjectName = d.DisplayName, Kind = "INDEX",
                                Text = "CREATE " + IndexWithTable(ix.SourceText!, table) + ";\nGO",
                                Destructive = narrowing,
                                Note = "recreated after the column change"
                            }, options);
                    }
                    break;

                case "index":
                    if (handledIndexes.Contains(f.Name)) break;
                    if (f.Status is FacetStatus.Added or FacetStatus.Changed)
                    {
                        if (f.Status == FacetStatus.Changed)
                            Add(script, new ScriptStatement
                            {
                                Group = "Index and keys", ObjectName = d.DisplayName, Kind = "INDEX",
                                Text = $"DROP INDEX {col} ON {table};\nGO"
                            }, options);
                        Add(script, new ScriptStatement
                        {
                            Group = "Index and keys", ObjectName = d.DisplayName, Kind = "INDEX",
                            Text = "CREATE " + IndexWithTable(f.SourceText ?? "", table) + ";\nGO"
                        }, options);
                    }
                    else if (f.Status == FacetStatus.Removed)
                        Add(script, new ScriptStatement
                        {
                            Group = "Index and keys", ObjectName = d.DisplayName, Kind = "INDEX",
                            Text = $"DROP INDEX {col} ON {table};\nGO"
                        }, options);
                    break;

                default:
                    var constraintType = prefix.ToUpperInvariant() switch
                    {
                        "PK" => "PRIMARY KEY", "UQ" => "UNIQUE", "FK" => "FOREIGN KEY",
                        "CHECK" => "CHECK", _ => "DEFAULT"
                    };
                    if (f.Status is FacetStatus.Added or FacetStatus.Changed)
                    {
                        if (f.Status == FacetStatus.Changed)
                            Add(script, new ScriptStatement
                            {
                                Group = "Index and keys", ObjectName = d.DisplayName, Kind = constraintType,
                                Text = $"ALTER TABLE {table} DROP CONSTRAINT {col};\nGO"
                            }, options);
                        if (constraintType == "DEFAULT")
                        {
                            // SQL Server refuses a second DEFAULT on a column ("Column already has a
                            // DEFAULT bound to it"), so whatever default the target has on this column
                            // goes first, even when its constraint name is a different one.
                            var column = DefaultColumnOf(f);
                            foreach (var old in d.Facets.Where(x =>
                                         x.Name.StartsWith("default:", StringComparison.OrdinalIgnoreCase)
                                         && !string.Equals(x.Name, f.Name, StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(DefaultColumnOf(x), column, StringComparison.OrdinalIgnoreCase)
                                         && droppedDefaults.Add(x.Name)).ToList())
                            {
                                Add(script, new ScriptStatement
                                {
                                    Group = "Index and keys", ObjectName = d.DisplayName, Kind = "DEFAULT",
                                    Text = $"ALTER TABLE {table} DROP CONSTRAINT {Quote(old.Name["default:".Length..])};\nGO"
                                }, options);
                            }
                        }
                        Add(script, new ScriptStatement
                        {
                            Group = "Index and keys", ObjectName = d.DisplayName, Kind = constraintType,
                            Text = $"ALTER TABLE {table} ADD CONSTRAINT {col} {f.SourceText};\nGO"
                        }, options);
                    }
                    else if (f.Status == FacetStatus.Removed && droppedDefaults.Add(f.Name))
                        Add(script, new ScriptStatement
                        {
                            Group = "Index and keys", ObjectName = d.DisplayName, Kind = constraintType,
                            Text = $"ALTER TABLE {table} DROP CONSTRAINT {col};\nGO"
                        }, options);
                    break;
            }
        }
    }

    private static void AddSequence(SyncScript script, ObjectDiff d, ScriptOptions options)
    {
        var name = Q(d.Schema, d.Name);
        var body = FacetText(d, "definition");
        if (d.Status == DiffStatus.OnlyInTarget)
        {
            Add(script, new ScriptStatement
            {
                Group = "Drop", ObjectName = d.DisplayName, Kind = "SEQUENCE",
                Text = $"DROP SEQUENCE {name};\nGO", Destructive = true, Note = "exists only in the target"
            }, options);
        }
        else if (body != null)
        {
            var text = d.Status == DiffStatus.OnlyInSource ? body : ToAlterSequence(body);
            Add(script, new ScriptStatement
            {
                Group = d.Status == DiffStatus.OnlyInSource ? "Create" : "Alter",
                ObjectName = d.DisplayName, Kind = "SEQUENCE", Text = text + "\nGO",
                Schema = d.Schema, Name = d.Name,
                Note = d.Status == DiffStatus.OnlyInSource ? null : "ALTER SEQUENCE keeps the current value; RESTART WITH moves it"
            }, options);
        }
    }

    /// ALTER SEQUENCE takes no AS <type> clause and uses RESTART WITH instead of START WITH.
    private static string ToAlterSequence(string createText)
    {
        var text = Regex.Replace(createText, @"^\s*CREATE\s+SEQUENCE", "ALTER SEQUENCE", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+AS\s+\w+", "", RegexOptions.IgnoreCase);
        return Regex.Replace(text, @"\bSTART\s+WITH\b", "RESTART WITH", RegexOptions.IgnoreCase);
    }

    private static void AddSynonym(SyncScript script, ObjectDiff d, ScriptOptions options)
    {
        var name = Q(d.Schema, d.Name);
        if (d.Status == DiffStatus.OnlyInTarget)
        {
            Add(script, new ScriptStatement
            {
                Group = "Drop", ObjectName = d.DisplayName, Kind = "SYNONYM",
                Text = $"DROP SYNONYM {name};\nGO", Destructive = true, Note = "exists only in the target"
            }, options);
            return;
        }
        var target = FacetText(d, "definition");
        if (target == null) return;
        Add(script, new ScriptStatement
        {
            Group = d.Status == DiffStatus.OnlyInSource ? "Create" : "Alter",
            ObjectName = d.DisplayName, Kind = "SYNONYM",
            Schema = d.Schema, Name = d.Name,
            // DROP ... IF EXISTS is 2016 syntax: on 2008 the existence test has to be spelled out.
            Text = "IF EXISTS (SELECT 1 FROM sys.synonyms WHERE name = N'" + d.Name.Replace("'", "''") +
                   "' AND schema_id = SCHEMA_ID(N'" + d.Schema.Replace("'", "''") + "')) DROP SYNONYM " + name + ";\nGO\n" +
                   "CREATE SYNONYM " + name + " FOR " + target + ";\nGO"
        }, options);
    }

    private static void AddPermission(SyncScript script, ObjectDiff d, ScriptOptions options)
    {
        if (d.Status == DiffStatus.OnlyInTarget)
        {
            var parts = d.Name.Split('|');
            var revoke = parts.Length >= 4
                ? "REVOKE " + parts[0] + " ON " + parts[1] + " TO [" + parts[2].Replace("]", "]]") + "];\nGO"
                : "REVOKE " + d.Name + ";\nGO";
            Add(script, new ScriptStatement
            {
                Group = "Permissions", ObjectName = d.DisplayName, Kind = "PERMISSION",
                Text = revoke, Destructive = true, Note = "permission exists only on the target"
            }, options);
            return;
        }
        var text = FacetText(d, "definition");
        if (text == null) return;
        Add(script, new ScriptStatement
        {
            Group = "Permissions", ObjectName = d.DisplayName, Kind = "PERMISSION", Text = text + "\nGO"
        }, options);
    }

    private static string? FacetText(ObjectDiff d, string name) => d.Facets.FirstOrDefault(f => f.Name == name)?.SourceText;

    /// The stored text is "NONCLUSTERED INDEX [name] ([cols]) INCLUDE (...)", but CREATE INDEX
    /// wants the table between the name and the column list.
    private static string IndexWithTable(string facetText, string table)
    {
        int paren = facetText.IndexOf('(');
        if (paren < 0) return facetText + " ON " + table;
        var head = facetText[..paren].TrimEnd();
        var rest = facetText[paren..];
        return head + " ON " + table + " " + rest;
    }

    private static (string Prefix, string Name) Split(string facet)
    {
        int i = facet.IndexOf(':');
        return i < 0 ? ("", facet) : (facet[..i].ToLowerInvariant(), facet[(i + 1)..]);
    }

    private static bool Mentions(string text, string identifier)
    {
        var pattern = "(?<![A-Za-z0-9_])" + Regex.Escape(identifier) + "(?![A-Za-z0-9_])";
        return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
    }

    private static bool Contains(string? s, string v) => s != null && s.Contains(v, StringComparison.OrdinalIgnoreCase);

    private static string StripOrder(string? facetText)
    {
        if (facetText == null) return "";
        int i = facetText.IndexOf('|');
        return i < 0 ? facetText : facetText[(i + 1)..];
    }

    private static bool IsNarrowing(string oldType, string newType)
    {
        var a = ParseType(oldType);
        var b = ParseType(newType);
        if (a == null || b == null) return false;
        if (a.Value.Base != b.Value.Base)
        {
            var rank = new[] { "tinyint", "smallint", "int", "bigint" };
            int ra = Array.IndexOf(rank, a.Value.Base), rb = Array.IndexOf(rank, b.Value.Base);
            if (ra >= 0 && rb >= 0) return rb < ra;
            return false;
        }
        return b.Value.Length < a.Value.Length || b.Value.Scale < a.Value.Scale;
    }

    private static (string Base, int Length, int Scale)? ParseType(string type)
    {
        var m = Regex.Match(type, @"^\s*([a-zA-Z]+)\s*(?:\(\s*(\d+)\s*(?:,\s*(\d+)\s*)?\))?");
        if (!m.Success) return null;
        var b = m.Groups[1].Value.ToLowerInvariant();
        int len = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
        int scale = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        return (b, len, scale);
    }
}
