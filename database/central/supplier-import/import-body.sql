-- legacy local time (Hebron) -> UTC
IF NOT EXISTS (SELECT 1 FROM sys.time_zone_info WHERE name = N'West Bank Standard Time') THROW 50002, N'time zone missing', 1;

-- 1) banks used by legacy cheques
INSERT INTO dbo.Banks (BankID, BusinessID, BankName, BankKey, IsActive, CreatedByName)
SELECT NEWID(), 'BUSINESS', b.Name, b.K, 1, N'استيراد النظام القديم'
FROM (SELECT DISTINCT Name, K FROM #bank) AS b
WHERE NOT EXISTS (SELECT 1 FROM dbo.Banks x WHERE x.BusinessID = 'BUSINESS' AND x.BankKey = b.K COLLATE Arabic_CI_AS);

-- 2) invoices: approved in swstore, or counted in its supplier ledger
SELECT i.InvoiceNumber,
       CAST('5357494E-0000-4000-8000-' + RIGHT('000000000000' + CAST(i.InvoiceNumber AS varchar(12)), 12) AS uniqueidentifier) AS InvoiceID,
       COALESCE(NULLIF(LTRIM(RTRIM(i.Provider)), N''), led.ProviderName, N'غير محدد') COLLATE Arabic_CI_AS AS Provider,
       CAST(COALESCE(i.InvoiceDate, led.TransactionDate,
            (SELECT MAX(p.InvoiceDate) FROM swstore.dbo.Invoices p WHERE p.InvoiceNumber < i.InvoiceNumber)) AS date) AS InvoiceDate,
       COALESCE(CAST(i.InvoiceTime AS time(0)), CAST('12:00' AS time(0))) AS InvoiceTime,
       i.InvoiceTotalCost, i.IsApproved, CAST(i.Comments AS nvarchar(max)) COLLATE Arabic_CI_AS AS Comments,
       i.UserShortName COLLATE Arabic_CI_AS AS UserShortName,
       NULLIF(LTRIM(RTRIM(i.ProviderInvoiceNumber)), N'') COLLATE Arabic_CI_AS AS ProviderInvoiceNumber,
       CASE WHEN i.PaymentMethod = N'كاش' THEN N'Cash' ELSE N'Credit' END AS PaymentMethod
INTO #inv
FROM swstore.dbo.Invoices AS i
OUTER APPLY (SELECT TOP (1) p.ProviderName, p.TransactionDate FROM swstore.dbo.ProvidersMoneyTransactions p
             WHERE p.TransactionType = 'I' AND p.InvoiceNumber = i.InvoiceNumber AND p.TransactionAmount IS NOT NULL ORDER BY p.Serial) AS led
WHERE i.IsApproved = 1
   OR EXISTS (SELECT 1 FROM swstore.dbo.ProvidersMoneyTransactions p
              WHERE p.TransactionType = 'I' AND p.InvoiceNumber = i.InvoiceNumber AND p.TransactionAmount IS NOT NULL);

