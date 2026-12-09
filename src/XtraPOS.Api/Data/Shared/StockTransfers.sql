-- Stock transfers between branches (9 Dec 2026). Quantity-only documents: no cost and no prices.
-- The documents live on central (the quantity authority). Each branch applies its own pending postings
-- (StockTransferPostings) through StockPostingService, and its relayed movement is recognised as an echo.
-- Same file on central (056) and branch (067); the tables stay empty on a branch database.
-- Safe to run again. Deletes nothing.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.StockTransfers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StockTransfers
    (
        TransferID uniqueidentifier NOT NULL CONSTRAINT PK_StockTransfers PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        TransferNumber int NOT NULL,
        FromBranchID uniqueidentifier NOT NULL,
        ToBranchID uniqueidentifier NOT NULL,
        Status nvarchar(20) NOT NULL CONSTRAINT DF_StockTransfers_Status DEFAULT (N'Draft'),
        RequiresReceipt bit NOT NULL CONSTRAINT DF_StockTransfers_RequiresReceipt DEFAULT (0),
        Notes nvarchar(1000) NULL,
        TotalQuantity decimal(18, 4) NOT NULL CONSTRAINT DF_StockTransfers_TotalQuantity DEFAULT (0),
        LineCount int NOT NULL CONSTRAINT DF_StockTransfers_LineCount DEFAULT (0),
        HasDifference bit NOT NULL CONSTRAINT DF_StockTransfers_HasDifference DEFAULT (0),
        SendRound int NOT NULL CONSTRAINT DF_StockTransfers_SendRound DEFAULT (0),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StockTransfers_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByUserID uniqueidentifier NULL,
        CreatedByName nvarchar(200) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_StockTransfers_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        SentAt datetime2(0) NULL,
        SentByUserID uniqueidentifier NULL,
        SentByName nvarchar(200) NULL,
        ReceivedAt datetime2(0) NULL,
        ReceivedByUserID uniqueidentifier NULL,
        ReceivedByName nvarchar(200) NULL,
        CONSTRAINT UQ_StockTransfers_Number UNIQUE (BusinessID, TransferNumber),
        CONSTRAINT CK_StockTransfers_Status CHECK (Status IN (N'Draft', N'InTransit', N'Received')),
        CONSTRAINT CK_StockTransfers_Branches CHECK (FromBranchID <> ToBranchID)
    );
    CREATE INDEX IX_StockTransfers_Created ON dbo.StockTransfers (BusinessID, CreatedAt DESC);
    CREATE INDEX IX_StockTransfers_To ON dbo.StockTransfers (ToBranchID, Status);
END;

IF OBJECT_ID(N'dbo.StockTransferLines', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StockTransferLines
    (
        LineID uniqueidentifier NOT NULL CONSTRAINT PK_StockTransferLines PRIMARY KEY,
        TransferID uniqueidentifier NOT NULL,
        LineNumber int NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        ItemNumber nvarchar(100) NOT NULL,
        ItemName nvarchar(500) NULL,
        Quantity decimal(18, 4) NOT NULL,
        OwnerItemID uniqueidentifier NOT NULL,
        OwnerFactor decimal(18, 6) NOT NULL CONSTRAINT DF_StockTransferLines_OwnerFactor DEFAULT (1),
        ReceivedQuantity decimal(18, 4) NULL,
        FromBefore decimal(18, 4) NULL,
        FromAfter decimal(18, 4) NULL,
        ToBefore decimal(18, 4) NULL,
        ToAfter decimal(18, 4) NULL,
        CONSTRAINT FK_StockTransferLines_Transfer FOREIGN KEY (TransferID) REFERENCES dbo.StockTransfers (TransferID),
        CONSTRAINT UQ_StockTransferLines_Item UNIQUE (TransferID, ItemID),
        CONSTRAINT CK_StockTransferLines_Quantity CHECK (Quantity > 0),
        CONSTRAINT CK_StockTransferLines_Received CHECK (ReceivedQuantity IS NULL OR ReceivedQuantity >= 0)
    );
END;

-- One row per stock change a branch must apply. PostingID = SourceLineID of the branch movement (idempotent),
-- and of the central BranchStockMovements row written when central applied it first.
IF OBJECT_ID(N'dbo.StockTransferPostings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StockTransferPostings
    (
        PostingID uniqueidentifier NOT NULL CONSTRAINT PK_StockTransferPostings PRIMARY KEY,
        TransferID uniqueidentifier NOT NULL,
        SendRound int NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        ItemNumber nvarchar(100) NOT NULL,
        SourceType nvarchar(40) NOT NULL,
        QuantityDelta decimal(18, 4) NOT NULL,
        Status nvarchar(20) NOT NULL CONSTRAINT DF_StockTransferPostings_Status DEFAULT (N'Pending'),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StockTransferPostings_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByUserID uniqueidentifier NULL,
        AppliedAt datetime2(0) NULL,
        Message nvarchar(500) NULL,
        CONSTRAINT FK_StockTransferPostings_Transfer FOREIGN KEY (TransferID) REFERENCES dbo.StockTransfers (TransferID),
        CONSTRAINT CK_StockTransferPostings_Status CHECK (Status IN (N'Pending', N'Applied', N'Failed'))
    );
    CREATE INDEX IX_StockTransferPostings_Pending ON dbo.StockTransferPostings (BranchID, Status, CreatedAt);
END;

-- Company-wide transfer setting: whether the destination must confirm receipt. Default: no confirmation.
IF OBJECT_ID(N'dbo.StockTransferSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StockTransferSettings
    (
        BusinessID uniqueidentifier NOT NULL CONSTRAINT PK_StockTransferSettings PRIMARY KEY,
        RequireReceipt bit NOT NULL CONSTRAINT DF_StockTransferSettings_RequireReceipt DEFAULT (0),
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_StockTransferSettings_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByName nvarchar(200) NULL
    );
END;

-- Permission: transfers between branches, granted to Admin and Supervisor.
IF OBJECT_ID(N'dbo.Permissions', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.RolePermissions', N'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
    SELECT NEWID(), N'Transfers.Manage', N'تحويل البضاعة بين الفروع', N'Inventory', 1, SYSUTCDATETIME()
    WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'Transfers.Manage');

    INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
    SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
    FROM dbo.Roles AS role
    INNER JOIN dbo.Permissions AS permission ON permission.PermissionCode = N'Transfers.Manage'
    WHERE role.RoleCode IN (N'Admin', N'Supervisor')
      AND NOT EXISTS (
        SELECT 1 FROM dbo.RolePermissions AS existing
        WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
END;
