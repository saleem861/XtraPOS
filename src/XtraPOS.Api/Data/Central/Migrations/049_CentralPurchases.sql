-- Purchase invoices phase 1 on XtraPOS_Central.
-- SupplierLedger: one row per approval (+ invoice total) or unapproval (- invoice total) sent by a branch device.
-- EntryID is the branch PurchaseCentralOutbox row id, so a resend inserts nothing twice.
-- The supplier balance is the sum of Amount per SupplierKey (normalized name). Payments come in a later phase.
-- New table and permission only. Back up XtraPOS_Central before running. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SupplierLedger
    (
        EntryID uniqueidentifier NOT NULL CONSTRAINT PK_SupplierLedger PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        SupplierName nvarchar(200) NOT NULL,
        SupplierKey nvarchar(200) NOT NULL,
        EntryType nvarchar(20) NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        InvoiceID uniqueidentifier NULL,
        InvoiceNumber int NULL,
        SupplierInvoiceNumber nvarchar(100) NULL,
        PaymentMethod nvarchar(20) NULL,
        EntryDate date NOT NULL,
        CreatedByName nvarchar(200) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SupplierLedger_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_SupplierLedger_Type CHECK (EntryType IN (N'Invoice', N'InvoiceReversal'))
    );
    CREATE INDEX IX_SupplierLedger_Supplier ON dbo.SupplierLedger (BusinessID, SupplierKey, EntryDate, CreatedAt);
    CREATE INDEX IX_SupplierLedger_Invoice ON dbo.SupplierLedger (InvoiceID);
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
