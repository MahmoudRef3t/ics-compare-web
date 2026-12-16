-- Generates the bulk of the procedures so batching and counters are genuinely exercised.
SET NOCOUNT ON;
DECLARE @i int = 1;
DECLARE @sql nvarchar(max);
WHILE @i <= 600
BEGIN
    SET @sql = N'
CREATE PROCEDURE [dbo].[SP_GEN_' + RIGHT('0000' + CAST(@i AS varchar(4)), 4) + N']
    @ID int,
    @AMOUNT decimal(18,2) = 0
AS
BEGIN
    SET NOCOUNT ON;
    IF @ID IS NULL RETURN;
    SELECT TOP (10) e.EMP_CODE, e.EMP_NAME, ISNULL(SUM(i.AMOUNT), 0) AS TOTAL
    FROM dbo.ST_EMP e
    LEFT JOIN dbo.ST_ISSUE i ON i.EMP_CODE = e.EMP_CODE
    WHERE e.EMP_CODE <> '''' AND i.ISSUE_NO > @ID
    GROUP BY e.EMP_CODE, e.EMP_NAME
    ORDER BY e.EMP_CODE;
    UPDATE dbo.ST_ISSUE SET AMOUNT = @AMOUNT WHERE ISSUE_NO = @ID;
END';
    EXEC sp_executesql @sql;
    SET @i += 1;
END
GO
