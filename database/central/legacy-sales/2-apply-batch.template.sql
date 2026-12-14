-- ترحيل مبيعات النظام القديم إلى أرشيف المركز: دفعة واحدة من قاعدة {DB} (أرقام الطلبات @From..@To).
-- يُشغَّل على XtraPOS_Central بدخول يقرأ {DB} على نفس الخادم (نافذة READ WRITE)، كل ملف في معاملة واحدة.
-- يكتب في dbo.LegacySalesInvoices و dbo.LegacySalesLines فقط: لا مخزون ولا كميات ولا سرعات ولا dbo.Sales.
-- آمن للتكرار: الفاتورة مفتاحها (SourceDb, LegacyOrderID) والسطر (SourceDb, LegacySalesSerial).
-- يُولَّد من هذا القالب بـ make-batches.py (يستبدل {DB} و {BRANCH} و {FROM} و {TO}).
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @Source nvarchar(20) = N'{DB}';
DECLARE @Branch uniqueidentifier = '{BRANCH}';
DECLARE @From int = {FROM};
DECLARE @To int = {TO};
DECLARE @Business uniqueidentifier = (SELECT BusinessID FROM dbo.Branches WHERE BranchID = @Branch);
IF @Business IS NULL THROW 50001, N'Branch not found in XtraPOS_Central', 1;
IF OBJECT_ID(N'dbo.LegacySalesInvoices', N'U') IS NULL THROW 50002, N'Run migration 065_CentralLegacySalesArchive first', 1;

DROP TABLE IF EXISTS #ls_cust;
DROP TABLE IF EXISTS #ls_user;
DROP TABLE IF EXISTS #ls_line;
DROP TABLE IF EXISTS #ls_ord;

