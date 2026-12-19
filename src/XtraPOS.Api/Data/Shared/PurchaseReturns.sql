-- Branch migration 085 and central migration 086 (same file). «مرتجع للتاجر» (owner decision 19 December 2026):
-- a purchase invoice line with a negative quantity returns the item to the supplier, as in the legacy system.
-- Every returned quantity is linked to the approved invoice(s) the item came in on (PurchaseReturnLinks), like a payment
-- allocation. On approval the stock goes down, the company cost is re-averaged, and central gets one «مرتجع» ledger row
-- per linked invoice (negative amount on that invoice), so the supplier balance and that invoice's remaining go down.
-- Additive: a rebuilt CHECK (quantity not zero), one new table, two nullable ledger columns and a rebuilt ledger type CHECK.
-- Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PurchaseInvoiceLines', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_PurchaseInvoiceLines_Quantity'
                   AND parent_object_id = OBJECT_ID(N'dbo.PurchaseInvoiceLines') AND definition LIKE N'%<>%')
BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_PurchaseInvoiceLines_Quantity' AND parent_object_id = OBJECT_ID(N'dbo.PurchaseInvoiceLines'))
        ALTER TABLE dbo.PurchaseInvoiceLines DROP CONSTRAINT CK_PurchaseInvoiceLines_Quantity;

    -- Imported legacy lines (central only) keep their own rule: any quantity.
    IF COL_LENGTH(N'dbo.PurchaseInvoiceLines', N'LegacyLineSerial') IS NOT NULL
        EXEC (N'ALTER TABLE dbo.PurchaseInvoiceLines ADD CONSTRAINT CK_PurchaseInvoiceLines_Quantity CHECK (Quantity <> 0 OR LegacyLineSerial IS NOT NULL);');
    ELSE
        EXEC (N'ALTER TABLE dbo.PurchaseInvoiceLines ADD CONSTRAINT CK_PurchaseInvoiceLines_Quantity CHECK (Quantity <> 0);');
END;

-- Which approved invoice(s) each returned item came in on. Quantity is in the return line's own unit.
-- The source invoice may live on this database or, for an imported legacy invoice, on central: no foreign key to it.
IF OBJECT_ID(N'dbo.PurchaseInvoices', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.PurchaseReturnLinks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PurchaseReturnLinks
    (
        LinkID uniqueidentifier NOT NULL CONSTRAINT PK_PurchaseReturnLinks PRIMARY KEY,
        ReturnInvoiceID uniqueidentifier NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        SourceInvoiceID uniqueidentifier NOT NULL,
        SourceInvoiceNumber int NOT NULL,
        SourceSupplierInvoiceNumber nvarchar(100) NULL,
        SourceInvoiceDate date NOT NULL,
        Quantity decimal(18, 4) NOT NULL,
        UnitCost decimal(19, 4) NOT NULL CONSTRAINT DF_PurchaseReturnLinks_UnitCost DEFAULT (0),
        Amount decimal(19, 4) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PurchaseReturnLinks_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_PurchaseReturnLinks_Invoice FOREIGN KEY (ReturnInvoiceID) REFERENCES dbo.PurchaseInvoices (InvoiceID) ON DELETE CASCADE,
        CONSTRAINT UX_PurchaseReturnLinks_Line UNIQUE (ReturnInvoiceID, ItemID, SourceInvoiceID),
        CONSTRAINT CK_PurchaseReturnLinks_Quantity CHECK (Quantity > 0)
    );
    CREATE INDEX IX_PurchaseReturnLinks_Source ON dbo.PurchaseReturnLinks (SourceInvoiceID) INCLUDE (ReturnInvoiceID, ItemID, Quantity, Amount);
END;

-- Central ledger: a return row sits on the source invoice (InvoiceID) and names the return invoice.
IF OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.SupplierLedger', N'ReturnInvoiceID') IS NULL
    ALTER TABLE dbo.SupplierLedger ADD ReturnInvoiceID uniqueidentifier NULL, ReturnInvoiceNumber int NULL;

IF OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SupplierLedger_Type'
                   AND parent_object_id = OBJECT_ID(N'dbo.SupplierLedger') AND definition LIKE N'%ReturnReversal%')
BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SupplierLedger_Type' AND parent_object_id = OBJECT_ID(N'dbo.SupplierLedger'))
        ALTER TABLE dbo.SupplierLedger DROP CONSTRAINT CK_SupplierLedger_Type;
    ALTER TABLE dbo.SupplierLedger ADD CONSTRAINT CK_SupplierLedger_Type
        CHECK (EntryType IN (N'Invoice', N'InvoiceReversal', N'Payment', N'PaymentReversal', N'OpeningBalance', N'Adjustment', N'Return', N'ReturnReversal'));
END;

IF OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_SupplierLedger_ReturnInvoice' AND object_id = OBJECT_ID(N'dbo.SupplierLedger'))
    EXEC (N'CREATE INDEX IX_SupplierLedger_ReturnInvoice ON dbo.SupplierLedger (ReturnInvoiceID) WHERE ReturnInvoiceID IS NOT NULL;');
