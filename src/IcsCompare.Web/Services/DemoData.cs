using IcsCompare.Web.Core;

namespace IcsCompare.Web.Services;

/// <summary>
/// Sample snapshots for looking at the screens without a SQL Server.
/// Enabled only when ICSCMPARE_DEMO=1, and the interface labels it as sample data.
/// </summary>
public static class DemoData
{
    /// <summary>
    /// The sample carries the shape of his real databases, so the screens are judged at the counts they
    /// will really show: 4,024 objects, 3,269 of them procedures, 582 tables.
    /// </summary>
    public static (DatabaseSnapshot Source, DatabaseSnapshot Target) Build()
        => (Make("SQLPROD01\\ICS", "ICS_PROD", true), Make("SQLTEST01\\ICS", "ICS_TEST", false));

    private static readonly (ObjectKind Kind, int Count)[] Bulk =
    {
        (ObjectKind.Table, 578),
        (ObjectKind.View, 80),
        (ObjectKind.Procedure, 3260),
        (ObjectKind.Function, 14),
        (ObjectKind.Trigger, 72)
    };

    private static DatabaseSnapshot Make(string server, string database, bool isSource)
    {
        var snap = new DatabaseSnapshot { Server = server, Database = database, MajorVersion = 16, CompletedUtc = DateTime.UtcNow };

        void Table(string name, params (string Group, string Key, string Text)[] facets)
        {
            var t = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = name };
            foreach (var f in facets) { t.Facets[f.Key] = f.Text; t.FacetGroups[f.Key] = f.Group; }
            snap.Objects[t.Key] = t;
        }
        (string, string, string) Col(string name, string type) => ("Columns", "column:" + name, type);
        (string, string, string) Idx(string name, string text) => ("Indexes", "index:" + name, text);
        (string, string, string) Pk(string name, string text) => ("Keys", "pk:" + name, text);
        (string, string, string) Fk(string name, string text) => ("Foreign keys", "fk:" + name, text);
        (string, string, string) Chk(string name, string text) => ("Check constraints", "check:" + name, text);
        (string, string, string) Def(string name, string text) => ("Defaults", "default:" + name, text);

        Table("ST_DEPT",
            Pk("PK_ST_DEPT", "PRIMARY KEY CLUSTERED (DEPT_ID)"),
            Col("DEPT_ID", "00001|int NOT NULL"),
            Col("DEPT_NAME", "00002|nvarchar(50) NOT NULL"),
            Col("IS_ACTIVE", "00003|bit NOT NULL"),
            Def("DF_ST_DEPT_ACTIVE", "DEFAULT (1) FOR [IS_ACTIVE]"));

        Table("ST_EMP",
            Pk("PK_ST_EMP", "PRIMARY KEY CLUSTERED (EMP_CODE)"),
            Col("EMP_CODE", "00001|varchar(10) NOT NULL"),
            Col("EMP_NAME", "00002|nvarchar(100) NOT NULL"),
            Col("HIRE_DATE", "00003|date NULL"),
            Col("SALARY", "00004|decimal(18,2) NULL"),
            Col("DEPT_ID", "00005|int NULL"),
            Idx("IX_ST_EMP_NAME", "NONCLUSTERED INDEX [IX_ST_EMP_NAME] ([EMP_NAME ASC])"),
            Fk("FK_ST_EMP_DEPT", "FOREIGN KEY ([DEPT_ID]) REFERENCES [dbo].[ST_DEPT] ([DEPT_ID])"));

