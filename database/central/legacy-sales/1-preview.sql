-- معاينة ترحيل مبيعات النظام القديم (قراءة فقط). يُشغَّل على XtraPOS_Central بدخول يقرأ Shop1 و Shop2 و swstore.
-- لكل قاعدة: الفواتير والأسطر والمرتجعات وأول/آخر تاريخ والمجاميع، ونسب مطابقة الأصناف والزبائن والموظفين، ونطاقات الدفعات.
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SET NOCOUNT ON;

-- ===== Shop1
WITH l AS (SELECT ISNULL(s.OrderID, -s.SalesSerial) AS OrderKey, s.Quantity, s.SalesDate, s.Price, s.Cost, s.Earn,
                  CASE WHEN o.OrderID IS NULL THEN 1 ELSE 0 END AS NoHeader
           FROM Shop1.dbo.Sales AS s LEFT JOIN Shop1.dbo.Orders AS o ON o.OrderID = s.OrderID)
SELECT N'Shop1' AS SourceDb, COUNT(DISTINCT OrderKey) AS Invoices, COUNT(*) AS Lines,
       SUM(CASE WHEN Quantity < 0 THEN 1 ELSE 0 END) AS ReturnLines,
       MIN(CAST(SalesDate AS date)) AS FirstDate, MAX(CAST(SalesDate AS date)) AS LastDate,
       SUM(CASE WHEN SalesDate IS NULL THEN 1 ELSE 0 END) AS LinesNoDate,
       SUM(Price) AS SalesTotal, SUM(Cost) AS CostTotal, SUM(Earn) AS ProfitTotal,
       SUM(NoHeader) AS LinesWithoutHeader
FROM l;
SELECT N'Shop1' AS SourceDb, COUNT(*) AS HeadersWithoutLinesSkipped, SUM(CASE WHEN ISNULL(o.OrderTotal, 0) = 0 THEN 1 ELSE 0 END) AS OfThemZeroTotal
FROM Shop1.dbo.Orders AS o WHERE NOT EXISTS (SELECT 1 FROM Shop1.dbo.Sales AS s WHERE s.OrderID = o.OrderID);
WITH i AS (SELECT ItemNumber COLLATE DATABASE_DEFAULT AS ItemNumber, COUNT(*) AS n FROM Shop1.dbo.Sales GROUP BY ItemNumber COLLATE DATABASE_DEFAULT),
m AS (SELECT i.n, CASE WHEN x.ItemID IS NULL THEN 0 ELSE 1 END AS hit FROM i LEFT JOIN dbo.Items AS x ON x.ItemNumber = i.ItemNumber)
SELECT N'Shop1' AS SourceDb, COUNT(*) AS DistinctItems, SUM(hit) AS ItemsFound, SUM(n * hit) AS LinesWithItem, SUM(n) AS Lines FROM m;
WITH o AS (SELECT ISNULL(OrderID, -SalesSerial) AS OrderKey, MIN(LTRIM(RTRIM(CustomerPhoneNumber)) COLLATE DATABASE_DEFAULT) AS Phone,
                  MIN(LTRIM(RTRIM(IDNumber)) COLLATE DATABASE_DEFAULT) AS Emp
           FROM Shop1.dbo.Sales GROUP BY ISNULL(OrderID, -SalesSerial)),
m AS (SELECT CASE WHEN LEN(o.Phone) >= 4 AND o.Phone <> N'10101010' THEN 1 ELSE 0 END AS named,
             CASE WHEN c.CustomerID IS NOT NULL THEN 1 ELSE 0 END AS cust,
             CASE WHEN u.UserID IS NOT NULL THEN 1 ELSE 0 END AS usr
      FROM o
      OUTER APPLY (SELECT TOP (1) c.CustomerID FROM dbo.Customers AS c WHERE c.CustomerNumber = o.Phone AND LEN(o.Phone) >= 4 AND o.Phone <> N'10101010') AS c
      OUTER APPLY (SELECT TOP (1) u.UserID FROM dbo.Users AS u WHERE u.EmployeeNumber = o.Emp) AS u)
SELECT N'Shop1' AS SourceDb, COUNT(*) AS Invoices, SUM(named) AS InvoicesWithCustomerPhone, SUM(cust) AS InvoicesCustomerFound, SUM(usr) AS InvoicesCashierFound FROM m;
WITH k AS (SELECT ISNULL(OrderID, -SalesSerial) AS OrderKey, COUNT(*) AS n FROM Shop1.dbo.Sales GROUP BY ISNULL(OrderID, -SalesSerial)),
t AS (SELECT OrderKey, n, SUM(n) OVER (ORDER BY OrderKey ROWS UNBOUNDED PRECEDING) / 80000 AS b FROM k)
SELECT N'Shop1' AS SourceDb, b AS Batch, MIN(OrderKey) AS FromOrder, MAX(OrderKey) AS ToOrder, COUNT(*) AS Invoices, SUM(n) AS Lines FROM t GROUP BY b ORDER BY b;

