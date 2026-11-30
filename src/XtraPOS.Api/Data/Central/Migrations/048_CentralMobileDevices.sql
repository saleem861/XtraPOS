-- Owner note 21, 30 November 2026: a phone is a follower device of the central system.
-- It is registered on the central database directly (no branch database, no copy), with a new POS number
-- reserved in dbo.CentralPosRegistry and its own name. New table only. Back up the central database before publishing.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CentralMobileDevices
    (
        DeviceID uniqueidentifier NOT NULL CONSTRAINT PK_CentralMobileDevices PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        PosNumber int NOT NULL,
        DeviceName nvarchar(150) NOT NULL,
        Platform nvarchar(20) NOT NULL,
        DeviceTokenHash varbinary(32) NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_CentralMobileDevices_IsActive DEFAULT (1),
        RegisteredByUserID uniqueidentifier NOT NULL,
        RegisteredAt datetime2(0) NOT NULL CONSTRAINT DF_CentralMobileDevices_RegisteredAt DEFAULT (SYSUTCDATETIME()),
        LastSeenAt datetime2(0) NULL,
        CONSTRAINT FK_CentralMobileDevices_Branches FOREIGN KEY (BranchID) REFERENCES dbo.Branches (BranchID),
        CONSTRAINT CK_CentralMobileDevices_PosNumber CHECK (PosNumber > 0)
    );

    CREATE UNIQUE INDEX UX_CentralMobileDevices_PosNumber ON dbo.CentralMobileDevices (PosNumber);
    CREATE INDEX IX_CentralMobileDevices_Branch ON dbo.CentralMobileDevices (BranchID) INCLUDE (IsActive);
END;
