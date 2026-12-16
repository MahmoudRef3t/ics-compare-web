using IcsCompare.Web.Data;
using Xunit;

public class SqlGuardTests
{
    [Theory]
    [InlineData("SELECT name FROM sys.databases")]
    [InlineData("SELECT o.object_id, s.name FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id")]
    [InlineData("SELECT m.object_id, m.definition FROM sys.sql_modules m WHERE m.object_id IN (@p0)")]
    [InlineData("SELECT pr.name FROM sys.database_permissions p JOIN sys.database_principals pr ON pr.principal_id = p.grantee_principal_id")]
    [InlineData("SELECT CONVERT(nvarchar(20), SERVERPROPERTY('ProductVersion')), DB_NAME()")]
    public void CatalogReadsAreAllowed(string sql)
    {
        Assert.Empty(SqlGuard.Find(sql));
        SqlGuard.AssertReadOnly(sql);
    }

    [Theory]
    [InlineData("SELECT EMP_CODE FROM dbo.ST_EMP")]
    [InlineData("SELECT TOP (10) * FROM ST_ISSUE")]
    [InlineData("SELECT 1 FROM [dbo].[سجل_المخزون]")]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT a FROM dbo.SECRET")]
    public void UserTableReadsAreRefused(string sql)
    {
        Assert.NotEmpty(SqlGuard.Find(sql));
        Assert.Throws<InvalidOperationException>(() => SqlGuard.AssertReadOnly(sql));
    }

    [Fact]
    public void DdlIsNotTreatedAsARead()
    {
        const string ddl = "ALTER TABLE [dbo].[ST_ISSUE] ADD CONSTRAINT [CK] CHECK (AMOUNT >= 0)";
        Assert.Empty(SqlGuard.Find(ddl));
        SqlGuard.AssertReadOnly(ddl);
    }

    [Fact]
    public void LiteralsAndCommentsDoNotConfuseIt()
    {
        const string sql = "SELECT name FROM sys.databases -- from dbo.SECRET\nWHERE name <> 'FROM dbo.OTHER'";
        Assert.Empty(SqlGuard.Find(sql));
    }
}
