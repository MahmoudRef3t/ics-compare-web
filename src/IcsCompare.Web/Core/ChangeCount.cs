namespace IcsCompare.Web.Core;

/// <summary>
/// Counts the changes inside an object, as opposed to the object itself.
///
/// Every headline number on the screen counts objects: one procedure that differs is one, no matter
/// how many of its lines moved. This class produces the other number, the one that says how much
/// moved inside those objects, so it can be shown with its own label and never be called a
/// difference.
/// </summary>
public static class ChangeCount
{
    /// <summary>The change unit a kind is counted in: lines of code, or a column/index/key/constraint.</summary>
    public static string Unit(ObjectDiff diff) => IsCode(diff.Kind) ? "line" : "change";

    private static bool IsCode(ObjectKind kind)
        => kind is ObjectKind.Procedure or ObjectKind.View or ObjectKind.Function or ObjectKind.Trigger;

    /// <summary>
    /// How many changes sit inside this object. Zero for anything that is not a changed object: an
    /// object that exists on one side only is one object, not a pile of changes, and an object that
    /// is the same or could not be read has nothing to count.
    /// </summary>
    public static int Of(ObjectDiff diff)
    {
        if (diff.Status != DiffStatus.Different) return 0;
        if (IsCode(diff.Kind))
        {
            // a code object differs by the lines that changed in its definition
            return int.TryParse(diff.Notes.GetValueOrDefault("changedLines"), out var lines) && lines > 0 ? lines : 0;
        }
        // a table and its relatives differ by the parts that changed: columns, indexes, keys, constraints
        return diff.Facets.Count(f => f.Status is FacetStatus.Added or FacetStatus.Removed or FacetStatus.Changed);
    }

    /// <summary>Objects that changed, and the changes inside them. Never the same number.</summary>
    public static (int Objects, int Changes) Totals(IEnumerable<ObjectDiff> objects)
    {
        var n = 0;
        var c = 0;
        foreach (var o in objects)
        {
            if (o.Status != DiffStatus.Different) continue;
            n++;
            c += Of(o);
        }
        return (n, c);
    }
}