        if (isSource)
            Table("ST_ISSUE",
                Pk("PK_ST_ISSUE", "PRIMARY KEY CLUSTERED (ISSUE_NO)"),
                Col("ISSUE_NO", "00001|int NOT NULL IDENTITY(1,1)"),
                Col("EMP_CODE", "00002|varchar(10) NOT NULL"),
                Col("ISSUE_DATE", "00003|datetime NOT NULL"),
                Col("AMOUNT", "00004|decimal(18,2) NULL"),
                Col("REMARK", "00005|nvarchar(200) NULL"),
                Col("CANCELLED", "00006|bit NOT NULL"),
                Col("VISA_NO", "00007|varchar(20) NULL"),
                Idx("IX_ST_ISSUE_EMP", "NONCLUSTERED INDEX [IX_ST_ISSUE_EMP] ([EMP_CODE ASC]) INCLUDE (ISSUE_DATE)"),
                Fk("FK_ST_ISSUE_EMP", "FOREIGN KEY ([EMP_CODE]) REFERENCES [dbo].[ST_EMP] ([EMP_CODE])"),
                Chk("CK_ST_ISSUE_AMT", "CHECK (AMOUNT >= 0)"),
                Def("DF_ST_ISSUE_CANC", "DEFAULT (0) FOR [CANCELLED]"));
        else
            Table("ST_ISSUE",
                Pk("PK_ST_ISSUE", "PRIMARY KEY CLUSTERED (ISSUE_NO)"),
                Col("ISSUE_NO", "00001|int NOT NULL IDENTITY(1,1)"),
                Col("EMP_CODE", "00002|varchar(10) NOT NULL"),
                Col("ISSUE_DATE", "00003|datetime NULL"),
                Col("AMOUNT", "00004|decimal(18,3) NULL"),
                Col("REMARK", "00005|nvarchar(200) NULL"),
                Col("CANCELLED", "00006|bit NOT NULL"),
                Col("OLD_FLAG", "00007|bit NULL"),
                Idx("IX_ST_ISSUE_EMP", "NONCLUSTERED INDEX [IX_ST_ISSUE_EMP] ([EMP_CODE ASC])"),
                Fk("FK_ST_ISSUE_EMP", "FOREIGN KEY ([EMP_CODE]) REFERENCES [dbo].[ST_EMP] ([EMP_CODE])"),
                Chk("CK_ST_ISSUE_AMT", "CHECK (AMOUNT >= -1000)"),
                Def("DF_ST_ISSUE_CANC", "DEFAULT (0) FOR [CANCELLED]"),
                Def("DF_ST_ISSUE_OLD", "DEFAULT (0) FOR [OLD_FLAG]"));

        Table("سجل_المخزون",
            Pk("PK_STOCK_LOG", "PRIMARY KEY CLUSTERED (المعرف)"),
            Col("المعرف", "00001|int NOT NULL"),
            Col("اسم_الصنف", "00002|nvarchar(100) NOT NULL"),
            Col("الكمية", "00003|int NULL"),
            Col("ملاحظات", "00004|nvarchar(200) NULL"));

        Table("ST_CHILD",
            Pk("PK_ST_CHILD", "PRIMARY KEY CLUSTERED (CHILD_ID)"),
            Col("CHILD_ID", "00001|int NOT NULL"),
            Col("PARENT_ID", "00002|int NULL"),
            Fk("FK_ST_CHILD_PARENT", "FOREIGN KEY ([PARENT_ID]) REFERENCES [dbo].[ST_PARENT] ([PARENT_ID])"));

        Table("ST_PARENT",
            Pk("PK_ST_PARENT", "PRIMARY KEY CLUSTERED (PARENT_ID)"),
            Col("PARENT_ID", "00001|int NOT NULL"),
            Col("PARENT_NAME", "00002|nvarchar(60) NULL"));

        void Code(ObjectKind kind, string schema, string name, string body)
        {
            var o = new SchemaObject { Kind = kind, Schema = schema, Name = name };
            o.SetDefinition(body, true);
            snap.Objects[o.Key] = o;
        }

        // sample objects the reader could not open, so the failed state is visible in the sample too
        void Unreadable(string name, string reason)
        {
            var o = new SchemaObject { Kind = ObjectKind.Procedure, Schema = "dbo", Name = name };
            o.Error = reason;
            snap.Objects[o.Key] = o;
        }

        Code(ObjectKind.View, "dbo", "V_ST_ISSUE", isSource
            ? "CREATE VIEW dbo.V_ST_ISSUE AS\nSELECT i.ISSUE_NO, i.EMP_CODE, e.EMP_NAME, i.ISSUE_DATE, i.AMOUNT\nFROM dbo.ST_ISSUE i\nJOIN dbo.ST_EMP e ON e.EMP_CODE = i.EMP_CODE\nWHERE i.CANCELLED = 0"
            : "CREATE VIEW dbo.V_ST_ISSUE AS\nSELECT i.ISSUE_NO, i.EMP_CODE, e.EMP_NAME, i.ISSUE_DATE, i.AMOUNT\nFROM dbo.ST_ISSUE i\nJOIN dbo.ST_EMP e ON e.EMP_CODE = i.EMP_CODE\nWHERE i.CANCELLED = 0 AND i.AMOUNT > 0");

