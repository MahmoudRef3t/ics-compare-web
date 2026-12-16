using IcsCompare.Web.Core;
using Xunit;

public class NormalizationTests
{
    private static SchemaObject Proc(string body)
    {
        var o = new SchemaObject { Kind = ObjectKind.Procedure, Schema = "dbo", Name = "X" };
        o.SetDefinition(body, true);
        return o;
    }

    [Fact]
    public void WhitespaceOnlyDifferenceIsSame()
    {
        var a = Proc("CREATE PROCEDURE dbo.SP_WS_ONLY\n    @ID int\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT  EMP_CODE,\n            EMP_NAME\n    FROM    dbo.ST_EMP\n    WHERE   EMP_CODE <> ''\n      AND   @ID > 0;\nEND");
        var b = Proc("CREATE PROCEDURE dbo.SP_WS_ONLY\n    @ID int\nAS\nBEGIN\n  SET NOCOUNT ON;\n  SELECT EMP_CODE, EMP_NAME\n  FROM dbo.ST_EMP\n  WHERE EMP_CODE <> '' AND @ID > 0;\nEND");
        Assert.True(a.Hash == b.Hash, "A: [" + TextNormalizer.Flatten(a.Definition!) + "]\nB: [" + TextNormalizer.Flatten(b.Definition!) + "]");
    }

    [Fact]
    public void CaseInsideLiteralIsDifferent()
    {
        var a = Proc("SELECT CASE WHEN 1 = 1 THEN 'Active' ELSE 'Inactive' END");
        var b = Proc("SELECT CASE WHEN 1 = 1 THEN 'active' ELSE 'Inactive' END");
        Assert.NotEqual(a.Hash, b.Hash);
    }

    [Fact]
    public void IdenticalViewsHashEqual()
    {
        const string view = "CREATE VIEW hr.V_EMP_LIST AS\nSELECT e.EMP_CODE, e.EMP_NAME, d.DEPT_NAME\nFROM dbo.ST_EMP e\nLEFT JOIN dbo.ST_DEPT d ON d.DEPT_ID = e.DEPT_ID";
        Assert.Equal(Proc(view).Hash, Proc(view).Hash);
    }
}