-- ===== Shop2
WITH l AS (SELECT ISNULL(s.OrderID, -s.SalesSerial) AS OrderKey, s.Quantity, s.SalesDate, s.Price, s.Cost, s.Earn,
                  CASE WHEN o.OrderID IS NULL THEN 1 ELSE 0 END AS NoHeader
           FROM Shop2.dbo.Sales AS s LEFT JOIN Shop2.dbo.Orders AS o ON o.OrderID = s.OrderID)
SELECT N'Shop2' AS SourceDb, COUNT(DISTINCT OrderKey) AS Invoices, COUNT(*) AS Lines,
       SUM(CASE WHEN Quantity < 0 THEN 1 ELSE 0 END) AS ReturnLines,
       MIN(CAST(SalesDate AS date)) AS FirstDate, MAX(CAST(SalesDate AS date)) AS LastDate,
       SUM(CASE WHEN SalesDate IS NULL THEN 1 ELSE 0 END) AS LinesNoDate,
       SUM(Price) AS SalesTotal, SUM(Cost) AS CostTotal, SUM(Earn) AS ProfitTotal,
       SUM(NoHeader) AS LinesWithoutHeader
FROM l;
SELECT N'Shop2' AS SourceDb, COUNT(*) AS HeadersWithoutLinesSkipped, SUM(CASE WHEN ISNULL(o.OrderTotal, 0) = 0 THEN 1 ELSE 0 END) AS OfThemZeroTotal
FROM Shop2.dbo.Orders AS o WHERE NOT EXISTS (SELECT 1 FROM Shop2.dbo.Sales AS s WHERE s.OrderID = o.OrderID);
WITH i AS (SELECT ItemNumber COLLATE DATABASE_DEFAULT AS ItemNumber, COUNT(*) AS n FROM Shop2.dbo.Sales GROUP BY ItemNumber COLLATE DATABASE_DEFAULT),
m AS (SELECT i.n, CASE WHEN x.ItemID IS NULL THEN 0 ELSE 1 END AS hit FROM i LEFT JOIN dbo.Items AS x ON x.ItemNumber = i.ItemNumber)
SELECT N'Shop2' AS SourceDb, COUNT(*) AS DistinctItems, SUM(hit) AS ItemsFound, SUM(n * hit) AS LinesWithItem, SUM(n) AS Lines FROM m;
WITH o AS (SELECT ISNULL(OrderID, -SalesSerial) AS OrderKey, MIN(LTRIM(RTRIM(CustomerPhoneNumber)) COLLATE DATABASE_DEFAULT) AS Phone,
                  MIN(LTRIM(RTRIM(IDNumber)) COLLATE DATABASE_DEFAULT) AS Emp
           FROM Shop2.dbo.Sales GROUP BY ISNULL(OrderID, -SalesSerial)),
m AS (SELECT CASE WHEN LEN(o.Phone) >= 4 AND o.Phone <> N'10101010' THEN 1 ELSE 0 END AS named,
             CASE WHEN c.CustomerID IS NOT NULL THEN 1 ELSE 0 END AS cust,
             CASE WHEN u.UserID IS NOT NULL THEN 1 ELSE 0 END AS usr
      FROM o
      OUTER APPLY (SELECT TOP (1) c.CustomerID FROM dbo.Customers AS c WHERE c.CustomerNumber = o.Phone AND LEN(o.Phone) >= 4 AND o.Phone <> N'10101010') AS c
      OUTER APPLY (SELECT TOP (1) u.UserID FROM dbo.Users AS u WHERE u.EmployeeNumber = o.Emp) AS u)
SELECT N'Shop2' AS SourceDb, COUNT(*) AS Invoices, SUM(named) AS InvoicesWithCustomerPhone, SUM(cust) AS InvoicesCustomerFound, SUM(usr) AS InvoicesCashierFound FROM m;
WITH k AS (SELECT ISNULL(OrderID, -SalesSerial) AS OrderKey, COUNT(*) AS n FROM Shop2.dbo.Sales GROUP BY ISNULL(OrderID, -SalesSerial)),
t AS (SELECT OrderKey, n, SUM(n) OVER (ORDER BY OrderKey ROWS UNBOUNDED PRECEDING) / 80000 AS b FROM k)
SELECT N'Shop2' AS SourceDb, b AS Batch, MIN(OrderKey) AS FromOrder, MAX(OrderKey) AS ToOrder, COUNT(*) AS Invoices, SUM(n) AS Lines FROM t GROUP BY b ORDER BY b;

