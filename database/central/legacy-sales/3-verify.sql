-- تحقق بعد الترحيل (قراءة فقط): الأرشيف مقابل القواعد القديمة لكل قاعدة. يجب أن تتساوى الأعداد والمجاميع.
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SET NOCOUNT ON;
WITH src AS (
    SELECT N'Shop1' AS SourceDb, COUNT(*) AS Lines, SUM(Price) AS Total, SUM(Earn) AS Profit FROM Shop1.dbo.Sales
    UNION ALL SELECT N'Shop2', COUNT(*), SUM(Price), SUM(Earn) FROM Shop2.dbo.Sales
    UNION ALL SELECT N'swstore', COUNT(*), SUM(Price), SUM(Earn) FROM swstore.dbo.Sales),
arc AS (
    SELECT SourceDb, COUNT(*) AS Lines, SUM(LineTotal) AS Total, SUM(LineProfit) AS Profit
    FROM dbo.LegacySalesLines GROUP BY SourceDb)
SELECT src.SourceDb, src.Lines AS SourceLines, arc.Lines AS ArchiveLines, src.Total AS SourceTotal, arc.Total AS ArchiveTotal,
       src.Profit AS SourceProfit, arc.Profit AS ArchiveProfit,
       CASE WHEN src.Lines = arc.Lines AND src.Total = arc.Total THEN N'OK' ELSE N'DIFF' END AS Result
FROM src LEFT JOIN arc ON arc.SourceDb = src.SourceDb COLLATE DATABASE_DEFAULT;
SELECT SourceDb, COUNT(*) AS Invoices, SUM(LineCount) AS Lines, SUM(ReturnLineCount) AS ReturnLines,
       MIN(SaleDate) AS FirstDate, MAX(SaleDate) AS LastDate,
       SUM(CASE WHEN CustomerID IS NOT NULL THEN 1 ELSE 0 END) AS WithCustomer,
       SUM(CASE WHEN CashierUserID IS NOT NULL THEN 1 ELSE 0 END) AS WithCashier
FROM dbo.LegacySalesInvoices GROUP BY SourceDb;
SELECT name, size / 128 AS SizeMB, type_desc FROM sys.database_files;
