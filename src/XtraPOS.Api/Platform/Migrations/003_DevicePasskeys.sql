-- Owner, 3 December 2026: fingerprint / face login on the follower phone (WebAuthn, platform authenticator).
-- One key per phone and user. Kept on the platform (not the company central), because the site resolves the
-- phone's company from the platform anyway. New table only.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.DevicePasskeys', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DevicePasskeys
    (
        CredentialID varbinary(255) NOT NULL CONSTRAINT PK_DevicePasskeys PRIMARY KEY,
        DeviceID uniqueidentifier NOT NULL,
        CompanyID uniqueidentifier NOT NULL,
        UserID uniqueidentifier NOT NULL,
        UserName nvarchar(100) NOT NULL,
        PublicKeyX varbinary(32) NOT NULL,
        PublicKeyY varbinary(32) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_DevicePasskeys_CreatedAt DEFAULT (SYSUTCDATETIME()),
        LastUsedAt datetime2(0) NULL
    );

    CREATE INDEX IX_DevicePasskeys_Device ON dbo.DevicePasskeys (DeviceID);
END;
