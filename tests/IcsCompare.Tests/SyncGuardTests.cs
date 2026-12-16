using IcsCompare.Web.Core;
using IcsCompare.Web.Data;
using Xunit;

namespace IcsCompare.Tests;

public class SyncGuardTests
{
    private static readonly string[] Generated =
    {
        "CREATE PROCEDURE [dbo].[P] AS SELECT 1;",
        "ALTER TABLE [dbo].[T] DROP COLUMN [C];",
        "GRANT SELECT ON [dbo].[T] TO [app];"
    };

    [Fact]
    public void AcceptsOnlyGeneratedSchemaStatements()
    {
        foreach (var sql in Generated) SchemaStatementGuard.AssertGenerated(sql, Generated);
    }

    [Fact]
    public void RefusesAStatementTheComparisonDidNotGenerate()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            SchemaStatementGuard.AssertGenerated("DROP TABLE [dbo].[T]", Generated));
        Assert.Contains("did not generate", ex.Message);
    }

    [Fact]
    public void RefusesDataStatements()
    {
        var data = new[] { "DELETE FROM [dbo].[T]", "UPDATE [dbo].[T] SET [C] = 1", "INSERT INTO [dbo].[T] VALUES (1)" };
        foreach (var sql in data)
            Assert.Throws<InvalidOperationException>(() => SchemaStatementGuard.AssertGenerated(sql, data));
    }

    [Fact]
    public void ReadsTheVerbPastComments()
    {
        Assert.Equal("ALTER", SchemaStatementGuard.FirstVerb("-- a note\n/* block */\n  alter table [dbo].[T] add [C] int;"));
        Assert.Equal("CREATE", SchemaStatementGuard.FirstVerb("create procedure [dbo].[P] as select 1"));
        Assert.Equal("", SchemaStatementGuard.FirstVerb("   "));
    }

    [Fact]
    public void RefusesAnEmptyStatement()
    {
        Assert.Throws<InvalidOperationException>(() => SchemaStatementGuard.AssertGenerated("   ", new[] { "   " }));
    }

    [Fact]
    public void RollbackFilesLiveOutsideTheRepository()
    {
        var dir = SyncRunner.RollbackDirectory();
        Assert.True(Path.IsPathRooted(dir));
        var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        Assert.False(Path.GetFullPath(dir).StartsWith(repo, StringComparison.Ordinal), dir + " is inside " + repo);
        Assert.DoesNotContain("App_Data", dir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RollbackDirectoryHonoursTheOverride()
    {
        var previous = Environment.GetEnvironmentVariable("ICSCMPARE_ROLLBACK_DIR");
        try
        {
            Environment.SetEnvironmentVariable("ICSCMPARE_ROLLBACK_DIR", "/var/tmp/chosen-rollback");
            Assert.Equal("/var/tmp/chosen-rollback", SyncRunner.RollbackDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ICSCMPARE_ROLLBACK_DIR", previous);
        }
    }

    // ---- the generator's verb must match the target ------------------------------------------

    private static ComparisonResult CompareWith(params (ObjectKind Kind, string Name, DiffStatus Status)[] objects)
    {
        var result = new ComparisonResult
        {
            Source = new DatabaseSnapshot { Server = "s", Database = "src" },
            Target = new DatabaseSnapshot { Server = "s", Database = "tgt" }
        };
        foreach (var (kind, name, status) in objects)
        {
            var diff = new ObjectDiff { Kind = kind, Schema = "dbo", Name = name, Status = status };
            if (status != DiffStatus.OnlyInTarget)
                diff.Facets.Add(new FacetDiff
                {
                    Group = "Definition",
                    Name = "definition",
                    SourceText = "CREATE " + Word(kind) + " [dbo].[" + name + "] AS SELECT 1;",
                    Status = status == DiffStatus.Different ? FacetStatus.Changed : FacetStatus.Added
                });
            result.Objects.Add(diff);
        }
        return result;
    }

    private static string Word(ObjectKind kind) => kind switch
    {
        ObjectKind.View => "VIEW",
        ObjectKind.Function => "FUNCTION",
        ObjectKind.Trigger => "TRIGGER",
        _ => "PROCEDURE"
    };

    [Fact]
    public void AChangedModuleOnTheTargetIsAlteredNeverCreated()
    {
        var result = CompareWith(
            (ObjectKind.Procedure, "P_ONE", DiffStatus.Different),
            (ObjectKind.View, "V_ONE", DiffStatus.Different),
            (ObjectKind.Function, "F_ONE", DiffStatus.Different),
            (ObjectKind.Trigger, "T_ONE", DiffStatus.Different));

        var script = ScriptGenerator.Generate(result, new ScriptOptions { IncludeDestructive = true });
        Assert.Equal(4, script.Statements.Count);
        foreach (var st in script.Statements)
        {
            Assert.Equal("ALTER", SchemaStatementGuard.FirstVerb(st.Text));
            Assert.Equal("Alter", st.Group);
            Assert.Contains("ALTER " + st.Kind + " [dbo].[", st.Text);
        }
    }

    [Fact]
    public void AModuleMissingFromTheTargetIsCreated()
    {
        var result = CompareWith(
            (ObjectKind.Procedure, "P_NEW", DiffStatus.OnlyInSource),
            (ObjectKind.View, "V_NEW", DiffStatus.OnlyInSource),
            (ObjectKind.Function, "F_NEW", DiffStatus.OnlyInSource),
            (ObjectKind.Trigger, "T_NEW", DiffStatus.OnlyInSource));

        var script = ScriptGenerator.Generate(result, new ScriptOptions { IncludeDestructive = true });
        Assert.Equal(4, script.Statements.Count);
        foreach (var st in script.Statements)
        {
            Assert.Equal("CREATE", SchemaStatementGuard.FirstVerb(st.Text));
            Assert.Equal("Create", st.Group);
        }
    }

    [Fact]
    public void NeverReliesOnCreateOrAlter()
    {
        var result = CompareWith((ObjectKind.Procedure, "P_ONE", DiffStatus.Different));
        var script = ScriptGenerator.Generate(result, new ScriptOptions { IncludeDestructive = true });
        Assert.DoesNotContain("OR ALTER", script.Statements[0].Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ACreateStatementCarriesTheObjectItWouldMake()
    {
        var result = CompareWith((ObjectKind.View, "V_NEW", DiffStatus.OnlyInSource));
        var st = ScriptGenerator.Generate(result, new ScriptOptions { IncludeDestructive = true }).Statements[0];
        Assert.Equal("dbo", st.Schema);
        Assert.Equal("V_NEW", st.Name);
    }

    // ---- the pre-flight check ---------------------------------------------------------------

    [Fact]
    public void PreflightRefusesACreateOnAnObjectTheTargetAlreadyHas()
    {
        var st = new ScriptStatement
        {
            Group = "Create", Kind = "VIEW", ObjectName = "dbo.V_EXISTS",
            Schema = "dbo", Name = "V_EXISTS",
            Text = "CREATE VIEW [dbo].[V_EXISTS] AS SELECT 1 AS X;"
        };
        var conflicts = SyncRunner.Conflicts(new[] { (7, st) }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.v_exists" });
        Assert.Single(conflicts);
        Assert.Equal(7, conflicts[0].Index);
        Assert.Equal("dbo.V_EXISTS", conflicts[0].ObjectName);
    }

    [Fact]
    public void PreflightAllowsACreateOnAnObjectTheTargetDoesNotHave()
    {
        var st = new ScriptStatement
        {
            Group = "Create", Kind = "VIEW", ObjectName = "dbo.V_NEW",
            Schema = "dbo", Name = "V_NEW",
            Text = "CREATE VIEW [dbo].[V_NEW] AS SELECT 1 AS X;"
        };
        Assert.Empty(SyncRunner.Conflicts(new[] { (0, st) }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.v_exists" }));
    }

    // ---- every failure path names its cause -------------------------------------------------

    [Theory]
    [InlineData(2714, "the object already exists on the target")]
    [InlineData(208, "an object this statement needs is missing on the target")]
    [InlineData(2812, "an object this statement needs is missing on the target")]
    [InlineData(229, "the login does not have permission on the target")]
    [InlineData(262, "the login does not have permission on the target")]
    [InlineData(1205, "the statement deadlocked with another session")]
    [InlineData(1222, "the object is locked by another session")]
    [InlineData(8152, "a value does not fit the target column")]
    [InlineData(156, "a generated statement is not valid on this server")]
    [InlineData(233, "the connection to the target dropped mid-run")]
    [InlineData(-2, "the statement ran past the command timeout")]
    public void EveryServerFailureIsNamed(int number, string cause)
        => Assert.Equal(cause, SyncRunner.Classify(number, 16).Cause);

    [Fact]
    public void AnUnknownFailureStillSaysWhatHappened()
    {
        var f = SyncRunner.Classify(99999, 16);
        Assert.Equal("the server refused the statement", f.Cause);
        Assert.NotEmpty(f.Hint);
        Assert.Equal("the server ended the session", SyncRunner.Classify(99999, 20).Cause);
    }

    // ---- dependency order --------------------------------------------------------------------

    private static ScriptStatement Stmt(string name, string kind = "PROCEDURE", string group = "Alter")
        => new() { Group = group, ObjectName = name, Kind = kind, Text = "ALTER " + kind + " " + name + " AS SELECT 1;" };

    [Fact]
    public void ADependentObjectComesAfterWhatItNeeds()
    {
        var statements = new[] { Stmt("dbo.V_TOP", "VIEW"), Stmt("dbo.V_MIDDLE", "VIEW"), Stmt("dbo.V_BASE", "VIEW") };
        var deps = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["dbo.v_top"] = new[] { "dbo.v_middle" },
            ["dbo.v_middle"] = new[] { "dbo.v_base" }
        };
        var ordered = ScriptGenerator.OrderByDependency(statements, deps);
        Assert.Equal(new[] { "dbo.V_BASE", "dbo.V_MIDDLE", "dbo.V_TOP" }, ordered.Select(x => x.ObjectName));
    }

    [Fact]
    public void IndependentObjectsKeepTheirOrder()
    {
        var statements = new[] { Stmt("dbo.A"), Stmt("dbo.B"), Stmt("dbo.C") };
        var ordered = ScriptGenerator.OrderByDependency(statements,
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(new[] { "dbo.A", "dbo.B", "dbo.C" }, ordered.Select(x => x.ObjectName));
    }

    [Fact]
    public void ACycleStillProducesEveryStatement()
    {
        var statements = new[] { Stmt("dbo.A"), Stmt("dbo.B") };
        var deps = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["dbo.a"] = new[] { "dbo.b" },
            ["dbo.b"] = new[] { "dbo.a" }
        };
        var ordered = ScriptGenerator.OrderByDependency(statements, deps);
        Assert.Equal(2, ordered.Count);
        Assert.Equal(new[] { "dbo.A", "dbo.B" }, ordered.Select(x => x.ObjectName));
    }

    [Fact]
    public void AnIdentifierTooLongForSqlServerIsSkippedWithAWarning()
    {
        var result = CompareWith((ObjectKind.Procedure, new string('x', 129), DiffStatus.OnlyInSource));
        var script = ScriptGenerator.Generate(result, new ScriptOptions { IncludeDestructive = true });
        Assert.Empty(script.Statements);
        Assert.Contains(script.Warnings, w => w.Contains("128 characters"));
    }
}
