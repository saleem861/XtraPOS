-- Purchase invoices (phase 1 of «الفواتير والتجار»).
-- An invoice lives in the database of the device that entered it (normally the warehouse PC).
-- Approval posts stock through StockPostingService (SourceType Purchase) and sets one company cost per stock owner:
-- a weighted average of the current cost over the quantity of every branch (read from XtraPOS_Central) and the invoice cost.
-- Each line keeps the cost before and after approval, so unapproval can restore it.
-- The supplier ledger and the new costs reach XtraPOS_Central through PurchaseCentralOutbox, in order, with retry.
-- Adds tables and permissions only. Does not touch existing balances or movements. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PurchaseInvoices', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PurchaseInvoices
    (
        InvoiceID uniqueidentifier NOT NULL CONSTRAINT PK_PurchaseInvoices PRIMARY KEY,
        InvoiceNumber int IDENTITY(1, 1) NOT NULL,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        StationID uniqueidentifier NULL,
        DeviceID uniqueidentifier NULL,
        SupplierName nvarchar(200) NOT NULL,
        SupplierKey nvarchar(200) NOT NULL,
        SupplierInvoiceNumber nvarchar(100) NULL,
        PaymentMethod nvarchar(20) NOT NULL CONSTRAINT DF_PurchaseInvoices_PaymentMethod DEFAULT (N'Credit'),
        InvoiceDate date NOT NULL,
        Notes nvarchar(1000) NULL,
        Status nvarchar(20) NOT NULL CONSTRAINT DF_PurchaseInvoices_Status DEFAULT (N'Draft'),
        TotalCost decimal(19, 4) NOT NULL CONSTRAINT DF_PurchaseInvoices_TotalCost DEFAULT (0),
        LineCount int NOT NULL CONSTRAINT DF_PurchaseInvoices_LineCount DEFAULT (0),
        ApprovalRound int NOT NULL CONSTRAINT DF_PurchaseInvoices_ApprovalRound DEFAULT (0),
        CreatedByUserID uniqueidentifier NULL,
        CreatedByName nvarchar(200) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PurchaseInvoices_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByName nvarchar(200) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_PurchaseInvoices_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        ApprovedByName nvarchar(200) NULL,
        ApprovedAt datetime2(0) NULL,
        UnapprovedByName nvarchar(200) NULL,
        UnapprovedAt datetime2(0) NULL,
        CONSTRAINT UQ_PurchaseInvoices_Number UNIQUE (InvoiceNumber),
        CONSTRAINT CK_PurchaseInvoices_Status CHECK (Status IN (N'Draft', N'Approved')),
        CONSTRAINT CK_PurchaseInvoices_Payment CHECK (PaymentMethod IN (N'Cash', N'Credit', N'Cheque'))
    );
    CREATE INDEX IX_PurchaseInvoices_Date ON dbo.PurchaseInvoices (InvoiceDate DESC, InvoiceNumber DESC);
    CREATE INDEX IX_PurchaseInvoices_Supplier ON dbo.PurchaseInvoices (SupplierKey, InvoiceDate DESC);
END;

IF OBJECT_ID(N'dbo.PurchaseInvoiceLines', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PurchaseInvoiceLines
    (
        LineID uniqueidentifier NOT NULL CONSTRAINT PK_PurchaseInvoiceLines PRIMARY KEY,
        InvoiceID uniqueidentifier NOT NULL,
        LineNumber int NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        ItemNumber nvarchar(100) NOT NULL,
        ItemName nvarchar(500) NOT NULL,
        Quantity decimal(18, 4) NOT NULL,
        UnitCost decimal(19, 4) NOT NULL,
        LineTotal decimal(19, 4) NOT NULL,
        OwnerItemID uniqueidentifier NULL,
        OwnerQuantity decimal(18, 4) NULL,
        OwnerUnitCost decimal(19, 4) NULL,
        CostBefore decimal(19, 4) NULL,
        CostAfter decimal(19, 4) NULL,
        CompanyQuantityBefore decimal(18, 4) NULL,
        PostedLineID uniqueidentifier NULL,
        ReversalLineID uniqueidentifier NULL,
        CONSTRAINT FK_PurchaseInvoiceLines_Invoice FOREIGN KEY (InvoiceID) REFERENCES dbo.PurchaseInvoices (InvoiceID) ON DELETE CASCADE,
        CONSTRAINT CK_PurchaseInvoiceLines_Quantity CHECK (Quantity > 0),
        CONSTRAINT CK_PurchaseInvoiceLines_Cost CHECK (UnitCost >= 0)
    );
    CREATE INDEX IX_PurchaseInvoiceLines_Invoice ON dbo.PurchaseInvoiceLines (InvoiceID, LineNumber);
    CREATE INDEX IX_PurchaseInvoiceLines_Item ON dbo.PurchaseInvoiceLines (ItemID);
END;

-- One row per approval or unapproval, sent to XtraPOS_Central in CreatedAt order.
-- OutboxID is also the SupplierLedger EntryID on central, so a resend does nothing twice.
IF OBJECT_ID(N'dbo.PurchaseCentralOutbox', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PurchaseCentralOutbox
    (
        OutboxID uniqueidentifier NOT NULL CONSTRAINT PK_PurchaseCentralOutbox PRIMARY KEY,
        Sequence bigint IDENTITY(1, 1) NOT NULL,
        InvoiceID uniqueidentifier NOT NULL,
        Kind nvarchar(20) NOT NULL,
        Payload nvarchar(max) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PurchaseCentralOutbox_CreatedAt DEFAULT (SYSUTCDATETIME()),
        SentAt datetime2(0) NULL,
        Attempts int NOT NULL CONSTRAINT DF_PurchaseCentralOutbox_Attempts DEFAULT (0),
        LastError nvarchar(1000) NULL,
        CONSTRAINT CK_PurchaseCentralOutbox_Kind CHECK (Kind IN (N'Approve', N'Unapprove'))
    );
    CREATE INDEX IX_PurchaseCentralOutbox_Pending ON dbo.PurchaseCentralOutbox (SentAt, Sequence);
    CREATE INDEX IX_PurchaseCentralOutbox_Invoice ON dbo.PurchaseCentralOutbox (InvoiceID, Sequence);
END;

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'Purchases.Manage', N'الفواتير والتجار', N'Purchases', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'Purchases.Manage');

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission ON permission.PermissionCode = N'Purchases.Manage'
WHERE role.RoleCode IN (N'Admin', N'Supervisor')
  AND NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
