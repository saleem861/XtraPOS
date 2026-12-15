SELECT N'P' k, Serial, ProviderName, CONVERT(char(10),TransactionDate,23) td, CONVERT(char(10),RegistrationDate,23) rd, TransactionAmount, ISNULL(REPLACE(REPLACE(InvoicesCoveredByThisPayment,CHAR(13),' '),CHAR(10),' '),'') cov, ISNULL(CAST(IsItCash AS int),-1) cash, ISNULL(ChequeNumber,'') chq, ISNULL(BankName,'') bank, ISNULL(IDNumber,'') idn, ISNULL(CAST(POSNumber AS varchar(10)),'') pos
FROM swstore.dbo.ProvidersMoneyTransactions WHERE TransactionType='P' ORDER BY Serial;
SELECT N'I' k, Serial, ProviderName, CONVERT(char(10),TransactionDate,23) td, ISNULL(InvoiceNumber,-1) inv, TransactionAmount FROM swstore.dbo.ProvidersMoneyTransactions WHERE TransactionType='I' ORDER BY Serial;
SELECT N'V' k, InvoiceNumber, ISNULL(Provider,'') p, CONVERT(char(10),InvoiceDate,23) d, ISNULL(InvoiceTotalCost,0) t, ISNULL(CAST(IsApproved AS int),-1) a,
 (SELECT COUNT(*) FROM swstore.dbo.Inputs x WHERE x.InvoiceNumber=i.InvoiceNumber) nl
FROM swstore.dbo.Invoices i WHERE IsApproved=1 OR EXISTS (SELECT 1 FROM swstore.dbo.ProvidersMoneyTransactions p WHERE p.TransactionType='I' AND p.InvoiceNumber=i.InvoiceNumber)
 OR (ISNULL(InvoiceTotalCost,0)<>0) OR EXISTS (SELECT 1 FROM swstore.dbo.Inputs x WHERE x.InvoiceNumber=i.InvoiceNumber) ORDER BY InvoiceNumber;
SELECT N'S' k, SupplierName FROM dbo.Suppliers; SELECT DISTINCT N'L' k, SupplierName, SupplierKey FROM dbo.SupplierLedger;
SELECT N'P+' k, * FROM swstore.dbo.ProvidersMoneyTransactions WHERE TransactionType='P' AND TransactionAmount>0;
SELECT N'B0' k, COUNT(*) FROM swstore.dbo.ProvidersMoneyTransactions WHERE TransactionType='P' AND ISNULL(ChequeNumber,'')<>'' AND ISNULL(BankName,'')='';
