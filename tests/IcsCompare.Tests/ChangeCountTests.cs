using IcsCompare.Web.Core;
using Xunit;

/// <summary>
/// The headline numbers count objects. These tests pin that down, and pin down the second number,
/// the changes inside the objects that changed, which is labelled as changes and never as
/// differences.
/// </summary>
public class ChangeCountTests
{
    private static SchemaObject Table(string name, params string[] columnTypes)
    {
        var t = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = name };
        for (var i = 0; i < columnTypes.Length; i++)
        {
            var key = "column:C" + i;
            t.Facets[key] = columnTypes[i];
            t.FacetGroups[key] = "Columns";
        }
        return t;
    }

    private static SchemaObject Proc(string name, string body)
    {
        var p = new SchemaObject { Kind = ObjectKind.Procedure, Schema = "dbo", Name = name };
        p.SetDefinition(body, false);
        return p;
    }

    private static SchemaObject Unreadable(string name)
    {
        var p = new SchemaObject { Kind = ObjectKind.Procedure, Schema = "dbo", Name = name };
        p.Error = "The module is encrypted.";
        return p;
    }

    private static ComparisonResult Compare(params (SchemaObject? Source, SchemaObject? Target)[] pairs)
    {
        var source = new DatabaseSnapshot { Server = "src", Database = "src" };
        var target = new DatabaseSnapshot { Server = "tgt", Database = "tgt" };
        foreach (var (a, b) in pairs)
        {
            if (a != null) source.Objects[a.Key] = a;
            if (b != null) target.Objects[b.Key] = b;
        }
        return SchemaComparer.Compare(source, target);
    }

    [Fact]
    public void A_table_with_three_column_changes_is_one_object_and_three_changes()
    {
        var r = Compare((
            Table("T", "int NOT NULL", "int NULL", "int NULL", "int NULL"),
            Table("T", "int NOT NULL", "bigint NULL", "int NOT NULL", "nvarchar(9) NULL")));

        Assert.Equal(1, r.Counts.Different);
        Assert.Equal(1, r.Counts.Total);
        var one = Assert.Single(r.Objects);
        Assert.Equal(3, ChangeCount.Of(one));
        Assert.Equal("change", ChangeCount.Unit(one));

        var (objects, changes) = ChangeCount.Totals(r.Objects);
        Assert.Equal(1, objects);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void A_procedure_is_one_object_however_many_lines_moved()
    {
        var r = Compare((
            Proc("SP_A", "CREATE PROCEDURE dbo.SP_A\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT 1;\n    SELECT 2;\n    SELECT 3;\nEND"),
            Proc("SP_A", "CREATE PROCEDURE dbo.SP_A\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT 9;\n    SELECT 8;\n    SELECT 7;\nEND")));

        Assert.Equal(1, r.Counts.Different);
        var one = Assert.Single(r.Objects);
        Assert.Equal("line", ChangeCount.Unit(one));
        var lines = int.Parse(one.Notes["changedLines"]);
        Assert.True(lines > 1, "the sample moves more than one line, so the line count must be above one");
        Assert.Equal(lines, ChangeCount.Of(one));

        // the object count is one, and stays one whatever the line count is
        var (objects, changes) = ChangeCount.Totals(r.Objects);
        Assert.Equal(1, objects);
        Assert.Equal(lines, changes);
    }

    [Fact]
    public void An_object_on_one_side_only_is_an_object_not_a_pile_of_changes()
    {
        var r = Compare(
            (Table("ONLY_SOURCE", "int", "int", "int"), null),
            (null, Proc("ONLY_TARGET", "CREATE PROCEDURE dbo.ONLY_TARGET AS SELECT 1")));

        Assert.Equal(1, r.Counts.OnlyInSource);
        Assert.Equal(1, r.Counts.OnlyInTarget);
        Assert.All(r.Objects, o => Assert.Equal(0, ChangeCount.Of(o)));

        var (objects, changes) = ChangeCount.Totals(r.Objects);
        Assert.Equal(0, objects);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Same_and_unreadable_objects_contribute_no_changes()
    {
        var r = Compare(
            (Table("SAME", "int"), Table("SAME", "int")),
            (Unreadable("SECRET"), Unreadable("SECRET")));

        Assert.Equal(1, r.Counts.Same);
        Assert.Equal(1, r.Counts.Failed);
        Assert.All(r.Objects, o => Assert.Equal(0, ChangeCount.Of(o)));
    }

    [Fact]
    public void The_split_adds_up_to_the_object_count_and_changes_stay_a_separate_number()
    {
        var r = Compare(
            (Table("CHANGED", "int", "int", "int"), Table("CHANGED", "bigint", "int NOT NULL", "int")),
            (Table("ONLY_SOURCE", "int"), null),
            (null, Proc("ONLY_TARGET", "CREATE PROCEDURE dbo.ONLY_TARGET AS SELECT 1")),
            (Unreadable("SECRET"), Unreadable("SECRET")),
            (Table("SAME", "int"), Table("SAME", "int")));

        var c = r.Counts;
        // the four parts of the differences number, all objects
        Assert.Equal(1, c.Different);
        Assert.Equal(1, c.OnlyInSource);
        Assert.Equal(1, c.OnlyInTarget);
        Assert.Equal(1, c.Failed);
        Assert.Equal(4, c.Different + c.OnlyInSource + c.OnlyInTarget + c.Failed);
        Assert.Equal(5, c.Total);

        var (objects, changes) = ChangeCount.Totals(r.Objects);
        Assert.Equal(1, objects);
        Assert.Equal(2, changes);
        Assert.True(changes != c.Different + c.OnlyInSource + c.OnlyInTarget + c.Failed,
            "the changes number and the object number must be able to differ, or the labels would be pointless");
    }
}
