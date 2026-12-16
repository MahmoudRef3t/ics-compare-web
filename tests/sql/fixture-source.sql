-- Source fixture. Realistic shape, including the cases that break comparers.
SET NOCOUNT ON;
GO
CREATE SCHEMA hr;
GO
CREATE TABLE dbo.ST_DEPT (
    DEPT_ID   int          NOT NULL CONSTRAINT PK_ST_DEPT PRIMARY KEY,
    DEPT_NAME nvarchar(50) NOT NULL,
    IS_ACTIVE bit          NOT NULL CONSTRAINT DF_ST_DEPT_ACTIVE DEFAULT (1)
);
GO
CREATE TABLE dbo.ST_EMP (
    EMP_CODE  varchar(10)   NOT NULL CONSTRAINT PK_ST_EMP PRIMARY KEY,
    EMP_NAME  nvarchar(100) NOT NULL,
    HIRE_DATE date          NULL,
    SALARY    decimal(18,2) NULL,
    DEPT_ID   int           NULL,
    CONSTRAINT FK_ST_EMP_DEPT FOREIGN KEY (DEPT_ID) REFERENCES dbo.ST_DEPT (DEPT_ID)
);
GO
CREATE INDEX IX_ST_EMP_NAME ON dbo.ST_EMP (EMP_NAME);
GO
-- A table referenced by a foreign key that is added later, so the generator has to order creates.
CREATE TABLE dbo.ST_CHILD (
    CHILD_ID int NOT NULL CONSTRAINT PK_ST_CHILD PRIMARY KEY,
    PARENT_ID int NULL
);
GO
CREATE TABLE dbo.ST_PARENT (
    PARENT_ID int NOT NULL CONSTRAINT PK_ST_PARENT PRIMARY KEY,
    PARENT_NAME nvarchar(60) NULL
);
GO
ALTER TABLE dbo.ST_CHILD ADD CONSTRAINT FK_ST_CHILD_PARENT FOREIGN KEY (PARENT_ID) REFERENCES dbo.ST_PARENT (PARENT_ID);
GO
CREATE TABLE dbo.ST_ISSUE (
    ISSUE_NO   int           NOT NULL IDENTITY(1,1) CONSTRAINT PK_ST_ISSUE PRIMARY KEY,
    EMP_CODE   varchar(10)   NOT NULL,
    ISSUE_DATE datetime      NOT NULL,
    AMOUNT     decimal(18,2) NULL,
    REMARK     nvarchar(200) NULL,
    CANCELLED  bit           NOT NULL CONSTRAINT DF_ST_ISSUE_CANC DEFAULT (0),
    VISA_NO    varchar(20)   NULL,
    CONSTRAINT FK_ST_ISSUE_EMP FOREIGN KEY (EMP_CODE) REFERENCES dbo.ST_EMP (EMP_CODE),
    CONSTRAINT CK_ST_ISSUE_AMT CHECK (AMOUNT >= 0)
);
GO
CREATE INDEX IX_ST_ISSUE_EMP ON dbo.ST_ISSUE (EMP_CODE) INCLUDE (ISSUE_DATE);
GO
CREATE TABLE dbo.[سجل_المخزون] (
    [المعرف]     int            NOT NULL CONSTRAINT PK_STOCK_LOG PRIMARY KEY,
    [اسم_الصنف]  nvarchar(100)  NOT NULL,
    [الكمية]     int            NULL,
    [ملاحظات]    nvarchar(200)  NULL
);
GO
CREATE TABLE dbo.ST_NEWTBL (
    NEW_ID int NOT NULL CONSTRAINT PK_ST_NEWTBL PRIMARY KEY,
    ISSUE_NO int NULL
);
GO
ALTER TABLE dbo.ST_NEWTBL ADD CONSTRAINT FK_ST_NEWTBL_ISSUE FOREIGN KEY (ISSUE_NO) REFERENCES dbo.ST_ISSUE (ISSUE_NO);
GO
CREATE VIEW dbo.V_ST_ISSUE AS
SELECT i.ISSUE_NO, i.EMP_CODE, e.EMP_NAME, i.ISSUE_DATE, i.AMOUNT
FROM dbo.ST_ISSUE i
JOIN dbo.ST_EMP e ON e.EMP_CODE = i.EMP_CODE
WHERE i.CANCELLED = 0;
GO
CREATE VIEW hr.V_EMP_LIST AS
SELECT e.EMP_CODE, e.EMP_NAME, d.DEPT_NAME
FROM dbo.ST_EMP e
LEFT JOIN dbo.ST_DEPT d ON d.DEPT_ID = e.DEPT_ID;
GO
CREATE FUNCTION dbo.FN_ISSUE_TOTAL (@EMP varchar(10))
RETURNS decimal(18,2)
AS
BEGIN
    RETURN (SELECT ISNULL(SUM(AMOUNT), 0) FROM dbo.ST_ISSUE WHERE EMP_CODE = @EMP AND CANCELLED = 0);