-- ===== swstore
WITH l AS (SELECT ISNULL(s.OrderID, -s.SalesSerial) AS OrderKey, s.Quantity, s.SalesDate, s.Price, s.Cost, s.Earn,
                  CASE WHEN o.OrderID IS NULL THEN 1 ELSE 0 END AS NoHeader
           FROM swstore.dbo.Sales AS s LEFT JOIN swstore.dbo.Orders AS o ON o.OrderID = s.OrderID)
SELECT N'swstore' AS SourceDb, COUNT(DISTINCT OrderKey) AS Invoices, COUNT(*) AS Lines,
       SUM(CASE WHEN Quantity < 0 THEN 1 ELSE 0 END) AS ReturnLines,
       MIN(CAST(SalesDate AS date)) AS FirstDate, MAX(CAST(SalesDate AS date)) AS LastDate,
       SUM(CASE WHEN SalesDate IS NULL THEN 1 ELSE 0 END) AS LinesNoDate,
       SUM(Price) AS SalesTotal, SUM(Cost) AS CostTotal, SUM(Earn) AS ProfitTotal,
       SUM(NoHeader) AS LinesWithoutHeader
FROM l;
SELECT N'swstore' AS SourceDb, COUNT(*) AS HeadersWithoutLinesSkipped, SUM(CASE WHEN ISNULL(o.OrderTotal, 0) = 0 THEN 1 ELSE 0 END) AS OfThemZeroTotal
FROM swstore.dbo.Orders AS o WHERE NOT EXISTS (SELECT 1 FROM swstore.dbo.Sales AS s WHERE s.OrderID = o.OrderID);
WITH i AS (SELECT ItemNumber COLLATE DATABASE_DEFAULT AS ItemNumber, COUNT(*) AS n FROM swstore.dbo.Sales GROUP BY ItemNumber COLLATE DATABASE_DEFAULT),
m AS (SELECT i.n, CASE WHEN x.ItemID IS NULL THEN 0 ELSE 1 END AS hit FROM i LEFT JOIN dbo.Items AS x ON x.ItemNumber = i.ItemNumber)
SELECT N'swstore' AS SourceDb, COUNT(*) AS DistinctItems, SUM(hit) AS ItemsFound, SUM(n * hit) AS LinesWithItem, SUM(n) AS Lines FROM m;
WITH o AS (SELECT ISNULL(OrderID, -SalesSerial) AS OrderKey, MIN(LTRIM(RTRIM(CustomerPhoneNumber)) COLLATE DATABASE_DEFAULT) AS Phone,
                  MIN(LTRIM(RTRIM(IDNumber)) COLLATE DATABASE_DEFAULT) AS Emp
           FROM swstore.dbo.Sales GROUP BY ISNULL(OrderID, -SalesSerial)),
m AS (SELECT CASE WHEN LEN(o.Phone) >= 4 AND o.Phone <> N'10101010' THEN 1 ELSE 0 END AS named,
             CASE WHEN c.CustomerID IS NOT NULL THEN 1 ELSE 0 END AS cust,
             CASE WHEN u.UserID IS NOT NULL THEN 1 ELSE 0 END AS usr
      FROM o
      OUTER APPLY (SELECT TOP (1) c.CustomerID FROM dbo.Customers AS c WHERE c.CustomerNumber = o.Phone AND LEN(o.Phone) >= 4 AND o.Phone <> N'10101010') AS c
      OUTER APPLY (SELECT TOP (1) u.UserID FROM dbo.Users AS u WHERE u.EmployeeNumber = o.Emp) AS u)
SELECT N'swstore' AS SourceDb, COUNT(*) AS Invoices, SUM(named) AS InvoicesWithCustomerPhone, SUM(cust) AS InvoicesCustomerFound, SUM(usr) AS InvoicesCashierFound FROM m;
WITH k AS (SELECT ISNULL(OrderID, -SalesSerial) AS OrderKey, COUNT(*) AS n FROM swstore.dbo.Sales GROUP BY ISNULL(OrderID, -SalesSerial)),
t AS (SELECT OrderKey, n, SUM(n) OVER (ORDER BY OrderKey ROWS UNBOUNDED PRECEDING) / 80000 AS b FROM k)
SELECT N'swstore' AS SourceDb, b AS Batch, MIN(OrderKey) AS FromOrder, MAX(OrderKey) AS ToOrder, COUNT(*) AS Invoices, SUM(n) AS Lines FROM t GROUP BY b ORDER BY b;

SELECT N'central' AS k, name, size / 128 AS SizeMB, type_desc FROM sys.database_files;