UPDATE #inv SET InvoiceDate = '2018-11-07' WHERE InvoiceDate IS NULL;
DELETE FROM #inv WHERE InvoiceNumber IN (SELECT InvoiceNumber FROM #skip);
SELECT N'unmapped invoice supplier' AS chk, v.InvoiceNumber, v.Provider FROM #inv v WHERE NOT EXISTS (SELECT 1 FROM #map m WHERE m.Raw = v.Provider);
IF EXISTS (SELECT 1 FROM #inv v WHERE NOT EXISTS (SELECT 1 FROM #map m WHERE m.Raw = v.Provider)) THROW 50003, N'invoice supplier without mapping', 1;

IF EXISTS (SELECT 1 FROM swstore.dbo.Inputs x JOIN #inv v ON v.InvoiceNumber = x.InvoiceNumber GROUP BY x.InvoiceNumber HAVING COUNT(*) > 9999) THROW 50007, N'too many lines', 1;
SELECT x.serial, x.InvoiceNumber,
       ROW_NUMBER() OVER (PARTITION BY x.InvoiceNumber ORDER BY x.serial, x.ItemNumber, x.Quantity, x.Cost) AS LineNumber,
       COALESCE(item.ItemID, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)) AS ItemID,
       LEFT(ISNULL(NULLIF(LTRIM(RTRIM(x.ItemNumber)), N''), N'-'), 100) COLLATE Arabic_CI_AS AS ItemNumber,
       LEFT(COALESCE(NULLIF(LTRIM(RTRIM(x.ItemName)), N'') COLLATE Arabic_CI_AS, item.ItemName COLLATE Arabic_CI_AS, x.ItemNumber COLLATE Arabic_CI_AS, N'-'), 500) AS ItemName,
       CAST(ROUND(ISNULL(x.Quantity, 0), 4) AS decimal(18, 4)) AS Quantity,
       CAST(ISNULL(x.Cost, 0) AS decimal(19, 4)) AS UnitCost,
       CAST(COALESCE(x.SubTotal, x.Cost * x.Quantity, 0) AS decimal(19, 4)) AS LineTotal,
       CAST(x.CurrentCost AS decimal(19, 4)) AS CostBefore,
       CAST(ROUND(x.CurrentQuantity, 4) AS decimal(18, 4)) AS QuantityBefore
INTO #lines
FROM swstore.dbo.Inputs AS x
INNER JOIN #inv AS v ON v.InvoiceNumber = x.InvoiceNumber
OUTER APPLY (SELECT TOP (1) it.ItemID, it.ItemName FROM dbo.Items it
             WHERE it.ItemNumber = x.ItemNumber COLLATE Arabic_CI_AS ORDER BY it.IsActive DESC) AS item;

SET IDENTITY_INSERT dbo.PurchaseInvoices ON;
INSERT INTO dbo.PurchaseInvoices
    (InvoiceID, InvoiceNumber, BusinessID, BranchID, SupplierName, SupplierKey, SupplierInvoiceNumber, PaymentMethod, InvoiceDate, Notes,
     Status, TotalCost, LineCount, ApprovalRound, CreatedByName, CreatedAt, UpdatedByName, UpdatedAt, ApprovedByName, ApprovedAt,
     DocumentNumber, LegacySource, LegacyInvoiceNumber)
SELECT v.InvoiceID, v.InvoiceNumber, 'BUSINESS', 'BRANCH', m.Name, m.K, LEFT(v.ProviderInvoiceNumber, 100), v.PaymentMethod, v.InvoiceDate,
       LEFT(NULLIF(LTRIM(RTRIM(v.Comments)), N''), 1000), N'Approved',
       CAST(COALESCE(v.InvoiceTotalCost, (SELECT SUM(l.LineTotal) FROM #lines l WHERE l.InvoiceNumber = v.InvoiceNumber), 0) AS decimal(19, 4)),
       (SELECT COUNT(*) FROM #lines l WHERE l.InvoiceNumber = v.InvoiceNumber), 1,
       LEFT(v.UserShortName, 200), t.Utc, LEFT(v.UserShortName, 200), t.Utc, LEFT(v.UserShortName, 200), t.Utc,
       NULL, N'swstore', v.InvoiceNumber
FROM #inv AS v
INNER JOIN #map AS m ON m.Raw = v.Provider
CROSS APPLY (SELECT CAST(DATEADD(SECOND, DATEDIFF(SECOND, CAST('00:00' AS time(0)), v.InvoiceTime), CAST(v.InvoiceDate AS datetime2(0)))
                     AT TIME ZONE 'West Bank Standard Time' AT TIME ZONE 'UTC' AS datetime2(0)) AS Utc) AS t
WHERE NOT EXISTS (SELECT 1 FROM dbo.PurchaseInvoices p WHERE p.InvoiceID = v.InvoiceID);
PRINT CONCAT(N'invoices inserted: ', @@ROWCOUNT);
SET IDENTITY_INSERT dbo.PurchaseInvoices OFF;

INSERT INTO dbo.PurchaseInvoiceLines
    (LineID, InvoiceID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, UnitCost, LineTotal, CostBefore, CompanyQuantityBefore, LegacyLineSerial)
SELECT CAST('53574C4E-' + RIGHT('0000' + CAST(l.LineNumber AS varchar(4)), 4) + '-4000-8000-' + RIGHT('000000000000' + CAST(l.InvoiceNumber AS varchar(12)), 12) AS uniqueidentifier),
       CAST('5357494E-0000-4000-8000-' + RIGHT('000000000000' + CAST(l.InvoiceNumber AS varchar(12)), 12) AS uniqueidentifier),
       l.LineNumber, l.ItemID, l.ItemNumber, l.ItemName, l.Quantity, l.UnitCost, l.LineTotal, l.CostBefore, l.QuantityBefore, l.serial
FROM #lines AS l
WHERE NOT EXISTS (SELECT 1 FROM dbo.PurchaseInvoiceLines x
                  WHERE x.LineID = CAST('53574C4E-' + RIGHT('0000' + CAST(l.LineNumber AS varchar(4)), 4) + '-4000-8000-' + RIGHT('000000000000' + CAST(l.InvoiceNumber AS varchar(12)), 12) AS uniqueidentifier));
PRINT CONCAT(N'lines inserted: ', @@ROWCOUNT);

-- 3) legacy supplier ledger rows
SELECT p.Serial, p.TransactionType, p.ProviderName COLLATE Arabic_CI_AS AS Provider, p.TransactionAmount, p.InvoiceNumber,
       CAST(p.TransactionDate AS date) AS TransactionDate,
       CAST(COALESCE(p.RegistrationDate, p.TransactionDate) AS date) AS RegDate,
       COALESCE(CAST(p.RegistrationTime AS time(0)), CAST(p.TransactionTime AS time(0)), CAST('12:00' AS time(0))) AS RegTime,
       NULLIF(LTRIM(RTRIM(p.ChequeNumber)), N'') COLLATE Arabic_CI_AS AS ChequeNumber,
       NULLIF(LTRIM(RTRIM(p.BankName)), N'') COLLATE Arabic_CI_AS AS BankName,
       NULLIF(LTRIM(RTRIM(CAST(p.InvoicesCoveredByThisPayment AS nvarchar(400)))), N'') COLLATE Arabic_CI_AS AS Covered,
       NULLIF(LTRIM(RTRIM(CAST(p.PaymentReceiverName AS nvarchar(400)))), N'') COLLATE Arabic_CI_AS AS Receiver,
       p.UserShortName COLLATE Arabic_CI_AS AS UserShortName, p.IDNumber COLLATE Arabic_CI_AS AS IDNumber, p.POSNumber,
       p.AuditingResult, p.IsItConfirmed, p.AuditedChequeNumber COLLATE Arabic_CI_AS AS AuditedChequeNumber,
       CASE WHEN NULLIF(LTRIM(RTRIM(p.ChequeNumber)), N'') IS NOT NULL THEN N'Cheque'
            WHEN p.IDNumber LIKE N'Pre:%' THEN N'Prepaid' ELSE N'Cash' END AS Method
INTO #pmt
FROM swstore.dbo.ProvidersMoneyTransactions AS p
WHERE p.TransactionType IN ('I', 'P') AND p.TransactionAmount IS NOT NULL AND p.TransactionAmount <> 0 AND p.ProviderName IS NOT NULL;
SELECT N'unmapped ledger supplier' AS chk, v.Serial, v.Provider FROM #pmt v WHERE NOT EXISTS (SELECT 1 FROM #map m WHERE m.Raw = v.Provider);
DELETE FROM #pmt WHERE TransactionType = 'I' AND InvoiceNumber IN (SELECT InvoiceNumber FROM #skip);
IF EXISTS (SELECT 1 FROM #pmt v WHERE NOT EXISTS (SELECT 1 FROM #map m WHERE m.Raw = v.Provider)) THROW 50004, N'ledger supplier without mapping', 1;

INSERT INTO dbo.SupplierPayments
    (PaymentID, BusinessID, BranchID, SupplierName, SupplierKey, Method, Amount, PaymentDate, DueDate, BankID, ChequeNumber, ReceiverName,
     Status, CreatedByName, CreatedAt, ClientRequestID, LegacySource, LegacySerial, Notes)
SELECT CAST('53575041-0000-4000-8000-' + RIGHT('000000000000' + CAST(p.Serial AS varchar(12)), 12) AS uniqueidentifier),
       'BUSINESS', 'BRANCH', m.Name, m.K, p.Method, -p.TransactionAmount, p.RegDate, p.TransactionDate,
       CASE WHEN p.Method = N'Cheque' THEN bank.BankID END,
       CASE WHEN p.Method = N'Cheque' THEN LEFT(p.ChequeNumber, 30) END,
       LEFT(p.Receiver, 200), N'Active', LEFT(p.UserShortName, 200), t.Utc,
       CAST('53575251-0000-4000-8000-' + RIGHT('000000000000' + CAST(p.Serial AS varchar(12)), 12) AS uniqueidentifier),
       N'swstore', p.Serial,
       LEFT(CONCAT_WS(N' · ',
            CONCAT(N'دفعة النظام القديم ', p.Serial),
            CASE WHEN p.Covered IS NOT NULL THEN CONCAT(N'الفواتير المغطاة: ', p.Covered) END,
            CASE WHEN p.Method = N'Prepaid' THEN CONCAT(N'مسبق من سحب درج ', SUBSTRING(p.IDNumber, 5, 50)) END,
            CASE WHEN p.POSNumber IS NOT NULL THEN CONCAT(N'نقطة ', p.POSNumber) END,
            CASE WHEN p.AuditingResult = 1 THEN N'مدققة' WHEN p.AuditingResult = 0 THEN N'التدقيق: غير مطابقة' END,
            CASE WHEN p.IsItConfirmed = 1 THEN N'مؤكدة' END,
            CASE WHEN NULLIF(p.AuditedChequeNumber, N'') IS NOT NULL THEN CONCAT(N'شيك مدقق ', p.AuditedChequeNumber) END), 1000)
FROM #pmt AS p
INNER JOIN #map AS m ON m.Raw = p.Provider
LEFT JOIN #bank AS b ON b.Raw = p.BankName
LEFT JOIN dbo.Banks AS bank ON bank.BusinessID = 'BUSINESS' AND bank.BankKey = b.K COLLATE Arabic_CI_AS
CROSS APPLY (SELECT CAST(DATEADD(SECOND, DATEDIFF(SECOND, CAST('00:00' AS time(0)), p.RegTime), CAST(p.RegDate AS datetime2(0)))
                     AT TIME ZONE 'West Bank Standard Time' AT TIME ZONE 'UTC' AS datetime2(0)) AS Utc) AS t
WHERE p.TransactionType = 'P' AND p.TransactionAmount < 0
  AND NOT EXISTS (SELECT 1 FROM dbo.SupplierPayments x
                  WHERE x.PaymentID = CAST('53575041-0000-4000-8000-' + RIGHT('000000000000' + CAST(p.Serial AS varchar(12)), 12) AS uniqueidentifier));
PRINT CONCAT(N'payments inserted: ', @@ROWCOUNT);
IF EXISTS (SELECT 1 FROM dbo.SupplierPayments WHERE LegacySource = N'swstore' AND Method = N'Cheque' AND BankID IS NULL) THROW 50005, N'cheque without bank', 1;

INSERT INTO dbo.SupplierLedger
    (EntryID, BusinessID, BranchID, SupplierName, SupplierKey, EntryType, Amount, InvoiceID, InvoiceNumber, SupplierInvoiceNumber,
     PaymentMethod, EntryDate, CreatedByName, CreatedAt, PaymentID, LegacySource, Notes)
SELECT CAST(CASE WHEN p.TransactionType = 'I' THEN '53574C49' ELSE '53574C50' END + '-0000-4000-8000-'
            + RIGHT('000000000000' + CAST(p.Serial AS varchar(12)), 12) AS uniqueidentifier),
       'BUSINESS', 'BRANCH', m.Name, m.K,
       CASE WHEN p.TransactionType = 'I' THEN N'Invoice' WHEN p.TransactionAmount < 0 THEN N'Payment' ELSE N'Adjustment' END,
       CAST(p.TransactionAmount AS decimal(19, 4)),
       CASE WHEN p.TransactionType = 'I' THEN inv.InvoiceID END,
       CASE WHEN p.TransactionType = 'I' THEN p.InvoiceNumber END,
       CASE WHEN p.TransactionType = 'I' THEN LEFT(inv.ProviderInvoiceNumber, 100) END,
       CASE WHEN p.TransactionType = 'I' THEN COALESCE(inv.PaymentMethod, N'Credit') ELSE p.Method END,
       CASE WHEN p.TransactionType = 'I' THEN p.TransactionDate ELSE p.RegDate END,
       LEFT(p.UserShortName, 200), t.Utc,
       CASE WHEN p.TransactionType = 'P' AND p.TransactionAmount < 0
            THEN CAST('53575041-0000-4000-8000-' + RIGHT('000000000000' + CAST(p.Serial AS varchar(12)), 12) AS uniqueidentifier) END,
       N'swstore',
       CASE WHEN p.TransactionType = 'P' AND p.TransactionAmount > 0 THEN LEFT(CONCAT_WS(N' · ', CONCAT(N'تسوية النظام القديم ', p.Serial), p.Receiver,
            CASE WHEN p.Covered IS NOT NULL THEN CONCAT(N'الفواتير: ', p.Covered) END,
            CASE WHEN p.ChequeNumber IS NOT NULL THEN CONCAT(N'شيك ', p.ChequeNumber, N' ', p.BankName) END), 1000)
            WHEN p.TransactionType = 'I' AND inv.InvoiceID IS NULL THEN CONCAT(N'فاتورة النظام القديم ', p.InvoiceNumber, N' (غير موجودة في جدول الفواتير القديم)') END
FROM #pmt AS p
INNER JOIN #map AS m ON m.Raw = p.Provider
LEFT JOIN #inv AS inv ON p.TransactionType = 'I' AND inv.InvoiceNumber = p.InvoiceNumber
CROSS APPLY (SELECT CAST(DATEADD(SECOND, DATEDIFF(SECOND, CAST('00:00' AS time(0)), p.RegTime), CAST(p.RegDate AS datetime2(0)))
                     AT TIME ZONE 'West Bank Standard Time' AT TIME ZONE 'UTC' AS datetime2(0)) AS Utc) AS t
WHERE NOT EXISTS (SELECT 1 FROM dbo.SupplierLedger x
                  WHERE x.EntryID = CAST(CASE WHEN p.TransactionType = 'I' THEN '53574C49' ELSE '53574C50' END + '-0000-4000-8000-'
                                         + RIGHT('000000000000' + CAST(p.Serial AS varchar(12)), 12) AS uniqueidentifier));
PRINT CONCAT(N'ledger entries inserted: ', @@ROWCOUNT);
