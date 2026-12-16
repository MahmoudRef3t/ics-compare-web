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
}
