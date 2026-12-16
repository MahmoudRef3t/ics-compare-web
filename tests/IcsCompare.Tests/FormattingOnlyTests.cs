using IcsCompare.Web.Core;
using Xunit;

/// <summary>
/// Only real differences count. An object that is the same code in a different layout is not a
/// difference: it is carried as its own labelled count, it appears in no changed total, in no
/// per-kind count and in no statement. Nothing is masked on the way: a space inside a string
/// literal or a quoted identifier is content, so it stays a difference.
/// </summary>
public class FormattingOnlyTests
{
    private static DatabaseSnapshot Snap(params (ObjectKind Kind, string Schema, string Name, string Body)[] objects)
    {
        var s = new DatabaseSnapshot { Server = "S", Database = "D" };
        foreach (var o in objects)
        {
            var obj = new SchemaObject { Kind = o.Kind, Schema = o.Schema, Name = o.Name };
            obj.SetDefinition(o.Body, true);
            s.Objects[obj.Key] = obj;
        }
        return s;
    }

    private const string Tidy =
        "CREATE PROCEDURE dbo.SP_X\n    @ID int\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT EMP_CODE, EMP_NAME\n    FROM dbo.ST_EMP\n    WHERE EMP_CODE <> '' AND @ID > 0;\nEND";

    private const string Ragged =
        "CREATE PROCEDURE dbo.SP_X\n  @ID   int\nAS\nBEGIN\n\n  SET NOCOUNT ON;\n  SELECT   EMP_CODE,\n           EMP_NAME\n  FROM     dbo.ST_EMP\n  WHERE    EMP_CODE <> ''\n       AND @ID > 0;\nEND";

    private static ObjectDiff CompareOne(string source, string target)
    {
        var r = SchemaComparer.Compare(
            Snap((ObjectKind.Procedure, "dbo", "SP_X", source)),
            Snap((ObjectKind.Procedure, "dbo", "SP_X", target)));
        return Assert.Single(r.Objects);
    }

    [Fact]
    public void LayoutOnlyDifferenceIsFormattingOnly()
    {
        var d = CompareOne(Tidy, Ragged);
        Assert.Equal(DiffStatus.FormattingOnly, d.Status);
        Assert.Equal("formatting only", d.Summary);
        // no changes inside it: the number of changes is zero, not a count of moved lines
        Assert.Equal(0, ChangeCount.Of(d));
    }

