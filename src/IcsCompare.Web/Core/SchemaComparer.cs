using System.Diagnostics;

namespace IcsCompare.Web.Core;

public static class SchemaComparer
{
    public static ComparisonResult Compare(DatabaseSnapshot source, DatabaseSnapshot target)
    {
        var sw = Stopwatch.StartNew();
        var result = new ComparisonResult { Source = source, Target = target };

        var keys = new HashSet<string>(source.Objects.Keys, StringComparer.OrdinalIgnoreCase);
        keys.UnionWith(target.Objects.Keys);

        foreach (var key in keys)
        {
            source.Objects.TryGetValue(key, out var s);
            target.Objects.TryGetValue(key, out var t);
            var diff = new ObjectDiff
            {
                Kind = (s ?? t)!.Kind,
                Schema = (s ?? t)!.Schema,
                Name = (s ?? t)!.Name
            };

            // An object the target marks as shipped and the source does not have is not a finding:
            // it is SQL Server's own furniture. It is still read, so that a shipped object the source
            // also has is compared instead of being called missing.
            if (s == null && t!.IsMsShipped) continue;
            if (s == null) { diff.Status = DiffStatus.OnlyInTarget; CopyFacets(t!, diff, FacetStatus.Removed); }
            else if (t == null) { diff.Status = DiffStatus.OnlyInSource; CopyFacets(s, diff, FacetStatus.Added); }
            else if (s.Error != null || t.Error != null)
            {
                diff.Status = DiffStatus.Failed;
                diff.ErrorSource = s.Error;
                diff.ErrorTarget = t.Error;
            }
            else diff.Status = CompareObject(s, t, diff);

            diff.Summary = Summarize(diff);
            result.Objects.Add(diff);
            result.Counts.Add(diff.Status);
            result.For(diff.Kind).Add(diff.Status);
        }

        result.Objects.Sort((a, b) =>
        {
            int k = KindOrder(a.Kind).CompareTo(KindOrder(b.Kind));
            if (k != 0) return k;
            k = string.Compare(a.Schema, b.Schema, StringComparison.OrdinalIgnoreCase);
            return k != 0 ? k : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        sw.Stop();
        result.CompareMs = sw.ElapsedMilliseconds;
        return result;
    }

    public static int KindOrder(ObjectKind k) => k switch
    {
        ObjectKind.Table => 0,
        ObjectKind.View => 1,
        ObjectKind.Procedure => 2,
        ObjectKind.Function => 3,
        ObjectKind.Trigger => 4,
        ObjectKind.Sequence => 5,
        ObjectKind.Synonym => 6,
        _ => 7
    };

    /// One-sided objects still carry their facets, so the grid and the script generator work the same way.
    private static void CopyFacets(SchemaObject from, ObjectDiff diff, FacetStatus status)
    {
        foreach (var f in from.Facets)
        {
            diff.Facets.Add(new FacetDiff
            {
                Group = from.FacetGroups.GetValueOrDefault(f.Key) ?? "Other",
                Name = f.Key,
                SourceText = status == FacetStatus.Added ? f.Value : null,
                TargetText = status == FacetStatus.Removed ? f.Value : null,
                Status = status
            });
        }
    }

    private static DiffStatus CompareObject(SchemaObject s, SchemaObject t, ObjectDiff diff)
    {
        bool different = false;
        bool formattingOnly = false;

        if (s.Definition != null || t.Definition != null)
        {
            // The ladder, in this order and only this order:
            //   1. the raw text is identical            -> Same
            //   2. the raw text differs, the normalised text is identical -> FormattingOnly
            //   3. otherwise                            -> Different
            // It is decided on the two texts themselves. No hash takes part in the decision.
            var sameRaw = string.Equals(s.Definition, t.Definition, StringComparison.Ordinal);
            var sameFlat = !sameRaw && string.Equals(s.Flat, t.Flat, StringComparison.Ordinal);
            if (!sameRaw && !sameFlat)
            {
                different = true;
                var rows = TextDiff.Compute(s.Normalized, t.Normalized);
                int changed = rows.Count(r => r.Status is LineStatus.Added or LineStatus.Removed or LineStatus.Changed);
                diff.Facets.Add(new FacetDiff
                {
                    Group = "Definition",
                    Name = "definition",
                    SourceText = s.Normalized,
                    TargetText = t.Normalized,
                    Status = FacetStatus.Changed
                });
                diff.Notes["changedLines"] = changed.ToString();
            }
            else if (sameFlat)
            {
                // the same code, laid out differently: whitespace, indentation, blank lines. It is not
                // a difference, so it counts in no number, brings no statement and is never called one;
                // it is carried as its own labelled count so the layout drift is still visible.
                formattingOnly = true;
                diff.Notes["changedLines"] = "0";
                diff.Facets.Add(new FacetDiff
                {
                    Group = "Definition",
                    Name = "definition",
                    SourceText = s.Exact,
                    TargetText = t.Exact,
                    Status = FacetStatus.Changed
                });
            }
        }

        var facetKeys = new HashSet<string>(s.Facets.Keys, StringComparer.OrdinalIgnoreCase);
        facetKeys.UnionWith(t.Facets.Keys);
        foreach (var fk in facetKeys)
        {
            if (fk == "definition" && s.Definition != null) continue;
            s.Facets.TryGetValue(fk, out var sv);
            t.Facets.TryGetValue(fk, out var tv);
            FacetStatus st;
            if (sv == null) st = FacetStatus.Removed;   // exists only in the target
            else if (tv == null) st = FacetStatus.Added; // exists only in the source
            else if (!string.Equals(sv, tv, StringComparison.Ordinal)) st = FacetStatus.Changed;
            else continue;
            different = true;
            diff.Facets.Add(new FacetDiff
            {
                Group = s.FacetGroups.GetValueOrDefault(fk) ?? t.FacetGroups.GetValueOrDefault(fk) ?? "Other",
                Name = fk,
                SourceText = sv,
                TargetText = tv,
                Status = st
            });
        }

        if (different) return DiffStatus.Different;
        return formattingOnly ? DiffStatus.FormattingOnly : DiffStatus.Same;
    }

    private static string Summarize(ObjectDiff diff)
    {
        if (diff.Status is DiffStatus.OnlyInTarget) return "will be dropped";
        if (diff.Status is DiffStatus.OnlyInSource) return "missing in target";
        if (diff.Status is DiffStatus.Failed) return "could not be read";
        if (diff.Status is DiffStatus.Same) return "";
        if (diff.Status is DiffStatus.FormattingOnly) return "formatting only";

        if (diff.Kind is ObjectKind.Procedure or ObjectKind.View or ObjectKind.Function or ObjectKind.Trigger)
        {
            var n = diff.Notes.GetValueOrDefault("changedLines") ?? "0";
            return n + (n == "1" ? " line" : " lines");
        }

        return string.Join(", ", diff.Facets.GroupBy(f => f.Group).Select(g => g.Count() + " " + g.Key.ToLowerInvariant()));
    }
}
