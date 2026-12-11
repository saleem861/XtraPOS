-- Cash transfers between POS points (تحويل/استقبال المال من شاشة الجرار).
-- The same objects exist on every branch database and on XtraPOS_Central (branch 069, central 058).
-- New tables, one permission and its grants only. Safe to run again. Back up central first.
--
-- No foreign keys to branches, stations, devices or users on purpose: the other side of a transfer
-- usually does not exist in the local branch database, and the central relay must never stop on FK 547.
-- Names are stored with each transfer so every database can show it on its own.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashTransfers
    (
        TransferID uniqueidentifier NOT NULL CONSTRAINT PK_CashTransfers PRIMARY KEY,
        ReferenceNumber nvarchar(40) NOT NULL,
        BusinessID uniqueidentifier NOT NULL,
        Kind nvarchar(10) NOT NULL,
        ReturnOfTransferID uniqueidentifier NULL,
        Amount decimal(19, 4) NOT NULL,
        Note nvarchar(300) NULL,
        FromBranchID uniqueidentifier NOT NULL,
        FromBranchName nvarchar(200) NOT NULL,
        FromStationID uniqueidentifier NOT NULL,
        FromStationNumber int NOT NULL,
        FromStationName nvarchar(100) NOT NULL,
        FromDeviceID uniqueidentifier NOT NULL,
        FromCashSessionID uniqueidentifier NULL,
        SentByUserID uniqueidentifier NOT NULL,
        SentByName nvarchar(150) NOT NULL,
        SentAt datetime2(0) NOT NULL,
        ToBranchID uniqueidentifier NOT NULL,
        ToBranchName nvarchar(200) NOT NULL,
        ToStationID uniqueidentifier NOT NULL,
        ToStationNumber int NOT NULL,
        ToStationName nvarchar(100) NOT NULL,
        Status nvarchar(12) NOT NULL,
        ReceivedByUserID uniqueidentifier NULL,
        ReceivedByName nvarchar(150) NULL,
        ReceivedDeviceID uniqueidentifier NULL,
        ReceiverCashSessionID uniqueidentifier NULL,
        ReceivedAt datetime2(0) NULL,
        RejectReason nvarchar(300) NULL,
        RelayedAt datetime2(0) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_CashTransfers_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_CashTransfers_Amount CHECK (Amount > 0),
        CONSTRAINT CK_CashTransfers_Kind CHECK (Kind IN (N'Transfer', N'Return')),
        CONSTRAINT CK_CashTransfers_Status CHECK (Status IN (N'Pending', N'Accepted', N'Rejected')),
        CONSTRAINT CK_CashTransfers_Return CHECK
        (
            (Kind = N'Transfer' AND ReturnOfTransferID IS NULL AND FromCashSessionID IS NOT NULL)
            OR (Kind = N'Return' AND ReturnOfTransferID IS NOT NULL AND FromCashSessionID IS NULL)
        ),
        CONSTRAINT CK_CashTransfers_NotSelf CHECK (FromStationID <> ToStationID),
        CONSTRAINT CK_CashTransfers_Receipt CHECK
        (
            (Status = N'Pending' AND ReceivedAt IS NULL AND ReceiverCashSessionID IS NULL)
            OR (Status = N'Accepted' AND ReceivedAt IS NOT NULL AND ReceiverCashSessionID IS NOT NULL AND ReceivedByUserID IS NOT NULL)
            OR (Status = N'Rejected' AND ReceivedAt IS NOT NULL AND ReceiverCashSessionID IS NULL AND ReceivedByUserID IS NOT NULL
                AND RejectReason IS NOT NULL AND LEN(RejectReason) > 0 AND Kind = N'Transfer')
        )
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CashTransfers_ReturnOf' AND object_id = OBJECT_ID(N'dbo.CashTransfers'))
    CREATE UNIQUE INDEX UX_CashTransfers_ReturnOf ON dbo.CashTransfers (ReturnOfTransferID) WHERE ReturnOfTransferID IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashTransfers_To' AND object_id = OBJECT_ID(N'dbo.CashTransfers'))
    CREATE INDEX IX_CashTransfers_To ON dbo.CashTransfers (ToBranchID, Status, SentAt);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashTransfers_From' AND object_id = OBJECT_ID(N'dbo.CashTransfers'))
    CREATE INDEX IX_CashTransfers_From ON dbo.CashTransfers (FromBranchID, Status, SentAt);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashTransfers_FromSession' AND object_id = OBJECT_ID(N'dbo.CashTransfers'))
    CREATE INDEX IX_CashTransfers_FromSession ON dbo.CashTransfers (FromCashSessionID) INCLUDE (Amount) WHERE FromCashSessionID IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashTransfers_ReceiverSession' AND object_id = OBJECT_ID(N'dbo.CashTransfers'))
    CREATE INDEX IX_CashTransfers_ReceiverSession ON dbo.CashTransfers (ReceiverCashSessionID) INCLUDE (Amount) WHERE ReceiverCashSessionID IS NOT NULL;

IF OBJECT_ID(N'dbo.CashTransferEvents', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashTransferEvents
    (
        EventID uniqueidentifier NOT NULL CONSTRAINT PK_CashTransferEvents PRIMARY KEY,
        TransferID uniqueidentifier NOT NULL,
        EventType nvarchar(12) NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        StationID uniqueidentifier NOT NULL,
        DeviceID uniqueidentifier NOT NULL,
        UserID uniqueidentifier NOT NULL,
        UserName nvarchar(150) NOT NULL,
        Note nvarchar(300) NULL,
        OccurredAt datetime2(0) NOT NULL,
        RelayedAt datetime2(0) NULL,
        CONSTRAINT FK_CashTransferEvents_Transfers FOREIGN KEY (TransferID) REFERENCES dbo.CashTransfers (TransferID),
        CONSTRAINT CK_CashTransferEvents_Type CHECK (EventType IN (N'Sent', N'Accepted', N'Rejected', N'ReturnSent'))
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashTransferEvents_Transfer' AND object_id = OBJECT_ID(N'dbo.CashTransferEvents'))
    CREATE INDEX IX_CashTransferEvents_Transfer ON dbo.CashTransferEvents (TransferID, OccurredAt);

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'CashDrawer.Transfer', N'تحويل واستقبال المال', N'CashDrawer', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'CashDrawer.Transfer');

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission ON permission.PermissionCode = N'CashDrawer.Transfer'
WHERE role.RoleCode IN (N'Admin', N'Supervisor', N'User')
  AND NOT EXISTS (
      SELECT 1 FROM dbo.RolePermissions AS existing
      WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
