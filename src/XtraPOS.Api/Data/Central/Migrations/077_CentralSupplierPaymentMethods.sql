-- «دفع التجار»: نقدي / شيك / شيك خارجي (طلب المالك 17 ديسمبر 2026).
-- SupplierPayments: new method ExternalCheque (a cheque from outside, e.g. a customer's, passed to the supplier) besides
--   Cheque and Cash. New nullable columns: ExternalBankName and ChequeSource (external cheque), CashExpenseID (the drawer
--   expense row a cash payment wrote, «دفع تاجر»), CashTransferID (the incoming point transfer received for it),
--   StationID (point that paid cash).
-- ChequeBooks: the company's cheque books per bank (first and last cheque number). An own cheque must fall inside a book.
-- SupplierPaymentImages: one optional picture per payment (cheque photo), added at payment time or later from the ledger.
-- Additive: new tables, nullable columns, one rebuilt CHECK. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.SupplierPayments', N'ChequeSource') IS NULL
    ALTER TABLE dbo.SupplierPayments ADD
        ExternalBankName nvarchar(100) NULL,
        ChequeSource nvarchar(200) NULL,
        CashExpenseID uniqueidentifier NULL,
        CashTransferID uniqueidentifier NULL,
        StationID uniqueidentifier NULL;

IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_SupplierPayments_Method'
      AND parent_object_id = OBJECT_ID(N'dbo.SupplierPayments')
      AND definition NOT LIKE N'%ExternalCheque%')
    ALTER TABLE dbo.SupplierPayments DROP CONSTRAINT CK_SupplierPayments_Method;

IF OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SupplierPayments_Method' AND parent_object_id = OBJECT_ID(N'dbo.SupplierPayments'))
    ALTER TABLE dbo.SupplierPayments ADD CONSTRAINT CK_SupplierPayments_Method
        CHECK (Method IN (N'Cheque', N'Cash', N'Prepaid', N'ExternalCheque'));

IF OBJECT_ID(N'dbo.ChequeBooks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ChequeBooks
    (
        BookID uniqueidentifier NOT NULL CONSTRAINT PK_ChequeBooks PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BankID uniqueidentifier NOT NULL,
        FirstNumber bigint NOT NULL,
        LastNumber bigint NOT NULL,
        CreatedByName nvarchar(200) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_ChequeBooks_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_ChequeBooks_Range CHECK (FirstNumber > 0 AND LastNumber >= FirstNumber),
        CONSTRAINT FK_ChequeBooks_Bank FOREIGN KEY (BankID) REFERENCES dbo.Banks (BankID)
    );
    CREATE INDEX IX_ChequeBooks_Bank ON dbo.ChequeBooks (BusinessID, BankID, FirstNumber);
END;

IF OBJECT_ID(N'dbo.SupplierPaymentImages', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SupplierPaymentImages
    (
        PaymentID uniqueidentifier NOT NULL CONSTRAINT PK_SupplierPaymentImages PRIMARY KEY,
        ContentType nvarchar(50) NOT NULL,
        ImageData varbinary(max) NOT NULL,
        UpdatedByName nvarchar(200) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_SupplierPaymentImages_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_SupplierPaymentImages_Payment FOREIGN KEY (PaymentID) REFERENCES dbo.SupplierPayments (PaymentID)
    );
END;