END
GO
CREATE FUNCTION dbo.FN_EMP_TVF (@DEPT int)
RETURNS TABLE
AS
RETURN (SELECT EMP_CODE, EMP_NAME FROM dbo.ST_EMP WHERE DEPT_ID = @DEPT);
GO
CREATE TRIGGER dbo.TR_ST_ISSUE_AUD ON dbo.ST_ISSUE
AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.[سجل_المخزون] ([المعرف], [اسم_الصنف], [الكمية], [ملاحظات])
    SELECT ISSUE_NO, 'ISSUE', 1, 'audit' FROM inserted;
END
GO
CREATE SEQUENCE dbo.SEQ_DOC AS int START WITH 1000 INCREMENT BY 1 MINVALUE 1 MAXVALUE 999999 CYCLE CACHE 50;
GO
CREATE SYNONYM dbo.SYN_EMP FOR dbo.ST_EMP;
GO
CREATE USER app_user WITHOUT LOGIN;
GO
GRANT SELECT ON dbo.ST_ISSUE TO app_user;
GO
-- procedures -------------------------------------------------------------------------------
CREATE PROCEDURE dbo.SP_ISSUE_SAVE
    @ISSUE_NO   int,
    @EMP_CODE   varchar(10),
    @ISSUE_DATE datetime,
    @REMARK     nvarchar(200) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_EMP WHERE EMP_CODE = @EMP_CODE)
    BEGIN
        RAISERROR('Employee not found', 16, 1);
        RETURN;
    END
    IF EXISTS (SELECT 1 FROM dbo.ST_ISSUE
               WHERE ISSUE_NO = @ISSUE_NO
                 AND ISNULL(CANCELLED, 0) = 0)
    BEGIN
        UPDATE dbo.ST_ISSUE
           SET EMP_CODE   = @EMP_CODE,
               ISSUE_DATE = @ISSUE_DATE,
               REMARK     = NULLIF(@REMARK, '')
         WHERE ISSUE_NO   = @ISSUE_NO;
    END
    ELSE
    BEGIN
        INSERT INTO dbo.ST_ISSUE (EMP_CODE, ISSUE_DATE, REMARK)
        VALUES (@EMP_CODE, @ISSUE_DATE, @REMARK);
    END
    RETURN @@ROWCOUNT;
END
GO
GO
-- differs from the target only in whitespace: must be reported as the same object
GO
CREATE PROCEDURE dbo.SP_WS_ONLY
    @ID int
AS
BEGIN
    SET NOCOUNT ON;
    SELECT  EMP_CODE,
            EMP_NAME
    FROM    dbo.ST_EMP
    WHERE   EMP_CODE <> ''
      AND   @ID > 0;
END
GO
GO
-- differs from the target only inside a string literal: must be reported as different
GO
CREATE PROCEDURE dbo.SP_CASE_LITERAL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN 1 = 1 THEN 'Active' ELSE 'Inactive' END AS STATE;
END
GO
CREATE PROCEDURE dbo.SP_ONLY_SOURCE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) AS CNT FROM dbo.ST_ISSUE;
END
GO
CREATE PROCEDURE [dbo].[إجراء_عربي]
    @عدد int = 1
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@عدد) [المعرف], [اسم_الصنف] FROM dbo.[سجل_المخزون];
END
GO
CREATE PROCEDURE dbo.SP_BIG
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @i int = 1;
    WHILE @i <= 40
    BEGIN
        INSERT INTO dbo.[سجل_المخزون] ([المعرف], [اسم_الصنف], [الكمية], [ملاحظات])
        VALUES (@i, 'BULK', @i * 2, 'generated line');
        SET @i += 1;
    END
    SELECT COUNT(*) AS CNT FROM dbo.[سجل_المخزون];
END
GO

-- fixture: a column the script has to add before the procedure that reads it
IF OBJECT_ID('dbo.ST_FIX_COL','U') IS NULL
    CREATE TABLE dbo.ST_FIX_COL (A int NOT NULL, OK_NO int NULL);
GO
IF OBJECT_ID('dbo.SP_FIX_READS_OK','P') IS NULL
    EXEC('CREATE PROCEDURE dbo.SP_FIX_READS_OK AS SELECT 1');
GO
ALTER PROCEDURE dbo.SP_FIX_READS_OK AS
BEGIN
    SET NOCOUNT ON;
    SELECT A, OK_NO FROM dbo.ST_FIX_COL;
END
GO
-- fixture: a DEFAULT constraint whose name and value differ on the target
IF OBJECT_ID('dbo.ST_FIX_DEF','U') IS NULL
    CREATE TABLE dbo.ST_FIX_DEF (ID int NOT NULL, FLAG bit NOT NULL CONSTRAINT DF_FIX_NEW DEFAULT ((0)));
GO
-- fixture: a block comment with a GO line inside it, and a line comment
IF OBJECT_ID('dbo.SP_FIX_COMMENTS','P') IS NULL
    EXEC('CREATE PROCEDURE dbo.SP_FIX_COMMENTS AS SELECT 1');
GO
ALTER PROCEDURE dbo.SP_FIX_COMMENTS AS
/*
GO
   this GO is inside a comment: it is not a batch separator
*/
BEGIN
    SET NOCOUNT ON;
    -- a line comment that also mentions GO
    SELECT 1 AS N;
END
GO
