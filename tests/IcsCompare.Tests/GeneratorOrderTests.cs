using IcsCompare.Web.Core;
using IcsCompare.Web.Data;
using Xunit;

/// <summary>
/// Three defects a real run on SQL Server 2008 found: a procedure that ran before the column it
/// reads was added, a DEFAULT constraint added on a column that already had one, and a GO inside a
/// block comment that split a procedure in half.
/// </summary>
public class GeneratorOrderTests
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

    [Fact]
    public void ANewColumnIsAddedBeforeTheProcedureThatReadsIt()
    {
        // target: the table without the column, and the procedure reading it
        var tgtTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "ST_ITEMS" };
        tgtTable.Facets["column:ITEM_NO"] = "00001|int NOT NULL"; tgtTable.FacetGroups["column:ITEM_NO"] = "Columns";
        var tgtProc = new SchemaObject { Kind = ObjectKind.Procedure, Schema = "dbo", Name = "SP_ITEMS_SAVE" };
        tgtProc.SetDefinition("CREATE PROCEDURE dbo.SP_ITEMS_SAVE AS BEGIN SELECT ITEM_NO FROM dbo.ST_ITEMS; END", true);
        var tgt = new DatabaseSnapshot { Server = "S", Database = "D" };
        tgt.Objects[tgtTable.Key] = tgtTable;
        tgt.Objects[tgtProc.Key] = tgtProc;

        // source: the table with OK_NO, and the procedure that reads it
        var srcTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "ST_ITEMS" };
        srcTable.Facets["column:ITEM_NO"] = "00001|int NOT NULL"; srcTable.FacetGroups["column:ITEM_NO"] = "Columns";
        srcTable.Facets["column:OK_NO"] = "00002|int NULL"; srcTable.FacetGroups["column:OK_NO"] = "Columns";
        var srcProc = new SchemaObject { Kind = ObjectKind.Procedure, Schema = "dbo", Name = "SP_ITEMS_SAVE" };
        srcProc.SetDefinition("CREATE PROCEDURE dbo.SP_ITEMS_SAVE AS BEGIN SELECT ITEM_NO, OK_NO FROM dbo.ST_ITEMS; END", true);
        var src = new DatabaseSnapshot { Server = "S", Database = "D" };
        src.Objects[srcTable.Key] = srcTable;
        src.Objects[srcProc.Key] = srcProc;

        var script = ScriptGenerator.Generate(SchemaComparer.Compare(src, tgt), new ScriptOptions());
        var addColumn = script.Statements.ToList().FindIndex(s => s.Text.Contains("ADD [OK_NO]", StringComparison.OrdinalIgnoreCase));
        var alterProc = script.Statements.ToList().FindIndex(s => s.Kind == "PROCEDURE");
        Assert.True(addColumn >= 0, "the column is added: " + string.Join(" | ", script.Statements.Select(x => x.Kind + " " + x.ObjectName)));
        Assert.True(alterProc >= 0, "the procedure is altered");
        Assert.True(addColumn < alterProc,
            "the column has to exist before the procedure runs: " + string.Join(" | ", script.Statements.Select(x => x.Kind + " " + x.ObjectName)));
    }

    [Fact]
    public void ADefaultOnAColumnThatAlreadyHasOneDropsTheOldOneFirst()
    {
        var tgtTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "ST_ITEMS" };
        tgtTable.Facets["column:IS_ACTIVE"] = "00001|bit NOT NULL"; tgtTable.FacetGroups["column:IS_ACTIVE"] = "Columns";
        tgtTable.Facets["default:DF_ITEMS_OLD"] = "DEFAULT ((1)) FOR [IS_ACTIVE]"; tgtTable.FacetGroups["default:DF_ITEMS_OLD"] = "Defaults";
        var tgt = new DatabaseSnapshot { Server = "S", Database = "D" }; tgt.Objects[tgtTable.Key] = tgtTable;

        var srcTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "ST_ITEMS" };
        srcTable.Facets["column:IS_ACTIVE"] = "00001|bit NOT NULL"; srcTable.FacetGroups["column:IS_ACTIVE"] = "Columns";
        srcTable.Facets["default:DF_ITEMS_ACTIVE"] = "DEFAULT ((0)) FOR [IS_ACTIVE]"; srcTable.FacetGroups["default:DF_ITEMS_ACTIVE"] = "Defaults";
        var src = new DatabaseSnapshot { Server = "S", Database = "D" }; src.Objects[srcTable.Key] = srcTable;

        var script = ScriptGenerator.Generate(SchemaComparer.Compare(src, tgt), new ScriptOptions());
        var texts = script.Statements.Select(s => s.Text).ToList();
        var dropOld = texts.FindIndex(t => t.Contains("DROP CONSTRAINT [DF_ITEMS_OLD]", StringComparison.OrdinalIgnoreCase));
        var addNew = texts.FindIndex(t => t.Contains("ADD CONSTRAINT [DF_ITEMS_ACTIVE]", StringComparison.OrdinalIgnoreCase));
        Assert.True(dropOld >= 0, "the default already bound on the target is dropped: " + string.Join(" | ", texts));
        Assert.True(addNew >= 0, "the new default is added: " + string.Join(" | ", texts));
        Assert.True(dropOld < addNew, "the drop comes before the add: " + string.Join(" | ", texts));
    }

    [Fact]
    public void AGoInsideABlockCommentDoesNotSplitTheBatch()
    {
        var body = "CREATE PROCEDURE dbo.SP_C AS\n/*\nGO\nthis line is inside a comment\n*/\nBEGIN\n    SELECT 1;\nEND";
        var batches = SyncRunner.Batches(body);
        Assert.Single(batches);
        Assert.Contains("this line is inside a comment", batches[0]);
        // and the comment is still closed, which is what the server complained about
        Assert.Equal(1, batches[0].Split("/*").Length - 1);
        Assert.Equal(1, batches[0].Split("*/").Length - 1);
    }

    [Fact]
    public void AGoInsideALineCommentOrALiteralDoesNotSplit()
    {
        var body = "SELECT 'GO' AS K -- GO\nFROM dbo.T\nGO\nSELECT 2";
        var batches = SyncRunner.Batches(body);
        Assert.Equal(2, batches.Count);
        Assert.Contains("FROM dbo.T", batches[0]);
        Assert.Equal("SELECT 2", batches[1]);
    }

    [Fact]
    public void RealBatchSeparatorsStillSplit()
    {
        var batches = SyncRunner.Batches("SELECT 1;\nGO\nSELECT 2;\nGO\n");
        Assert.Equal(2, batches.Count);
    }

    [Fact]
    public void DroppingAColumnDropsTheDefaultBoundToItFirst()
    {
        // the sync path built its script from the same comparison: the target has OLD_FLAG with a
        // default bound to it, the source does not have the column at all
        var tgtTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "ST_ISSUE" };
        tgtTable.Facets["column:OLD_FLAG"] = "00001|bit NOT NULL"; tgtTable.FacetGroups["column:OLD_FLAG"] = "Columns";
        tgtTable.Facets["default:DF_ST_ISSUE_OLD"] = "DEFAULT ((0)) FOR [OLD_FLAG]"; tgtTable.FacetGroups["default:DF_ST_ISSUE_OLD"] = "Defaults";
        var tgt = new DatabaseSnapshot { Server = "S", Database = "D" }; tgt.Objects[tgtTable.Key] = tgtTable;

        var srcTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "ST_ISSUE" };
        srcTable.Facets["column:ISSUE_NO"] = "00001|int NOT NULL"; srcTable.FacetGroups["column:ISSUE_NO"] = "Columns";
        var src = new DatabaseSnapshot { Server = "S", Database = "D" }; src.Objects[srcTable.Key] = srcTable;

        var script = ScriptGenerator.Generate(SchemaComparer.Compare(src, tgt), new ScriptOptions { IncludeDestructive = true });
        var texts = script.Statements.Select(x => x.Text).ToList();
        var dropConstraint = texts.FindIndex(t => t.Contains("DROP CONSTRAINT [DF_ST_ISSUE_OLD]", StringComparison.OrdinalIgnoreCase));
        var dropColumn = texts.FindIndex(t => t.Contains("DROP COLUMN [OLD_FLAG]", StringComparison.OrdinalIgnoreCase));
        Assert.True(dropConstraint >= 0, "the default bound to the column is dropped: " + string.Join(" | ", texts));
        Assert.True(dropColumn >= 0, "the column is dropped: " + string.Join(" | ", texts));
        Assert.True(dropConstraint < dropColumn,
            "the constraint has to go before the column: " + string.Join(" | ", texts));
    }

    [Fact]
    public void EveryPathUsesTheSamePhaseOrder()
    {
        // whatever route built the script (compare or sync), the phase order is the same function
        var tgtTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "T" };
        tgtTable.Facets["column:A"] = "00001|int NOT NULL"; tgtTable.FacetGroups["column:A"] = "Columns";
        tgtTable.Facets["default:DF_A"] = "DEFAULT ((0)) FOR [A]"; tgtTable.FacetGroups["default:DF_A"] = "Defaults";
        var tgt = new DatabaseSnapshot { Server = "S", Database = "D" }; tgt.Objects[tgtTable.Key] = tgtTable;
        var srcTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "T" };
        srcTable.Facets["column:B"] = "00001|int NOT NULL"; srcTable.FacetGroups["column:B"] = "Columns";
        var src = new DatabaseSnapshot { Server = "S", Database = "D" }; src.Objects[srcTable.Key] = srcTable;

        var script = ScriptGenerator.Generate(SchemaComparer.Compare(src, tgt), new ScriptOptions { IncludeDestructive = true });
        var phases = script.Statements.Select(ScriptGenerator.Phase).ToList();
        Assert.Equal(phases.OrderBy(x => x).ToList(), phases);
    }
}