    [Fact]
    public void FormattingOnlyIsInNoChangedCount()
    {
        var r = SchemaComparer.Compare(
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Tidy),
                 (ObjectKind.Procedure, "dbo", "SP_Y", "CREATE PROCEDURE dbo.SP_Y\nAS\nBEGIN\n    SELECT 1;\nEND")),
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Ragged),
                 (ObjectKind.Procedure, "dbo", "SP_Y", "CREATE PROCEDURE dbo.SP_Y\nAS\nBEGIN\n    SELECT 2;\nEND")));

        Assert.Equal(1, r.Counts.FormattingOnly);
        Assert.Equal(1, r.Counts.Different);
        Assert.Equal(1, r.For(ObjectKind.Procedure).FormattingOnly);
        // the changed number on the screen is objects that really differ
        var (objects, changes) = ChangeCount.Totals(r.Objects);
        Assert.Equal(1, objects);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void FormattingOnlyProducesNoStatement()
    {
        var r = SchemaComparer.Compare(
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Tidy)),
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Ragged)));
        var script = ScriptGenerator.Generate(r, new ScriptOptions());
        Assert.Empty(script.Statements);
        Assert.Empty(script.Warnings);
    }

    [Fact]
    public void SpaceInsideALiteralIsADifference()
    {
        var d = CompareOne("SELECT 'a  b'", "SELECT 'a b'");
        Assert.Equal(DiffStatus.Different, d.Status);
    }

    [Fact]
    public void SpaceInsideAQuotedIdentifierIsADifference()
    {
        var d = CompareOne("SELECT [a  b] FROM t", "SELECT [a b] FROM t");
        Assert.Equal(DiffStatus.Different, d.Status);
    }

    [Fact]
    public void EscapedQuoteDoesNotEndTheLiteral()
    {
        // 'it''s  here' is one literal; the doubled quote is an escaped quote, not the end of it,
        // so the two spaces inside stay content and the pair is a real difference
        var d = CompareOne("SELECT 'it''s  here'", "SELECT 'it''s here'");
        Assert.Equal(DiffStatus.Different, d.Status);
    }

    [Fact]
    public void LayoutOutsideALiteralIsNotADifference()
    {
        var d = CompareOne("SELECT   'a  b'   FROM t", "SELECT 'a  b'\nFROM t");
        Assert.Equal(DiffStatus.FormattingOnly, d.Status);
    }

    [Fact]
    public void FormattingOnlyKeepsItsOwnTextForThePanes()
    {
        var r = SchemaComparer.Compare(
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Tidy)),
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Ragged)));
        var d = Assert.Single(r.Objects);
        var facet = Assert.Single(d.Facets);
        // the panes show the real layout on both sides, not the flattened text
        Assert.Contains("    SET NOCOUNT ON;", facet.SourceText);
        Assert.Contains("  SET NOCOUNT ON;", facet.TargetText);
        Assert.NotEqual(facet.SourceText, facet.TargetText);
    }

    [Fact]
    public void TablesStillCompareTheirParts()
    {
        var a = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "T" };
        a.Facets["column:A"] = "00001|int NOT NULL"; a.FacetGroups["column:A"] = "Columns";
        var b = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "T" };
        b.Facets["column:A"] = "00001|int NULL"; b.FacetGroups["column:A"] = "Columns";
        var sa = new DatabaseSnapshot { Server = "S", Database = "D" }; sa.Objects[a.Key] = a;
        var sb = new DatabaseSnapshot { Server = "S", Database = "D" }; sb.Objects[b.Key] = b;
        var d = Assert.Single(SchemaComparer.Compare(sa, sb).Objects);
        Assert.Equal(DiffStatus.Different, d.Status);
    }

    // ---- the ladder, on the three rungs, in the order the spec gives -------------------------

    [Fact]
    public void LadderFirstRungRawIdenticalIsSame()
    {
        var d = CompareOne(Tidy, Tidy);
        Assert.Equal(DiffStatus.Same, d.Status);
        Assert.Empty(d.Facets);
    }

    [Fact]
    public void LadderSecondRungRawDiffersNormalisedIdenticalIsFormattingOnly()
    {
        var d = CompareOne(Tidy, Ragged);
        Assert.Equal(DiffStatus.FormattingOnly, d.Status);
    }

    [Fact]
    public void LadderThirdRungRealChangeInsideALiteralIsDifferent()
    {
        var d = CompareOne(
            "CREATE PROCEDURE dbo.P AS\nBEGIN\n    SELECT 'ISSUE' AS K;\nEND",
            "CREATE PROCEDURE dbo.P AS\nBEGIN\n    SELECT 'issue' AS K;\nEND");
        Assert.Equal(DiffStatus.Different, d.Status);
    }

    [Fact]
    public void LadderThirdRungRealChangeInsideAQuotedIdentifierIsDifferent()
    {
        var d = CompareOne(
            "CREATE PROCEDURE dbo.P AS\nBEGIN\n    SELECT [ISSUE NO] FROM dbo.T;\nEND",
            "CREATE PROCEDURE dbo.P AS\nBEGIN\n    SELECT [ISSUE_NO] FROM dbo.T;\nEND");
        Assert.Equal(DiffStatus.Different, d.Status);
    }

    [Fact]
    public void LadderIsDecidedOnTheTextNotOnAHash()
    {
        // the same pair twice: whatever the hashes hold, the answer comes from the two texts
        var a = CompareOne(Tidy, Ragged);
        var b = CompareOne(Tidy, Ragged);
        Assert.Equal(a.Status, b.Status);
        Assert.Equal(DiffStatus.FormattingOnly, a.Status);
    }

    [Fact]
    public void CleanAfterTheScriptHoldsWithAFormattingOnlyPairLeft()
    {
        // the harness contract: after the script the target is clean even when a formatting-only
        // pair remains, because it is not a difference
        var r = SchemaComparer.Compare(
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Tidy),
                 (ObjectKind.Procedure, "dbo", "SP_Y", "CREATE PROCEDURE dbo.SP_Y\nAS\nBEGIN\n    SELECT 1;\nEND")),
            Snap((ObjectKind.Procedure, "dbo", "SP_X", Ragged),
                 (ObjectKind.Procedure, "dbo", "SP_Y", "CREATE PROCEDURE dbo.SP_Y\nAS\nBEGIN\n    SELECT 1;\nEND")));
        var dirty = r.Objects.Where(o => o.Status is DiffStatus.Different or DiffStatus.OnlyInSource
            or DiffStatus.OnlyInTarget or DiffStatus.Failed).ToList();
        Assert.Empty(dirty);
        Assert.Single(r.Objects.Where(o => o.Status == DiffStatus.FormattingOnly));
        Assert.Empty(ScriptGenerator.Generate(r, new ScriptOptions { IncludeDestructive = true }).Statements);
    }

    [Fact]
    public void TheHeadlineNumberIsTheFourChangeStatesAndNothingElse()
    {
        // one of each state, so the headline can only be right one way
        var src = Snap(
            (ObjectKind.Procedure, "dbo", "SAME", "CREATE PROCEDURE dbo.SAME AS SELECT 1"),
            (ObjectKind.Procedure, "dbo", "FMT", "CREATE PROCEDURE dbo.FMT AS\nBEGIN\n    SELECT 1;\nEND"),
            (ObjectKind.Procedure, "dbo", "DIFF", "CREATE PROCEDURE dbo.DIFF AS SELECT 2"),
            (ObjectKind.Procedure, "dbo", "ONLYSRC", "CREATE PROCEDURE dbo.ONLYSRC AS SELECT 3"));
        var tgt = Snap(
            (ObjectKind.Procedure, "dbo", "SAME", "CREATE PROCEDURE dbo.SAME AS SELECT 1"),
            (ObjectKind.Procedure, "dbo", "FMT", "CREATE PROCEDURE dbo.FMT AS\nBEGIN\n  SELECT   1;\nEND"),
            (ObjectKind.Procedure, "dbo", "DIFF", "CREATE PROCEDURE dbo.DIFF AS SELECT 4"),
            (ObjectKind.Procedure, "dbo", "ONLYTGT", "CREATE PROCEDURE dbo.ONLYTGT AS SELECT 5"));
        // a pair that could not be read, which is a real finding and part of the headline
        var brokenSrc = new SchemaObject { Kind = ObjectKind.View, Schema = "dbo", Name = "BROKEN" };
        brokenSrc.Error = "VIEW DEFINITION permission was denied";
        src.Objects[brokenSrc.Key] = brokenSrc;
        var brokenTgt = new SchemaObject { Kind = ObjectKind.View, Schema = "dbo", Name = "BROKEN" };
        brokenTgt.Error = "VIEW DEFINITION permission was denied";
        tgt.Objects[brokenTgt.Key] = brokenTgt;

        var r = SchemaComparer.Compare(src, tgt);
        Assert.Equal(1, r.Counts.Same);
        Assert.Equal(1, r.Counts.FormattingOnly);
        Assert.Equal(1, r.Counts.Different);
        Assert.Equal(1, r.Counts.OnlyInSource);
        Assert.Equal(1, r.Counts.OnlyInTarget);
        Assert.Equal(1, r.Counts.Failed);

        // the number the hero shows: different + only in source + only in target + could not be read
        Assert.Equal(4, r.Counts.Changed);
        Assert.Equal(r.Counts.Different + r.Counts.OnlyInSource + r.Counts.OnlyInTarget + r.Counts.Failed, r.Counts.Changed);
        // formatting only is outside it, and every object is in exactly one state
        Assert.NotEqual(r.Counts.Changed + r.Counts.FormattingOnly, r.Counts.Changed);
        Assert.Equal(6, r.Counts.Total);
        Assert.Equal(r.Objects.Count, r.Counts.Total);
    }
}
