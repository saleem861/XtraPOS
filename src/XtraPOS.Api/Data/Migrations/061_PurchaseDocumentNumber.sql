-- Purchase invoice number for the whole company.
-- The number is reserved on XtraPOS_Central when a new invoice opens (PurchaseInvoiceCounters, central migration 050),
-- so two warehouse devices never give the same number. InvoiceNumber stays as the local row counter.
-- Adds one nullable column and an index. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF COL_LENGTH(N'dbo.PurchaseInvoices', N'DocumentNumber') IS NULL
BEGIN
    ALTER TABLE dbo.PurchaseInvoices ADD DocumentNumber int NULL;
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_PurchaseInvoices_Document' AND object_id = OBJECT_ID(N'dbo.PurchaseInvoices'))
BEGIN
    EXEC (N'CREATE UNIQUE INDEX UX_PurchaseInvoices_Document ON dbo.PurchaseInvoices (BusinessID, DocumentNumber) WHERE DocumentNumber IS NOT NULL;');
END;