        Code(ObjectKind.Function, "dbo", "FN_ISSUE_TOTAL",
            "CREATE FUNCTION dbo.FN_ISSUE_TOTAL (@EMP varchar(10))\nRETURNS decimal(18,2)\nAS\nBEGIN\n    RETURN (SELECT ISNULL(SUM(AMOUNT), 0) FROM dbo.ST_ISSUE WHERE EMP_CODE = @EMP AND CANCELLED = 0);\nEND");

        if (isSource)
        {
            Code(ObjectKind.Function, "dbo", "FN_EMP_TVF",
                "CREATE FUNCTION dbo.FN_EMP_TVF (@DEPT int)\nRETURNS TABLE\nAS\nRETURN (SELECT EMP_CODE, EMP_NAME FROM dbo.ST_EMP WHERE DEPT_ID = @DEPT)");
            Code(ObjectKind.Trigger, "dbo", "TR_ST_ISSUE_AUD",
                "CREATE TRIGGER dbo.TR_ST_ISSUE_AUD ON dbo.ST_ISSUE\nAFTER INSERT, UPDATE\nAS\nBEGIN\n    SET NOCOUNT ON;\n    INSERT INTO dbo.[سجل_المخزون] ([المعرف], [اسم_الصنف], [الكمية], [ملاحظات])\n    SELECT ISSUE_NO, 'ISSUE', 1, 'audit' FROM inserted;\nEND");
        }

        var sequence = new SchemaObject { Kind = ObjectKind.Sequence, Schema = "dbo", Name = "SEQ_DOC" };
        sequence.Facets["definition"] = "CREATE SEQUENCE [dbo].[SEQ_DOC] AS int START WITH " + (isSource ? "1000" : "500") + " INCREMENT BY 1 MINVALUE 1 MAXVALUE 999999 CYCLE CACHE 50";
        sequence.FacetGroups["definition"] = "Definition";
        snap.Objects[sequence.Key] = sequence;

        var synonym = new SchemaObject { Kind = ObjectKind.Synonym, Schema = "dbo", Name = "SYN_EMP" };
        synonym.Facets["definition"] = "dbo.ST_EMP";
        synonym.FacetGroups["definition"] = "Definition";
        snap.Objects[synonym.Key] = synonym;

        var permission = new SchemaObject { Kind = ObjectKind.Permission, Schema = "app_user", Name = "SELECT|[dbo].[ST_ISSUE]|app_user|" + (isSource ? "GRANT" : "DENY") };
        permission.Facets["definition"] = (isSource ? "GRANT" : "DENY") + " SELECT ON [dbo].[ST_ISSUE] TO [app_user]";
        permission.FacetGroups["definition"] = "Definition";
        snap.Objects[permission.Key] = permission;

        var issueSaveSource = "CREATE PROCEDURE dbo.SP_ISSUE_SAVE\n    @ISSUE_NO   int,\n    @EMP_CODE   varchar(10),\n    @ISSUE_DATE datetime,\n    @REMARK     nvarchar(200) = NULL\nAS\nBEGIN\n    SET NOCOUNT ON;\n    IF NOT EXISTS (SELECT 1 FROM dbo.ST_EMP WHERE EMP_CODE = @EMP_CODE)\n    BEGIN\n        RAISERROR('Employee not found', 16, 1);\n        RETURN;\n    END\n    IF EXISTS (SELECT 1 FROM dbo.ST_ISSUE\n               WHERE ISSUE_NO = @ISSUE_NO\n                 AND ISNULL(CANCELLED, 0) = 0)\n    BEGIN\n        UPDATE dbo.ST_ISSUE\n           SET EMP_CODE   = @EMP_CODE,\n               ISSUE_DATE = @ISSUE_DATE,\n               REMARK     = NULLIF(@REMARK, '')\n         WHERE ISSUE_NO   = @ISSUE_NO;\n    END\n    ELSE\n    BEGIN\n        INSERT INTO dbo.ST_ISSUE (EMP_CODE, ISSUE_DATE, REMARK)\n        VALUES (@EMP_CODE, @ISSUE_DATE, @REMARK);\n    END\n    RETURN @@ROWCOUNT;\nEND";
        var issueSaveTarget = issueSaveSource
            .Replace("               WHERE ISSUE_NO = @ISSUE_NO\n                 AND ISNULL(CANCELLED, 0) = 0)", "               WHERE ISSUE_NO = @ISSUE_NO)")
            .Replace("REMARK     = NULLIF(@REMARK, '')", "REMARK     = @REMARK");

