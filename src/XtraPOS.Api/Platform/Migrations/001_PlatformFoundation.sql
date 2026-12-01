-- XtraPOS platform database (vendor side), 1 December 2026.
-- Licenses the vendor sells, the companies that used them, their branches and devices, and an events log.
-- No company operating data lives here.

IF OBJECT_ID(N'dbo.VendorUsers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.VendorUsers
    (
        VendorUserID uniqueidentifier NOT NULL CONSTRAINT PK_VendorUsers PRIMARY KEY,
        Username nvarchar(100) NOT NULL,
        NormalizedUsername nvarchar(100) NOT NULL,
        PasswordHash nvarchar(500) NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_VendorUsers_IsActive DEFAULT (1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_VendorUsers_CreatedAt DEFAULT (SYSUTCDATETIME()),
        LastLoginAt datetime2(0) NULL
    );
    CREATE UNIQUE INDEX UX_VendorUsers_NormalizedUsername ON dbo.VendorUsers (NormalizedUsername);
END;

IF OBJECT_ID(N'dbo.Licenses', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Licenses
    (
        LicenseID uniqueidentifier NOT NULL CONSTRAINT PK_Licenses PRIMARY KEY,
        CodeHash varbinary(32) NOT NULL,
        CodeHint nvarchar(8) NOT NULL,
        CompanyName nvarchar(200) NOT NULL,
        Kind nvarchar(20) NOT NULL,
        MaxBranches int NOT NULL,
        MaxDevices int NOT NULL,
        ExpiresAt date NULL,
        Note nvarchar(500) NULL,
        CentralServer nvarchar(200) NULL,
        CentralPort int NULL,
        CentralDatabase nvarchar(128) NULL,
        CentralUser nvarchar(128) NULL,
        CentralPasswordProtected nvarchar(max) NULL,
        CreatedByVendorUserID uniqueidentifier NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_Licenses_CreatedAt DEFAULT (SYSUTCDATETIME()),
        ActivatedAt datetime2(0) NULL,
        SuspendedAt datetime2(0) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_Licenses_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_Licenses_Kind CHECK (Kind IN (N'Central', N'Standalone')),
        CONSTRAINT CK_Licenses_Limits CHECK (MaxBranches > 0 AND MaxDevices > 0),
        CONSTRAINT CK_Licenses_Central CHECK (Kind = N'Standalone'
            OR (CentralServer IS NOT NULL AND CentralDatabase IS NOT NULL AND CentralUser IS NOT NULL AND CentralPasswordProtected IS NOT NULL))
    );
    CREATE UNIQUE INDEX UX_Licenses_CodeHash ON dbo.Licenses (CodeHash);
END;

IF OBJECT_ID(N'dbo.Companies', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Companies
    (
        CompanyID uniqueidentifier NOT NULL CONSTRAINT PK_Companies PRIMARY KEY,
        LicenseID uniqueidentifier NOT NULL CONSTRAINT FK_Companies_Licenses REFERENCES dbo.Licenses (LicenseID),
        Name nvarchar(200) NOT NULL,
        DisplayName nvarchar(200) NULL,
        BusinessID uniqueidentifier NULL,
        JoinCodeProtected nvarchar(max) NULL,
        JoinCodeHash varbinary(32) NULL,
        JoinCodeVersion int NOT NULL CONSTRAINT DF_Companies_JoinCodeVersion DEFAULT (1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_Companies_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE UNIQUE INDEX UX_Companies_LicenseID ON dbo.Companies (LicenseID);
    CREATE UNIQUE INDEX UX_Companies_JoinCodeHash ON dbo.Companies (JoinCodeHash) WHERE JoinCodeHash IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.CompanyBranches', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CompanyBranches
    (
        CompanyID uniqueidentifier NOT NULL CONSTRAINT FK_CompanyBranches_Companies REFERENCES dbo.Companies (CompanyID),
        BranchID uniqueidentifier NOT NULL,
        Name nvarchar(200) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_CompanyBranches_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_CompanyBranches PRIMARY KEY (CompanyID, BranchID)
    );
END;

IF OBJECT_ID(N'dbo.CompanyDevices', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CompanyDevices
    (
        DeviceID uniqueidentifier NOT NULL CONSTRAINT PK_CompanyDevices PRIMARY KEY,
        CompanyID uniqueidentifier NOT NULL CONSTRAINT FK_CompanyDevices_Companies REFERENCES dbo.Companies (CompanyID),
        BranchID uniqueidentifier NOT NULL,
        Kind nvarchar(20) NOT NULL,
        PosNumber int NULL,
        Name nvarchar(150) NOT NULL,
        FingerprintHash varbinary(32) NULL,
        IsActive bit NOT NULL CONSTRAINT DF_CompanyDevices_IsActive DEFAULT (1),
        RegisteredAt datetime2(0) NOT NULL CONSTRAINT DF_CompanyDevices_RegisteredAt DEFAULT (SYSUTCDATETIME()),
        LastSeenAt datetime2(0) NULL,
        LastSeenIp nvarchar(64) NULL,
        DuplicateFlaggedAt datetime2(0) NULL,
        CONSTRAINT CK_CompanyDevices_Kind CHECK (Kind IN (N'Computer', N'Phone'))
    );
    CREATE INDEX IX_CompanyDevices_Company ON dbo.CompanyDevices (CompanyID) INCLUDE (IsActive);
END;

IF OBJECT_ID(N'dbo.LicenseEvents', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LicenseEvents
    (
        EventID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_LicenseEvents PRIMARY KEY,
        OccurredAt datetime2(0) NOT NULL CONSTRAINT DF_LicenseEvents_OccurredAt DEFAULT (SYSUTCDATETIME()),
        LicenseID uniqueidentifier NULL,
        CompanyID uniqueidentifier NULL,
        DeviceID uniqueidentifier NULL,
        EventType nvarchar(40) NOT NULL,
        Detail nvarchar(500) NULL,
        Address nvarchar(64) NULL
    );
    CREATE INDEX IX_LicenseEvents_OccurredAt ON dbo.LicenseEvents (OccurredAt DESC);
END;
