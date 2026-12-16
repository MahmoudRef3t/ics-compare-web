using IcsCompare.Web.Core;
using Xunit;

namespace IcsCompare.Tests;

public class UndoTests
{
    private static ScriptStatement St(string kind, string name, string text, string? schema = null, string? bare = null) =>
        new() { Group = "Create", Kind = kind, ObjectName = name, Text = text, Schema = schema, Name = bare };

    private static readonly IReadOnlyDictionary<string, string?> None =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void CreateTableIsUndoneWithADrop()
    {
        var undo = UndoScript.Build(new[]
        {
            (0, St("Table", "dbo.PROBE", "CREATE TABLE [dbo].[PROBE] ([ID] INT NOT NULL);", "dbo", "PROBE"))
        }, None);

        Assert.Single(undo);
        Assert.True(undo[0].HasText);
        Assert.Contains("DROP TABLE [dbo].[PROBE]", undo[0].Text);
    }

    [Fact]
    public void CreateProcedureIsUndoneWithADropAndTheNameIsTakenFromTheObjectName()
    {
        var undo = UndoScript.Build(new[]
        {
            (3, St("PROCEDURE", "dbo.SP_NEW", "CREATE PROCEDURE [dbo].[SP_NEW] AS SELECT 1;"))
        }, None);

        Assert.Single(undo);
        Assert.Contains("DROP PROCEDURE [dbo].[SP_NEW]", undo[0].Text);
    }

    [Fact]
    public void AlterIsUndoneByPuttingTheTargetsPreviousDefinitionBack()
    {
        var previous = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["dbo.SP_ISSUE_SAVE"] = "CREATE PROCEDURE [dbo].[SP_ISSUE_SAVE] AS SELECT 1;"
        };
        var undo = UndoScript.Build(new[]
        {
            (7, St("PROCEDURE", "dbo.SP_ISSUE_SAVE", "ALTER PROCEDURE [dbo].[SP_ISSUE_SAVE] AS SELECT 2;"))
        }, previous);

        Assert.Single(undo);
        Assert.Contains("ALTER PROCEDURE [dbo].[SP_ISSUE_SAVE] AS SELECT 1;", undo[0].Text);
        Assert.DoesNotContain("SELECT 2", undo[0].Text);
    }

    [Fact]
    public void AnAlterWithNoRecordedDefinitionIsNamedInsteadOfGuessed()
    {
        var undo = UndoScript.Build(new[]
        {
            (7, St("PROCEDURE", "dbo.SP_ISSUE_SAVE", "ALTER PROCEDURE [dbo].[SP_ISSUE_SAVE] AS SELECT 2;"))
        }, None);

        Assert.Single(undo);
        Assert.False(undo[0].HasText);
        Assert.Contains("not recorded", undo[0].Why);
    }

    [Fact]
    public void ACreateThatCannotBeUndoneAutomaticallySaysSo()
    {
        var undo = UndoScript.Build(new[]
        {
            (2, St("INDEX", "dbo.ST_ISSUE.IX_A", "CREATE INDEX [IX_A] ON [dbo].[ST_ISSUE] ([A]);"))
        }, None);

        Assert.Single(undo);
        Assert.False(undo[0].HasText);
        Assert.Contains("cannot be undone", undo[0].Why);
    }

    [Fact]
    public void TheScriptListsOnlyWhatAppliedAndCountsWhatHasToBeDoneByHand()
    {
        var undo = UndoScript.Build(new[]
        {
            (0, St("Table", "dbo.PROBE", "CREATE TABLE [dbo].[PROBE] ([ID] INT);", "dbo", "PROBE")),
            (1, St("INDEX", "dbo.PROBE.IX_A", "CREATE INDEX [IX_A] ON [dbo].[PROBE] ([ID]);"))
        }, None);

        var text = UndoScript.Render(undo, "-- undo");

        Assert.Contains("-- undo statements: 1", text);
        Assert.Contains("-- statements with no automatic undo: 1", text);
        Assert.Contains("DROP TABLE [dbo].[PROBE]", text);
        Assert.Contains("-- NOT UNDONE", text);
        Assert.Contains("-- [0] TABLE dbo.PROBE", text);
    }

    [Fact]
    public void AnEmptySelectionRendersNothingToUndo()
    {
        var text = UndoScript.Render(UndoScript.Build(Array.Empty<(int, ScriptStatement)>(), None), "-- undo");
        Assert.Contains("nothing to undo", text);
    }

    [Fact]
    public void NamesWithBracketsAreEscaped()
    {
        var undo = UndoScript.Build(new[]
        {
            (0, St("Table", "dbo.ODD]NAME", "CREATE TABLE [dbo].[ODD]]NAME] ([ID] INT);", "dbo", "ODD]NAME"))
        }, None);

        Assert.Contains("DROP TABLE [dbo].[ODD]]NAME]", undo[0].Text);
    }
}