        Code(ObjectKind.Procedure, "dbo", "SP_ISSUE_SAVE", isSource ? issueSaveSource : issueSaveTarget);
        Code(ObjectKind.Procedure, "dbo", "SP_CASE_LITERAL",
            "CREATE PROCEDURE dbo.SP_CASE_LITERAL\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT CASE WHEN 1 = 1 THEN '" + (isSource ? "Active" : "active") + "' ELSE 'Inactive' END AS STATE;\nEND");
        Code(ObjectKind.Procedure, "dbo", "SP_WS_ONLY", isSource
            ? "CREATE PROCEDURE dbo.SP_WS_ONLY\n    @ID int\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT  EMP_CODE,\n            EMP_NAME\n    FROM    dbo.ST_EMP\n    WHERE   EMP_CODE <> ''\n      AND   @ID > 0;\nEND"
            : "CREATE PROCEDURE dbo.SP_WS_ONLY\n    @ID int\nAS\nBEGIN\n  SET NOCOUNT ON;\n  SELECT EMP_CODE, EMP_NAME\n  FROM dbo.ST_EMP\n  WHERE EMP_CODE <> '' AND @ID > 0;\nEND");
        Unreadable("INFORMATION_MESSAGE",
            "The module 'INFORMATION_MESSAGE' is encrypted. The definition of an encrypted module cannot be read " +
            "without the certificate it was encrypted with, so this object is compared as unreadable rather than as " +
            "a difference, and no statement is generated for it.");
        Unreadable("ST_SAMY",
            "VIEW DEFINITION permission was denied on the object 'ST_SAMY', database '" + database + "'.");
        Code(ObjectKind.Procedure, "dbo", "SP_BIG", "CREATE PROCEDURE dbo.SP_BIG\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT COUNT(*) AS CNT FROM dbo.[سجل_المخزون];\nEND");
        Code(ObjectKind.Procedure, "dbo", "إجراء_عربي", isSource
            ? "CREATE PROCEDURE [dbo].[إجراء_عربي]\n    @عدد int = 1\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT TOP (@عدد) [المعرف], [اسم_الصنف] FROM dbo.[سجل_المخزون];\nEND"
            : "CREATE PROCEDURE [dbo].[إجراء_عربي]\n    @عدد int = 1\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT TOP (@عدد) [المعرف] FROM dbo.[سجل_المخزون];\nEND");

        if (isSource) Code(ObjectKind.Procedure, "dbo", "SP_ONLY_SOURCE", "CREATE PROCEDURE dbo.SP_ONLY_SOURCE\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT COUNT(*) AS CNT FROM dbo.ST_ISSUE;\nEND");
        else Code(ObjectKind.Procedure, "dbo", "SP_ONLY_TARGET", "CREATE PROCEDURE dbo.SP_ONLY_TARGET\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT COUNT(*) AS CNT FROM dbo.ST_EMP;\nEND");

        for (int i = 1; i <= 600; i++)
        {
            var name = "SP_GEN_" + i.ToString("D4");
            Code(ObjectKind.Procedure, "dbo", name,
                "CREATE PROCEDURE [dbo].[" + name + "]\n    @ID int,\n    @AMOUNT decimal(18,2) = 0\nAS\nBEGIN\n    SET NOCOUNT ON;\n    IF @ID IS NULL RETURN;\n    SELECT TOP (10) e.EMP_CODE, e.EMP_NAME, ISNULL(SUM(i.AMOUNT), 0) AS TOTAL\n    FROM dbo.ST_EMP e\n    LEFT JOIN dbo.ST_ISSUE i ON i.EMP_CODE = e.EMP_CODE\n    WHERE e.EMP_CODE <> '' AND i.ISSUE_NO > @ID\n    GROUP BY e.EMP_CODE, e.EMP_NAME\n    ORDER BY e.EMP_CODE;\n    UPDATE dbo.ST_ISSUE SET AMOUNT = @AMOUNT WHERE ISSUE_NO = @ID;\nEND");
        }