-- زبون حسب الهاتف: رقم الزبون (الهاتف الموحّد) أولاً ثم الهاتف الموحّد.
CREATE TABLE #ls_cust (Phone nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, CustomerID uniqueidentifier NOT NULL);
INSERT INTO #ls_cust (Phone, CustomerID)
SELECT c.CustomerNumber, MIN(CAST(c.CustomerID AS nvarchar(36)))
FROM dbo.Customers AS c WHERE c.BusinessID = @Business AND c.CustomerNumber IS NOT NULL AND LEN(c.CustomerNumber) >= 4
GROUP BY c.CustomerNumber;
INSERT INTO #ls_cust (Phone, CustomerID)
SELECT c.NormalizedPhone, MIN(CAST(c.CustomerID AS nvarchar(36)))
FROM dbo.Customers AS c
WHERE c.BusinessID = @Business AND c.NormalizedPhone IS NOT NULL AND LEN(c.NormalizedPhone) >= 4
  AND NOT EXISTS (SELECT 1 FROM #ls_cust AS x WHERE x.Phone = c.NormalizedPhone)
GROUP BY c.NormalizedPhone;

CREATE TABLE #ls_user (EmployeeNumber nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, UserID uniqueidentifier NOT NULL);
INSERT INTO #ls_user (EmployeeNumber, UserID)
SELECT u.EmployeeNumber, MIN(CAST(u.UserID AS nvarchar(36))) FROM dbo.Users AS u WHERE u.EmployeeNumber IS NOT NULL GROUP BY u.EmployeeNumber;

-- أسطر الدفعة. سطر بلا رقم طلب يأخذ رقماً سالباً = -SalesSerial (فاتورة له وحده).
SELECT ISNULL(s.OrderID, -s.SalesSerial) AS OrderKey,
       s.SalesSerial, s.ItemNumber COLLATE DATABASE_DEFAULT AS ItemNumber, LEFT(s.ItemName, 500) COLLATE DATABASE_DEFAULT AS ItemName,
       CAST(ISNULL(s.Quantity, 0) AS decimal(18, 4)) AS Quantity, s.OriginalPrice, s.CustomerPrice, s.UnitPrice,
       ISNULL(s.Price, 0) AS LineTotal, s.UnitCost, ISNULL(s.Cost, 0) AS LineCost, ISNULL(s.Earn, 0) AS LineProfit,
       CAST(s.SalesDate AS date) AS SaleDate, CAST(s.SalesTime AS time(0)) AS SaleTime,
       LEFT(s.CustomerName, 300) COLLATE DATABASE_DEFAULT AS CustomerName,
       LTRIM(RTRIM(s.CustomerPhoneNumber)) COLLATE DATABASE_DEFAULT AS CustomerPhone,
       LTRIM(RTRIM(s.IDNumber)) COLLATE DATABASE_DEFAULT AS EmployeeNumber, s.UserShortName COLLATE DATABASE_DEFAULT AS CashierName,
       s.POSNumber, s.BranchNumber, s.IsModified, s.CountOfInternalUnits,
       LEFT(s.InternalUnitItemNumber, 200) COLLATE DATABASE_DEFAULT AS InternalUnitItemNumber,
       LEFT(s.InternalUnitItemName, 500) COLLATE DATABASE_DEFAULT AS InternalUnitItemName,
       s.QuantityBeforeSale, s.QuantityAfterSale, s.ParentItemNumber COLLATE DATABASE_DEFAULT AS ParentItemNumber,
       LEFT(s.InPackageItems, 1000) COLLATE DATABASE_DEFAULT AS InPackageItems,
       LEFT(s.InPackageQuantities, 1000) COLLATE DATABASE_DEFAULT AS InPackageQuantities,
       s.TotalInPackageQuantity, s.WeightInPackage, s.product_type COLLATE DATABASE_DEFAULT AS ProductType,
       LEFT(s.configurable_variations, 1000) COLLATE DATABASE_DEFAULT AS Variations,
       LEFT(s.configurable_variation_labels, 1000) COLLATE DATABASE_DEFAULT AS VariationLabels,
       LEFT(CAST(s.Comments AS nvarchar(max)), 1000) COLLATE DATABASE_DEFAULT AS Comments,
       s.SaleDayHijri, s.SaleMonthHijri, s.SaleYearHijri
INTO #ls_line
FROM {DB}.dbo.Sales AS s
WHERE ISNULL(s.OrderID, -s.SalesSerial) BETWEEN @From AND @To;
CREATE UNIQUE CLUSTERED INDEX IX_ls_line ON #ls_line (OrderKey, SalesSerial);

-- فاتورة لكل طلب له أسطر. الرأس من Orders إن وُجد، وإلا من أول سطر.
SELECT l.OrderKey,
       COUNT(*) AS LineCount, SUM(CASE WHEN l.Quantity < 0 THEN 1 ELSE 0 END) AS ReturnLineCount,
       SUM(l.LineTotal) AS ItemsTotal, SUM(l.LineCost) AS CostTotal, SUM(l.LineProfit) AS ProfitTotal,
       MIN(l.SalesSerial) AS FirstSerial
INTO #ls_ord
FROM #ls_line AS l
GROUP BY l.OrderKey;

INSERT INTO dbo.LegacySalesInvoices
    (SourceDb, LegacyOrderID, BusinessID, BranchID, LegacyBranchNumber, LegacyPOSNumber, SaleDate, SaleTime, SoldAtLocal,
     SaleDayHijri, SaleMonthHijri, SaleYearHijri, CashierUserID, CashierEmployeeNumber, CashierName,
     CustomerID, CustomerName, CustomerPhone, CustomerType, PriceType, PaymentMethod, CurrencyName, CurrencyRate,
     HeaderTotal, PaidAmount, ChangeAmount, CardLast4, CardHolderName, IsOrderToBranchConfirmed, HasLegacyHeader,
     LineCount, ReturnLineCount, ItemsTotal, CostTotal, ProfitTotal, Comments)
SELECT @Source, ord.OrderKey, @Business, @Branch, first.BranchNumber, ISNULL(head.POSNumber, first.POSNumber),
       d.SaleDate, d.SaleTime,
       CASE WHEN d.SaleDate IS NULL THEN NULL
            ELSE DATEADD(second, DATEDIFF(second, CAST('00:00' AS time(0)), ISNULL(d.SaleTime, CAST('00:00' AS time(0)))), CAST(d.SaleDate AS datetime2(0))) END,
       CASE WHEN first.SaleDayHijri BETWEEN 1 AND 30 THEN first.SaleDayHijri END,
       CASE WHEN first.SaleMonthHijri BETWEEN 1 AND 12 THEN first.SaleMonthHijri END,
       CASE WHEN first.SaleYearHijri BETWEEN 1 AND 32767 THEN first.SaleYearHijri END,
       usr.UserID, first.EmployeeNumber, ISNULL(head.UserShortName COLLATE DATABASE_DEFAULT, first.CashierName),
       cust.CustomerID, ISNULL(LEFT(head.CustomerName, 300) COLLATE DATABASE_DEFAULT, first.CustomerName), ph.Phone,
       head.CustomerType, head.PriceType, head.PaymentMethod, head.CurrencyName, head.CurrencyChangeValue,
       head.OrderTotal, head.PaidAmount, head.ChangeAmount,
       CASE WHEN LEN(LTRIM(RTRIM(head.CardNumber))) >= 4 THEN RIGHT(LTRIM(RTRIM(head.CardNumber)), 4) END,
       LEFT(head.CardHolderName, 200), head.IsOrderToBranchConfirmed,
       CASE WHEN head.OrderID IS NULL THEN 0 ELSE 1 END,
       ord.LineCount, ord.ReturnLineCount, ord.ItemsTotal, ord.CostTotal, ord.ProfitTotal,
       LEFT(head.Comments, 1000)
FROM #ls_ord AS ord
INNER JOIN #ls_line AS first ON first.OrderKey = ord.OrderKey AND first.SalesSerial = ord.FirstSerial
LEFT JOIN {DB}.dbo.Orders AS head ON head.OrderID = ord.OrderKey
CROSS APPLY (SELECT ISNULL(first.SaleDate, CAST(head.OrderDate AS date)) AS SaleDate,
                    ISNULL(first.SaleTime, CAST(head.OrderTime AS time(0))) AS SaleTime) AS d
CROSS APPLY (SELECT NULLIF(ISNULL(NULLIF(LTRIM(RTRIM(head.CustomerPhoneNumber COLLATE DATABASE_DEFAULT)), N''), first.CustomerPhone), N'') AS Phone) AS ph
LEFT JOIN #ls_cust AS cust ON cust.Phone = ph.Phone AND ph.Phone <> N'10101010'
LEFT JOIN #ls_user AS usr ON usr.EmployeeNumber = first.EmployeeNumber
WHERE NOT EXISTS (SELECT 1 FROM dbo.LegacySalesInvoices AS x WHERE x.SourceDb = @Source AND x.LegacyOrderID = ord.OrderKey);
DECLARE @Invoices int = @@ROWCOUNT;

INSERT INTO dbo.LegacySalesLines
    (LegacyInvoiceID, SourceDb, LegacySalesSerial, BranchID, SaleDate, SaleTime, ItemID, ItemNumber, ItemName,
     Quantity, OriginalPrice, CustomerPrice, UnitPrice, LineTotal, UnitCost, LineCost, LineProfit, IsModified,
     CountOfInternalUnits, InternalUnitItemNumber, InternalUnitItemName, QuantityBeforeSale, QuantityAfterSale,
     ParentItemNumber, InPackageItems, InPackageQuantities, TotalInPackageQuantity, WeightInPackage, ProductType,
     Variations, VariationLabels, Comments)
SELECT inv.LegacyInvoiceID, @Source, l.SalesSerial, @Branch, ISNULL(l.SaleDate, inv.SaleDate), ISNULL(l.SaleTime, inv.SaleTime),
       item.ItemID, l.ItemNumber, l.ItemName,
       l.Quantity, l.OriginalPrice, l.CustomerPrice, l.UnitPrice, l.LineTotal, l.UnitCost, l.LineCost, l.LineProfit, l.IsModified,
       l.CountOfInternalUnits, l.InternalUnitItemNumber, l.InternalUnitItemName, l.QuantityBeforeSale, l.QuantityAfterSale,
       l.ParentItemNumber, l.InPackageItems, l.InPackageQuantities, l.TotalInPackageQuantity, l.WeightInPackage, l.ProductType,
       l.Variations, l.VariationLabels, l.Comments
FROM #ls_line AS l
INNER JOIN dbo.LegacySalesInvoices AS inv ON inv.SourceDb = @Source AND inv.LegacyOrderID = l.OrderKey
LEFT JOIN dbo.Items AS item ON item.ItemNumber = l.ItemNumber
WHERE NOT EXISTS (SELECT 1 FROM dbo.LegacySalesLines AS x WHERE x.SourceDb = @Source AND x.LegacySalesSerial = l.SalesSerial)
ORDER BY inv.LegacyInvoiceID, l.SalesSerial;
DECLARE @Lines int = @@ROWCOUNT;

SELECT @Source AS SourceDb, @From AS FromOrder, @To AS ToOrder, (SELECT COUNT(*) FROM #ls_ord) AS OrdersInRange,
       (SELECT COUNT(*) FROM #ls_line) AS LinesInRange, @Invoices AS InvoicesInserted, @Lines AS LinesInserted;

DROP TABLE #ls_cust; DROP TABLE #ls_user; DROP TABLE #ls_line; DROP TABLE #ls_ord;
