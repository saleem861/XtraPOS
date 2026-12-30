-- المالك، 30 ديسمبر 2026: النظام سحابي دائماً على شكل جهاز تابع. مشترٍ جديد يتحقق برسالة واتساب من رقمه،
-- يختار عدد النقاط والأجهزة، ثم تجربة 7 أيام أو اشتراك 40 شيكل لكل جهاز في الشهر.
-- الحساب = رقم الهاتف. الترخيص نفسه في dbo.Licenses كباقي الشركات.
IF OBJECT_ID(N'dbo.CloudAccounts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CloudAccounts
    (
        AccountID uniqueidentifier NOT NULL CONSTRAINT PK_CloudAccounts PRIMARY KEY,
        Phone nvarchar(20) NOT NULL,
        PhoneE164 nvarchar(20) NOT NULL,
        ShopName nvarchar(150) NOT NULL,
        Status nvarchar(20) NOT NULL CONSTRAINT DF_CloudAccounts_Status DEFAULT (N'Creating'),
        CentralDatabase nvarchar(128) NOT NULL,
        CentralPasswordProtected nvarchar(max) NOT NULL,
        OwnerUserID uniqueidentifier NOT NULL,
        LicenseID uniqueidentifier NULL CONSTRAINT FK_CloudAccounts_Licenses REFERENCES dbo.Licenses (LicenseID),
        CompanyID uniqueidentifier NULL CONSTRAINT FK_CloudAccounts_Companies REFERENCES dbo.Companies (CompanyID),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_CloudAccounts_CreatedAt DEFAULT (SYSUTCDATETIME()),
        ReadyAt datetime2(0) NULL,
        CancelledAt datetime2(0) NULL,
        LastInboundAt datetime2(0) NULL,
        RemindedFor date NULL,
        CONSTRAINT CK_CloudAccounts_Status CHECK (Status IN (N'Creating', N'Ready')),
        CONSTRAINT CK_CloudAccounts_Ready CHECK (Status = N'Creating' OR (LicenseID IS NOT NULL AND CompanyID IS NOT NULL))
    );
    CREATE UNIQUE INDEX UX_CloudAccounts_Phone ON dbo.CloudAccounts (Phone);
    CREATE UNIQUE INDEX UX_CloudAccounts_Company ON dbo.CloudAccounts (CompanyID) WHERE CompanyID IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.CloudOrders', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CloudOrders
    (
        OrderID uniqueidentifier NOT NULL CONSTRAINT PK_CloudOrders PRIMARY KEY,
        OrderNumber int IDENTITY(1001, 1) NOT NULL,
        AccountID uniqueidentifier NOT NULL CONSTRAINT FK_CloudOrders_Accounts REFERENCES dbo.CloudAccounts (AccountID),
        -- Month: شهر كامل بكل الأجهزة. Add: أجهزة تُضاف لاشتراك يعمل، عن الأيام الباقية، ولا تمدد المدة.
        Kind nvarchar(10) NOT NULL CONSTRAINT DF_CloudOrders_Kind DEFAULT (N'Month'),
        Points int NOT NULL,
        Devices int NOT NULL,
        Amount decimal(10, 2) NOT NULL,
        Status nvarchar(20) NOT NULL CONSTRAINT DF_CloudOrders_Status DEFAULT (N'Waiting'),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_CloudOrders_CreatedAt DEFAULT (SYSUTCDATETIME()),
        ClosedAt datetime2(0) NULL,
        PaidUntil date NULL,
        ConfirmedByVendorUserID uniqueidentifier NULL,
        CONSTRAINT CK_CloudOrders_Status CHECK (Status IN (N'Waiting', N'Paid', N'Cancelled')),
        CONSTRAINT CK_CloudOrders_Kind CHECK (Kind IN (N'Month', N'Add')),
        CONSTRAINT CK_CloudOrders_Counts CHECK (Points > 0 AND Devices >= Points AND Amount > 0)
    );
    CREATE UNIQUE INDEX UX_CloudOrders_Number ON dbo.CloudOrders (OrderNumber);
    -- طلب مفتوح واحد لكل حساب: تكرار «اشتراك» لا يضاعف المبلغ.
    CREATE UNIQUE INDEX UX_CloudOrders_Waiting ON dbo.CloudOrders (AccountID) WHERE Status = N'Waiting';
END;

IF OBJECT_ID(N'dbo.CloudSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CloudSettings
    (
        SettingKey nvarchar(50) NOT NULL CONSTRAINT PK_CloudSettings PRIMARY KEY,
        SettingValue nvarchar(1000) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_CloudSettings_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );
END;