        if (isSource)
        {
            var onlyTable = new SchemaObject { Kind = ObjectKind.Table, Schema = "dbo", Name = "ST_NEWTBL" };
            onlyTable.Facets["column:NEW_ID"] = "00001|int NOT NULL"; onlyTable.FacetGroups["column:NEW_ID"] = "Columns";
            onlyTable.Facets["column:ISSUE_NO"] = "00002|int NULL"; onlyTable.FacetGroups["column:ISSUE_NO"] = "Columns";
            onlyTable.Facets["pk:PK_ST_NEWTBL"] = "PRIMARY KEY CLUSTERED (NEW_ID)"; onlyTable.FacetGroups["pk:PK_ST_NEWTBL"] = "Keys";
            onlyTable.Facets["fk:FK_ST_NEWTBL_ISSUE"] = "FOREIGN KEY ([ISSUE_NO]) REFERENCES [dbo].[ST_ISSUE] ([ISSUE_NO])"; onlyTable.FacetGroups["fk:FK_ST_NEWTBL_ISSUE"] = "Foreign keys";
            snap.Objects[onlyTable.Key] = onlyTable;
        }
        else
        {
            Code(ObjectKind.View, "hr", "V_EMP_LIST",
                "CREATE VIEW hr.V_EMP_LIST AS\nSELECT e.EMP_CODE, e.EMP_NAME, d.DEPT_NAME\nFROM dbo.ST_EMP e\nLEFT JOIN dbo.ST_DEPT d ON d.DEPT_ID = e.DEPT_ID");
        }

        snap.Stats.ObjectsRead = snap.Objects.Count;
        snap.Stats.CountPhaseMs = 180;
        snap.Stats.ReadPhaseMs = 4200;
        snap.Stats.Batches = 7;
        snap.Stats.Bytes = snap.Objects.Values.Sum(o => o.Definition?.Length ?? 0);
        // bulk objects, the same on both sides so they land in the hidden identical set, with a few
        // differing so the changed counts stay realistic
        foreach (var (kind, count) in Bulk)
        {
            for (var i = 1; i <= count; i++)
            {
                var name = "BULK_" + kind.ToString().ToUpperInvariant() + "_" + i.ToString("0000");
                var o = new SchemaObject { Kind = kind, Schema = "dbo", Name = name };
                var changed = isSource && i % 500 == 0;
                switch (kind)
                {
                    case ObjectKind.Table:
                        o.Facets["column:ID"] = "00001|int NOT NULL";
                        o.FacetGroups["column:ID"] = "Columns";
                        o.Facets["column:NAME"] = changed ? "00002|nvarchar(120) NULL" : "00002|nvarchar(80) NULL";
                        o.FacetGroups["column:NAME"] = "Columns";
                        o.Facets["pk:PK_" + name] = "PRIMARY KEY CLUSTERED (ID)";
                        o.FacetGroups["pk:PK_" + name] = "Keys";
                        break;
                    case ObjectKind.Procedure:
                        o.SetDefinition(changed
                            ? $"CREATE PROCEDURE [dbo].[{name}] @ID int AS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT [ID], [NAME] FROM [dbo].[BULK_TABLE_0001] WHERE [ID] = @ID;\nEND"
                            : $"CREATE PROCEDURE [dbo].[{name}] @ID int AS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT [ID] FROM [dbo].[BULK_TABLE_0001] WHERE [ID] = @ID;\nEND", true);
                        break;
                    case ObjectKind.View:
                        o.SetDefinition($"CREATE VIEW [dbo].[{name}] AS\nSELECT [ID], [NAME] FROM [dbo].[BULK_TABLE_0001]{(changed ? " WHERE [ID] > 0" : "")}", true);
                        break;
                    case ObjectKind.Function:
                        o.SetDefinition($"CREATE FUNCTION [dbo].[{name}] (@ID int)\nRETURNS int\nAS\nBEGIN\n    RETURN @ID{(changed ? " + 1" : "")};\nEND", true);
                        break;
                    case ObjectKind.Trigger:
                        o.SetDefinition($"CREATE TRIGGER [dbo].[{name}] ON [dbo].[BULK_TABLE_0001]\nAFTER INSERT\nAS\nBEGIN\n    SET NOCOUNT ON;{(changed ? "\n    PRINT 'x';" : "")}\nEND", true);
                        break;
                }
                snap.Objects[o.Key] = o;
            }
        }
        return snap;
    }
}
