INSERT INTO dbo.SupplierPaymentAllocations (AllocationID, PaymentID, InvoiceID, Amount)
SELECT CAST('5357414C-' + RIGHT('0000' + CAST(a.Idx AS varchar(4)), 4) + '-4000-8000-' + RIGHT('000000000000' + CAST(a.PaySerial AS varchar(12)), 12) AS uniqueidentifier),
       CAST('53575041-0000-4000-8000-' + RIGHT('000000000000' + CAST(a.PaySerial AS varchar(12)), 12) AS uniqueidentifier),
       CAST('5357494E-0000-4000-8000-' + RIGHT('000000000000' + CAST(a.InvoiceNumber AS varchar(12)), 12) AS uniqueidentifier),
       a.Amount
FROM #alloc AS a
WHERE NOT EXISTS (SELECT 1 FROM dbo.SupplierPaymentAllocations x
                  WHERE x.PaymentID = CAST('53575041-0000-4000-8000-' + RIGHT('000000000000' + CAST(a.PaySerial AS varchar(12)), 12) AS uniqueidentifier)
                    AND x.InvoiceID = CAST('5357494E-0000-4000-8000-' + RIGHT('000000000000' + CAST(a.InvoiceNumber AS varchar(12)), 12) AS uniqueidentifier))
  AND EXISTS (SELECT 1 FROM dbo.SupplierPayments x
              WHERE x.PaymentID = CAST('53575041-0000-4000-8000-' + RIGHT('000000000000' + CAST(a.PaySerial AS varchar(12)), 12) AS uniqueidentifier))
  -- a rerun allocates only for payments that have no allocations yet
  AND NOT EXISTS (SELECT 1 FROM dbo.SupplierPaymentAllocations x
                  WHERE x.PaymentID = CAST('53575041-0000-4000-8000-' + RIGHT('000000000000' + CAST(a.PaySerial AS varchar(12)), 12) AS uniqueidentifier));
PRINT CONCAT(N'allocations inserted: ', @@ROWCOUNT);

-- Central follower invoices keep their own row counter far above the legacy numbers.
IF IDENT_CURRENT(N'dbo.PurchaseInvoices') < 1000000 DBCC CHECKIDENT (N'dbo.PurchaseInvoices', RESEED, 1000000) WITH NO_INFOMSGS;

-- checks
IF EXISTS (SELECT a.InvoiceID FROM dbo.SupplierPaymentAllocations a JOIN dbo.SupplierPayments p ON p.PaymentID = a.PaymentID AND p.LegacySource = N'swstore'
           GROUP BY a.InvoiceID HAVING SUM(a.Amount) > (SELECT SUM(l.Amount) FROM dbo.SupplierLedger l WHERE l.InvoiceID = a.InvoiceID) + 0.01)
    THROW 50006, N'over-allocated invoice', 1;
SELECT N'legacy vs imported' AS chk,
       (SELECT SUM(TransactionAmount) FROM swstore.dbo.ProvidersMoneyTransactions WHERE TransactionType IN ('I','P') AND ProviderName IS NOT NULL
          AND NOT (TransactionType = 'I' AND InvoiceNumber IN (SELECT InvoiceNumber FROM #skip))) AS LegacyBalance,
       (SELECT SUM(Amount) FROM dbo.SupplierLedger WHERE LegacySource = N'swstore') AS ImportedBalance,
       (SELECT COUNT(*) FROM dbo.SupplierLedger WHERE LegacySource = N'swstore') AS LedgerRows,
       (SELECT COUNT(*) FROM dbo.PurchaseInvoices WHERE LegacySource = N'swstore') AS Invoices,
       (SELECT COUNT(*) FROM dbo.PurchaseInvoiceLines WHERE LegacyLineSerial IS NOT NULL) AS Lines,
       (SELECT COUNT(*) FROM dbo.PurchaseInvoiceLines WHERE LegacyLineSerial IS NOT NULL AND ItemID = '00000000-0000-0000-0000-000000000000') AS LinesNoItem,
       (SELECT COUNT(*) FROM dbo.SupplierPayments WHERE LegacySource = N'swstore') AS Payments,
       (SELECT COUNT(*) FROM dbo.SupplierPaymentAllocations a JOIN dbo.SupplierPayments p ON p.PaymentID = a.PaymentID WHERE p.LegacySource = N'swstore') AS Allocations;
SELECT Method, COUNT(*) n, SUM(Amount) amt FROM dbo.SupplierPayments WHERE LegacySource = N'swstore' GROUP BY Method;
SELECT x.K, x.Legacy, y.Imported FROM
 (SELECT m.K, SUM(p.TransactionAmount) Legacy FROM swstore.dbo.ProvidersMoneyTransactions p JOIN #map m ON m.Raw = p.ProviderName COLLATE Arabic_CI_AS
  WHERE p.TransactionType IN ('I','P') AND NOT (p.TransactionType = 'I' AND p.InvoiceNumber IN (SELECT InvoiceNumber FROM #skip)) GROUP BY m.K) x
 FULL JOIN (SELECT SupplierKey K, SUM(Amount) Imported FROM dbo.SupplierLedger WHERE LegacySource = N'swstore' GROUP BY SupplierKey) y ON y.K = x.K COLLATE Arabic_CI_AS
WHERE ABS(ISNULL(x.Legacy,0) - ISNULL(y.Imported,0)) > 0.001;
SELECT TOP 40 l.SupplierName, SUM(l.Amount) AS BalanceAll, SUM(CASE WHEN l.LegacySource IS NULL THEN l.Amount ELSE 0 END) AS NewSystemPart
FROM dbo.SupplierLedger l GROUP BY l.SupplierName ORDER BY ABS(SUM(l.Amount)) DESC;
SELECT COUNT(*) AS StockMovementsTouched FROM dbo.PurchaseInvoiceLines WHERE LegacyLineSerial IS NOT NULL AND (PostedLineID IS NOT NULL OR OwnerItemID IS NOT NULL);
