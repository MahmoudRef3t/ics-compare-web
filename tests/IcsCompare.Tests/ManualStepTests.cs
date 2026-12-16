using IcsCompare.Web.Core;
using IcsCompare.Web.Data;
using Xunit;

namespace IcsCompare.Tests;

public class ManualStepTests
{
    private static ScriptStatement Col(string table, string column, string type = "INT") => new()
    {
        Group = "Alter", ObjectName = table, Kind = "COLUMN",
        Text = $"ALTER TABLE [dbo].[{table}] ADD [{column}] {type} NOT NULL;\nGO"
    };

    private static readonly IReadOnlySet<string> Empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ANotNullColumnAddIsRecognised()
    {
        Assert.True(ManualSteps.IsNotNullColumnAdd("ALTER TABLE [dbo].[COMPANY] ADD [CHK_PRINTER] BIT NOT NULL;\nGO", out var t));
        Assert.Equal("dbo.company", t);
        Assert.Equal("CHK_PRINTER", ManualSteps.ColumnNameOf("ALTER TABLE [dbo].[COMPANY] ADD [CHK_PRINTER] BIT NOT NULL;\nGO"));
    }

    [Fact]
    public void ANullableColumnAddOrOneWithItsOwnDefaultIsNotAManualStep()
    {
        Assert.False(ManualSteps.IsNotNullColumnAdd("ALTER TABLE [dbo].[COMPANY] ADD [A] INT NULL;\nGO", out _));
        Assert.False(ManualSteps.IsNotNullColumnAdd("ALTER TABLE [dbo].[COMPANY] ADD [A] INT NOT NULL DEFAULT 0;\nGO", out _));
        Assert.False(ManualSteps.IsNotNullColumnAdd("ALTER TABLE [dbo].[COMPANY] ADD CONSTRAINT [PK] PRIMARY KEY ([ID]);\nGO", out _));
    }

    [Fact]
    public void TheStepIsOnlyManualWhenTheTableHoldsRows()
    {
        var st = Col("COMPANY", "CHK_PRINTER");
        Assert.Empty(ManualSteps.Find(new[] { (0, st) }, Empty));

        var filled = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.company" };
        var found = ManualSteps.Find(new[] { (0, st) }, filled);
        Assert.Single(found);
        Assert.Contains("NOT NULL", found[0].Why);
        Assert.Contains("CHK_PRINTER", found[0].Why);
    }

    [Fact]
    public void TheStatementsBehindItOnTheSameTableAreMarkedToo()
    {
        var chosen = new (int, ScriptStatement)[]
        {
            (0, Col("PRWORK_MODULES", "ShowAKAR")),
            (1, new ScriptStatement { Group = "Alter", ObjectName = "dbo.PRWORK_MODULES", Kind = "DEFAULT",
                Text = "ALTER TABLE [dbo].[PRWORK_MODULES] ADD CONSTRAINT [DF_x] DEFAULT (0) FOR [ShowAKAR];\nGO" }),
            (2, new ScriptStatement { Group = "Alter", ObjectName = "dbo.OTHER", Kind = "COLUMN",
                Text = "ALTER TABLE [dbo].[OTHER] ADD [B] INT NULL;\nGO" })
        };
        var filled = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.prwork_modules" };
        var found = ManualSteps.Find(chosen, filled);

        Assert.Equal(2, found.Count);
        Assert.Contains(found, f => f.Index == 0);
        Assert.Contains(found, f => f.Index == 1 && f.Why.Contains("belongs to a table"));
        Assert.DoesNotContain(found, f => f.Index == 2);
    }

    [Fact]
    public void AStatementForAnObjectThatIsAlreadyThereIsSentAsAlter()
    {
        var st = new ScriptStatement
        {
            Group = "Create", Kind = "PROCEDURE", ObjectName = "dbo.STQ_CONV_PRINT",
            Schema = "dbo", Name = "STQ_CONV_PRINT",
            Text = "CREATE PROCEDURE [dbo].[STQ_CONV_PRINT] AS SELECT 1;\nGO"
        };
        var resolved = SyncRunner.Resolve(new[] { (0, st) },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.STQ_CONV_PRINT" });

        Assert.Equal("ALTER", SchemaStatementGuard.FirstVerb(resolved[0].Statement.Text));
        Assert.Contains("ALTER", resolved[0].Rewritten);
    }

    [Fact]
    public void AStatementForAnObjectThatIsGoneIsSentAsCreate()
    {
        var st = new ScriptStatement
        {
            Group = "Alter", Kind = "PROCEDURE", ObjectName = "dbo.GONE", Schema = "dbo", Name = "GONE",
            Text = "ALTER PROCEDURE [dbo].[GONE] AS SELECT 1;\nGO"
        };
        var resolved = SyncRunner.Resolve(new[] { (0, st) }, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal("CREATE", SchemaStatementGuard.FirstVerb(resolved[0].Statement.Text));
        Assert.Contains("CREATE", resolved[0].Rewritten);
    }

    [Fact]
    public void AnObjectThatIsMissingStaysCreate()
    {
        var st = new ScriptStatement
        {
            Group = "Create", Kind = "VIEW", ObjectName = "dbo.NEW", Schema = "dbo", Name = "NEW",
            Text = "CREATE VIEW [dbo].[NEW] AS SELECT 1 AS X;\nGO"
        };
        var resolved = SyncRunner.Resolve(new[] { (0, st) }, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal("CREATE", SchemaStatementGuard.FirstVerb(resolved[0].Statement.Text));
        Assert.Null(resolved[0].Rewritten);
    }

    [Fact]
    public void ATableCreateIsNeverRewrittenIntoAnAlter()
    {
        var st = new ScriptStatement
        {
            Group = "Create", Kind = "TABLE", ObjectName = "dbo.T", Schema = "dbo", Name = "T",
            Text = "CREATE TABLE [dbo].[T] ([ID] INT);\nGO"
        };
        var resolved = SyncRunner.Resolve(new[] { (0, st) },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.T" });

        Assert.Equal("CREATE", SchemaStatementGuard.FirstVerb(resolved[0].Statement.Text));
        Assert.Null(resolved[0].Rewritten);
    }
}
