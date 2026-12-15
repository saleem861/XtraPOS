-- Supplier history imported from the legacy warehouse database (swstore) into the normal purchase tables on XtraPOS_Central.
-- Imported rows are marked with LegacySource = N'swstore' and keep their legacy numbers. They never post stock and never change costs.
-- PurchaseInvoices: LegacySource, LegacyInvoiceNumber. PurchaseInvoiceLines: LegacyLineSerial (legacy return lines may be negative).
-- SupplierPayments: legacy cash and prepaid (from a drawer) payments besides cheques, LegacySource, LegacySerial, Notes.
-- SupplierLedger: LegacySource, Notes, and entry type Adjustment (a legacy settlement that raised the balance).
-- Filled by database/central/supplier-import. New nullable columns and rebuilt CHECKs only. Back up first. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PurchaseInvoices', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.PurchaseInvoices', N'LegacySource') IS NULL
    ALTER TABLE dbo.PurchaseInvoices ADD LegacySource nvarchar(20) NULL, LegacyInvoiceNumber int NULL;

IF OBJECT_ID(N'dbo.PurchaseInvoices', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_PurchaseInvoices_Legacy' AND object_id = OBJECT_ID(N'dbo.PurchaseInvoices'))
    EXEC (N'CREATE UNIQUE INDEX UX_PurchaseInvoices_Legacy ON dbo.PurchaseInvoices (LegacySource, LegacyInvoiceNumber) WHERE LegacySource IS NOT NULL;');

IF OBJECT_ID(N'dbo.PurchaseInvoiceLines', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.PurchaseInvoiceLines', N'LegacyLineSerial') IS NULL
    ALTER TABLE dbo.PurchaseInvoiceLines ADD LegacyLineSerial int NULL;

-- New lines keep the old rules. Only imported lines may carry a legacy return (negative quantity) or a negative cost.
IF OBJECT_ID(N'dbo.PurchaseInvoiceLines', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_PurchaseInvoiceLines_Quantity'
               AND parent_object_id = OBJECT_ID(N'dbo.PurchaseInvoiceLines') AND definition NOT LIKE N'%LegacyLineSerial%')
BEGIN
    ALTER TABLE dbo.PurchaseInvoiceLines DROP CONSTRAINT CK_PurchaseInvoiceLines_Quantity;
    EXEC (N'ALTER TABLE dbo.PurchaseInvoiceLines ADD CONSTRAINT CK_PurchaseInvoiceLines_Quantity CHECK (Quantity > 0 OR LegacyLineSerial IS NOT NULL);');
END;

IF OBJECT_ID(N'dbo.PurchaseInvoiceLines', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_PurchaseInvoiceLines_Cost'
               AND parent_object_id = OBJECT_ID(N'dbo.PurchaseInvoiceLines') AND definition NOT LIKE N'%LegacyLineSerial%')
BEGIN
    ALTER TABLE dbo.PurchaseInvoiceLines DROP CONSTRAINT CK_PurchaseInvoiceLines_Cost;
    EXEC (N'ALTER TABLE dbo.PurchaseInvoiceLines ADD CONSTRAINT CK_PurchaseInvoiceLines_Cost CHECK (UnitCost >= 0 OR LegacyLineSerial IS NOT NULL);');
END;

IF OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.SupplierPayments', N'LegacySource') IS NULL
    ALTER TABLE dbo.SupplierPayments ADD LegacySource nvarchar(20) NULL, LegacySerial int NULL, Notes nvarchar(1000) NULL;

IF OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SupplierPayments_Method'
               AND parent_object_id = OBJECT_ID(N'dbo.SupplierPayments') AND definition NOT LIKE N'%Prepaid%')
BEGIN
    ALTER TABLE dbo.SupplierPayments DROP CONSTRAINT CK_SupplierPayments_Method;
    ALTER TABLE dbo.SupplierPayments ADD CONSTRAINT CK_SupplierPayments_Method CHECK (Method IN (N'Cheque', N'Cash', N'Prepaid'));
END;

IF OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_SupplierPayments_Legacy' AND object_id = OBJECT_ID(N'dbo.SupplierPayments'))
    EXEC (N'CREATE UNIQUE INDEX UX_SupplierPayments_Legacy ON dbo.SupplierPayments (LegacySource, LegacySerial) WHERE LegacySource IS NOT NULL;');

IF OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.SupplierLedger', N'LegacySource') IS NULL
    ALTER TABLE dbo.SupplierLedger ADD LegacySource nvarchar(20) NULL, Notes nvarchar(1000) NULL;

IF OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SupplierLedger_Type'
               AND parent_object_id = OBJECT_ID(N'dbo.SupplierLedger') AND definition NOT LIKE N'%Adjustment%')
BEGIN
    ALTER TABLE dbo.SupplierLedger DROP CONSTRAINT CK_SupplierLedger_Type;
    ALTER TABLE dbo.SupplierLedger ADD CONSTRAINT CK_SupplierLedger_Type
        CHECK (EntryType IN (N'Invoice', N'InvoiceReversal', N'Payment', N'PaymentReversal', N'OpeningBalance', N'Adjustment'));
END;
