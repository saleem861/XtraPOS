-- Supplier payments (phase 2 of purchase invoices) on XtraPOS_Central.
-- Banks: the company's list of banks for cheques. SupplierPayments: one row per cheque paid to a supplier.
-- SupplierPaymentAllocations: how much of a payment settles each invoice (partial, oldest first, editable on the screen).
-- A payment is never deleted. Reversal marks it Reversed and adds a counter entry to SupplierLedger with the user's name and reason.
-- SupplierLedger: new entry types Payment (negative), PaymentReversal (positive), OpeningBalance (signed), and a nullable PaymentID.
-- New permission Purchases.ReversePayment (Admin only by default). Paying uses Purchases.Manage.
-- New tables, one new column, one rebuilt CHECK and one permission. Back up XtraPOS_Central before running. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.Banks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Banks
    (
        BankID uniqueidentifier NOT NULL CONSTRAINT PK_Banks PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BankName nvarchar(100) NOT NULL,
        BankKey nvarchar(100) NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_Banks_IsActive DEFAULT (1),
        CreatedByName nvarchar(200) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_Banks_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE UNIQUE INDEX UX_Banks_Key ON dbo.Banks (BusinessID, BankKey);
END;

IF OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SupplierPayments
    (
        PaymentID uniqueidentifier NOT NULL CONSTRAINT PK_SupplierPayments PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        SupplierName nvarchar(200) NOT NULL,
        SupplierKey nvarchar(200) NOT NULL,
        Method nvarchar(20) NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        PaymentDate date NOT NULL,
        DueDate date NULL,
        BankID uniqueidentifier NULL,
        ChequeNumber nvarchar(30) NULL,
        ReceiverName nvarchar(200) NULL,
        Status nvarchar(20) NOT NULL CONSTRAINT DF_SupplierPayments_Status DEFAULT (N'Active'),
        CreatedByName nvarchar(200) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SupplierPayments_CreatedAt DEFAULT (SYSUTCDATETIME()),
        ReversedByName nvarchar(200) NULL,
        ReversedAt datetime2(0) NULL,
        ReverseReason nvarchar(500) NULL,
        ClientRequestID uniqueidentifier NOT NULL,
        CONSTRAINT CK_SupplierPayments_Method CHECK (Method IN (N'Cheque')),
        CONSTRAINT CK_SupplierPayments_Amount CHECK (Amount > 0),
        CONSTRAINT CK_SupplierPayments_Status CHECK (Status IN (N'Active', N'Reversed')),
        CONSTRAINT FK_SupplierPayments_Bank FOREIGN KEY (BankID) REFERENCES dbo.Banks (BankID)
    );
    CREATE INDEX IX_SupplierPayments_Supplier ON dbo.SupplierPayments (BusinessID, SupplierKey, PaymentDate, CreatedAt);
    CREATE UNIQUE INDEX UX_SupplierPayments_Request ON dbo.SupplierPayments (BusinessID, ClientRequestID);
    -- One live cheque per bank and number. A reversed cheque frees the number.
    CREATE UNIQUE INDEX UX_SupplierPayments_Cheque ON dbo.SupplierPayments (BusinessID, BankID, ChequeNumber)
        WHERE Status = N'Active' AND ChequeNumber IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.SupplierPaymentAllocations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SupplierPaymentAllocations
    (
        AllocationID uniqueidentifier NOT NULL CONSTRAINT PK_SupplierPaymentAllocations PRIMARY KEY,
        PaymentID uniqueidentifier NOT NULL,
        InvoiceID uniqueidentifier NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        CONSTRAINT CK_SupplierPaymentAllocations_Amount CHECK (Amount > 0),
        CONSTRAINT FK_SupplierPaymentAllocations_Payment FOREIGN KEY (PaymentID) REFERENCES dbo.SupplierPayments (PaymentID),
        CONSTRAINT UX_SupplierPaymentAllocations_Invoice UNIQUE (PaymentID, InvoiceID)
    );
    CREATE INDEX IX_SupplierPaymentAllocations_Invoice ON dbo.SupplierPaymentAllocations (InvoiceID);
END;

IF COL_LENGTH(N'dbo.SupplierLedger', N'PaymentID') IS NULL
BEGIN
    ALTER TABLE dbo.SupplierLedger ADD PaymentID uniqueidentifier NULL;
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_SupplierLedger_Payment' AND object_id = OBJECT_ID(N'dbo.SupplierLedger'))
BEGIN
    EXEC (N'CREATE INDEX IX_SupplierLedger_Payment ON dbo.SupplierLedger (PaymentID) WHERE PaymentID IS NOT NULL;');
END;

-- Rebuild the entry type CHECK only while it does not know the payment types yet.
IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_SupplierLedger_Type'
      AND parent_object_id = OBJECT_ID(N'dbo.SupplierLedger')
      AND definition NOT LIKE N'%PaymentReversal%')
BEGIN
    ALTER TABLE dbo.SupplierLedger DROP CONSTRAINT CK_SupplierLedger_Type;
    ALTER TABLE dbo.SupplierLedger ADD CONSTRAINT CK_SupplierLedger_Type
        CHECK (EntryType IN (N'Invoice', N'InvoiceReversal', N'Payment', N'PaymentReversal', N'OpeningBalance'));
END;

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'Purchases.ReversePayment', N'إلغاء دفعة تاجر', N'Purchases', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'Purchases.ReversePayment');

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission ON permission.PermissionCode = N'Purchases.ReversePayment'
WHERE role.RoleCode = N'Admin'
  AND NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
