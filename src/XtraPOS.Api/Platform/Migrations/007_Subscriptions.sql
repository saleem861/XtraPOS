-- بوابة الاشتراكات والدفع (المالك، 24 ديسمبر 2026): حسابات العملاء، الباقات، الطلبات، المدفوعات، المهام الخلفية،
-- موظفو المبيعات. كل الجداول جديدة؛ والمضاف إلى الجداول القائمة أعمدة اختيارية فقط، فالتراخيص الحالية كما هي.
-- المبالغ كلها أعداد صحيحة بأصغر وحدة (أغورة/سنت/قرش).

-- الرمز الصادر من البوابة ينتهي إن لم يُستعمل. NULL (كل التراخيص السابقة) = لا ينتهي.
IF COL_LENGTH(N'dbo.Licenses', N'CodeExpiresAt') IS NULL
    ALTER TABLE dbo.Licenses ADD CodeExpiresAt datetime2(0) NULL;
GO

IF COL_LENGTH(N'dbo.VendorUsers', N'Role') IS NULL
    ALTER TABLE dbo.VendorUsers ADD
        Role nvarchar(20) NOT NULL CONSTRAINT DF_VendorUsers_Role DEFAULT (N'Owner')
            CONSTRAINT CK_VendorUsers_Role CHECK (Role IN (N'Owner', N'Sales')),
        DisplayName nvarchar(150) NULL,
        CommissionBasisPoints int NOT NULL CONSTRAINT DF_VendorUsers_Commission DEFAULT (0)
            CONSTRAINT CK_VendorUsers_Commission CHECK (CommissionBasisPoints BETWEEN 0 AND 10000),
        SessionVersion int NOT NULL CONSTRAINT DF_VendorUsers_SessionVersion DEFAULT (1);
GO

CREATE TABLE dbo.VendorPasskeys
(
    CredentialID varbinary(255) NOT NULL CONSTRAINT PK_VendorPasskeys PRIMARY KEY,
    VendorUserID uniqueidentifier NOT NULL CONSTRAINT FK_VendorPasskeys_Users REFERENCES dbo.VendorUsers (VendorUserID),
    Name nvarchar(100) NOT NULL,
    PublicKeyX varbinary(32) NOT NULL,
    PublicKeyY varbinary(32) NOT NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_VendorPasskeys_CreatedAt DEFAULT (SYSUTCDATETIME()),
    LastUsedAt datetime2(0) NULL
);
CREATE INDEX IX_VendorPasskeys_User ON dbo.VendorPasskeys (VendorUserID);
GO

CREATE TABLE dbo.PortalAccounts
(
    AccountID uniqueidentifier NOT NULL CONSTRAINT PK_PortalAccounts PRIMARY KEY,
    Email nvarchar(254) NULL,
    NotifyChannel nvarchar(20) NOT NULL CONSTRAINT DF_PortalAccounts_Notify DEFAULT (N'WhatsApp')
        CONSTRAINT CK_PortalAccounts_Notify CHECK (NotifyChannel IN (N'WhatsApp', N'Sms', N'Email', N'None')),
    Language nchar(2) NOT NULL CONSTRAINT DF_PortalAccounts_Language DEFAULT (N'ar'),
    SalespersonID uniqueidentifier NULL,
    IsActive bit NOT NULL CONSTRAINT DF_PortalAccounts_IsActive DEFAULT (1),
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PortalAccounts_CreatedAt DEFAULT (SYSUTCDATETIME()),
    LastLoginAt datetime2(0) NULL
);
GO

-- وسيلة الدخول: مزوّد + معرّفه الثابت. لا دمج بتشابه البريد أو الاسم.
CREATE TABLE dbo.PortalIdentities
(
    IdentityID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PortalIdentities PRIMARY KEY,
    AccountID uniqueidentifier NOT NULL CONSTRAINT FK_PortalIdentities_Accounts REFERENCES dbo.PortalAccounts (AccountID),
    Provider nvarchar(20) NOT NULL CONSTRAINT CK_PortalIdentities_Provider CHECK (Provider IN (N'Phone', N'Google', N'Apple')),
    Subject nvarchar(255) COLLATE Latin1_General_BIN2 NOT NULL,
    Display nvarchar(254) NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PortalIdentities_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT UX_PortalIdentities_Subject UNIQUE (Provider, Subject),
    CONSTRAINT UX_PortalIdentities_Account UNIQUE (AccountID, Provider)
);
GO

CREATE TABLE dbo.PortalSessions
(
    TokenHash varbinary(32) NOT NULL CONSTRAINT PK_PortalSessions PRIMARY KEY,
    AccountID uniqueidentifier NOT NULL CONSTRAINT FK_PortalSessions_Accounts REFERENCES dbo.PortalAccounts (AccountID),
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PortalSessions_CreatedAt DEFAULT (SYSUTCDATETIME()),
    LastSeenAt datetime2(0) NOT NULL CONSTRAINT DF_PortalSessions_LastSeenAt DEFAULT (SYSUTCDATETIME()),
    ExpiresAt datetime2(0) NOT NULL,
    VerifiedAt datetime2(0) NOT NULL,
    Address nvarchar(64) NULL,
    UserAgent nvarchar(200) NULL
);
CREATE INDEX IX_PortalSessions_Account ON dbo.PortalSessions (AccountID);
GO

CREATE TABLE dbo.PortalPasskeys
(
    CredentialID varbinary(255) NOT NULL CONSTRAINT PK_PortalPasskeys PRIMARY KEY,
    AccountID uniqueidentifier NOT NULL CONSTRAINT FK_PortalPasskeys_Accounts REFERENCES dbo.PortalAccounts (AccountID),
    PublicKeyX varbinary(32) NOT NULL,
    PublicKeyY varbinary(32) NOT NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PortalPasskeys_CreatedAt DEFAULT (SYSUTCDATETIME()),
    LastUsedAt datetime2(0) NULL
);
CREATE INDEX IX_PortalPasskeys_Account ON dbo.PortalPasskeys (AccountID);
GO

-- طلب رمز تحقق. الرمز نفسه لا يُحفظ: عند المزود، أو بصمته فقط إن كان المزود لا يتحقق بنفسه.
CREATE TABLE dbo.PortalOtpChallenges
(
    ChallengeID uniqueidentifier NOT NULL CONSTRAINT PK_PortalOtpChallenges PRIMARY KEY,
    Purpose nvarchar(20) NOT NULL CONSTRAINT CK_PortalOtp_Purpose CHECK (Purpose IN (N'Login', N'StepUp', N'ChangePhone')),
    AccountID uniqueidentifier NULL,
    PhoneE164 nvarchar(20) NOT NULL,
    Channel nvarchar(20) NOT NULL,
    Provider nvarchar(30) NOT NULL,
    CodeHash nvarchar(200) NULL,
    Status nvarchar(20) NOT NULL CONSTRAINT CK_PortalOtp_Status CHECK (Status IN (N'Pending', N'Failed', N'Used', N'Replaced')),
    Attempts int NOT NULL CONSTRAINT DF_PortalOtp_Attempts DEFAULT (0),
    CreatedAt datetime2(3) NOT NULL,
    ExpiresAt datetime2(3) NOT NULL,
    Address nvarchar(64) NULL,
    DeviceKey nvarchar(64) NULL
);
CREATE INDEX IX_PortalOtp_Phone ON dbo.PortalOtpChallenges (PhoneE164, CreatedAt) INCLUDE (Attempts, Status);
CREATE INDEX IX_PortalOtp_Created ON dbo.PortalOtpChallenges (CreatedAt) INCLUDE (Address, DeviceKey);
GO

CREATE TABLE dbo.SubscriptionPlans
(
    PlanID uniqueidentifier NOT NULL CONSTRAINT PK_SubscriptionPlans PRIMARY KEY,
    NameAr nvarchar(100) NOT NULL,
    NameEn nvarchar(100) NOT NULL,
    Kind nvarchar(20) NOT NULL CONSTRAINT CK_SubscriptionPlans_Kind CHECK (Kind IN (N'Central', N'Standalone')),
    Months int NOT NULL CONSTRAINT CK_SubscriptionPlans_Months CHECK (Months BETWEEN 1 AND 60),
    Currency nchar(3) NOT NULL CONSTRAINT CK_SubscriptionPlans_Currency CHECK (Currency IN (N'ILS', N'USD', N'JOD')),
    PriceMinor bigint NOT NULL CONSTRAINT CK_SubscriptionPlans_Price CHECK (PriceMinor > 0),
    IncludedBranches int NOT NULL,
    IncludedDevices int NOT NULL,
    MaxBranches int NOT NULL,
    MaxDevices int NOT NULL,
    ExtraBranchMinor bigint NOT NULL CONSTRAINT CK_SubscriptionPlans_ExtraBranch CHECK (ExtraBranchMinor >= 0),
    ExtraDeviceMinor bigint NOT NULL CONSTRAINT CK_SubscriptionPlans_ExtraDevice CHECK (ExtraDeviceMinor >= 0),
    SetupMinor bigint NOT NULL CONSTRAINT CK_SubscriptionPlans_Setup CHECK (SetupMinor >= 0),
    FeaturesAr nvarchar(1000) NULL,
    FeaturesEn nvarchar(1000) NULL,
    IsActive bit NOT NULL,
    SortOrder int NOT NULL,
    UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_SubscriptionPlans_UpdatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_SubscriptionPlans_Limits CHECK (IncludedBranches >= 1 AND IncludedDevices >= 1
        AND MaxBranches >= IncludedBranches AND MaxDevices >= IncludedDevices AND MaxBranches <= 10000 AND MaxDevices <= 10000),
    CONSTRAINT CK_SubscriptionPlans_Standalone CHECK (Kind = N'Central' OR MaxBranches = 1)
);
GO

-- عرض: بلا رمز يُطبَّق تلقائياً ضمن مدته؛ وبرمز يكتبه العميل.
CREATE TABLE dbo.SubscriptionOffers
(
    OfferID uniqueidentifier NOT NULL CONSTRAINT PK_SubscriptionOffers PRIMARY KEY,
    Name nvarchar(100) NOT NULL,
    Code nvarchar(40) NULL,
    PlanID uniqueidentifier NULL CONSTRAINT FK_SubscriptionOffers_Plans REFERENCES dbo.SubscriptionPlans (PlanID),
    AppliesTo nvarchar(10) NOT NULL CONSTRAINT CK_SubscriptionOffers_Applies CHECK (AppliesTo IN (N'Any', N'New', N'Renewal')),
    DiscountBasisPoints int NOT NULL CONSTRAINT CK_SubscriptionOffers_Discount CHECK (DiscountBasisPoints BETWEEN 1 AND 9000),
    StartsAt datetime2(0) NOT NULL,
    EndsAt datetime2(0) NOT NULL,
    IsActive bit NOT NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SubscriptionOffers_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_SubscriptionOffers_Dates CHECK (EndsAt > StartsAt)
);
CREATE UNIQUE INDEX UX_SubscriptionOffers_Code ON dbo.SubscriptionOffers (Code) WHERE Code IS NOT NULL;
GO

-- الاشتراك يربط الحساب بترخيصه. المدة والحدود والحالة في الترخيص نفسه (لا نسخة ثانية منها).
CREATE TABLE dbo.Subscriptions
(
    SubscriptionID uniqueidentifier NOT NULL CONSTRAINT PK_Subscriptions PRIMARY KEY,
    AccountID uniqueidentifier NOT NULL CONSTRAINT FK_Subscriptions_Accounts REFERENCES dbo.PortalAccounts (AccountID),
    LicenseID uniqueidentifier NOT NULL CONSTRAINT FK_Subscriptions_Licenses REFERENCES dbo.Licenses (LicenseID),
    PlanID uniqueidentifier NULL,
    CodeProtected nvarchar(max) NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_Subscriptions_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT UX_Subscriptions_License UNIQUE (LicenseID)
);
CREATE INDEX IX_Subscriptions_Account ON dbo.Subscriptions (AccountID);
GO

CREATE TABLE dbo.SubscriptionOrders
(
    OrderID uniqueidentifier NOT NULL CONSTRAINT PK_SubscriptionOrders PRIMARY KEY,
    OrderNumber bigint IDENTITY(1001, 1) NOT NULL CONSTRAINT UX_SubscriptionOrders_Number UNIQUE,
    AccountID uniqueidentifier NOT NULL CONSTRAINT FK_SubscriptionOrders_Accounts REFERENCES dbo.PortalAccounts (AccountID),
    IdempotencyKey uniqueidentifier NOT NULL,
    OrderType nvarchar(10) NOT NULL CONSTRAINT CK_SubscriptionOrders_Type CHECK (OrderType IN (N'New', N'Renewal', N'Upgrade')),
    SubscriptionID uniqueidentifier NULL CONSTRAINT FK_SubscriptionOrders_Subscriptions REFERENCES dbo.Subscriptions (SubscriptionID),
    PlanID uniqueidentifier NOT NULL,
    PlanSnapshot nvarchar(max) NOT NULL,
    QuoteSnapshot nvarchar(max) NOT NULL,
    CompanyName nvarchar(200) NOT NULL,
    Kind nvarchar(20) NOT NULL,
    Branches int NOT NULL,
    Devices int NOT NULL,
    Months int NOT NULL,
    AmountMinor bigint NOT NULL CONSTRAINT CK_SubscriptionOrders_Amount CHECK (AmountMinor > 0),
    Currency nchar(3) NOT NULL,
    SalespersonID uniqueidentifier NULL,
    Status nvarchar(20) NOT NULL CONSTRAINT CK_SubscriptionOrders_Status CHECK (Status IN (N'AwaitingPayment', N'Paid', N'Fulfilled', N'Refunded')),
    FulfillmentError nvarchar(500) NULL,
    CentralDatabase nvarchar(128) NULL,
    CentralUser nvarchar(128) NULL,
    CentralPasswordProtected nvarchar(max) NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SubscriptionOrders_CreatedAt DEFAULT (SYSUTCDATETIME()),
    PaidAt datetime2(0) NULL,
    FulfilledAt datetime2(0) NULL,
    CONSTRAINT UX_SubscriptionOrders_Key UNIQUE (AccountID, IdempotencyKey)
);
CREATE INDEX IX_SubscriptionOrders_Status ON dbo.SubscriptionOrders (Status, CreatedAt);
CREATE INDEX IX_SubscriptionOrders_Sales ON dbo.SubscriptionOrders (SalespersonID) WHERE SalespersonID IS NOT NULL;
GO

CREATE TABLE dbo.SubscriptionPayments
(
    PaymentID uniqueidentifier NOT NULL CONSTRAINT PK_SubscriptionPayments PRIMARY KEY,
    OrderID uniqueidentifier NOT NULL CONSTRAINT FK_SubscriptionPayments_Orders REFERENCES dbo.SubscriptionOrders (OrderID),
    Provider nvarchar(20) NOT NULL,
    Reference nvarchar(60) COLLATE Latin1_General_BIN2 NOT NULL CONSTRAINT UX_SubscriptionPayments_Reference UNIQUE,
    ProviderTransactionID nvarchar(60) COLLATE Latin1_General_BIN2 NULL,
    AmountMinor bigint NOT NULL,
    Currency nchar(3) NOT NULL,
    Status nvarchar(20) NOT NULL CONSTRAINT CK_SubscriptionPayments_Status
        CHECK (Status IN (N'Created', N'Pending', N'Paid', N'Failed', N'Review', N'RefundPending', N'Refunded', N'Disputed')),
    CheckoutUrl nvarchar(1000) NULL,
    ProviderStatus nvarchar(200) NULL,
    ReviewReason nvarchar(300) NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SubscriptionPayments_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CheckedAt datetime2(0) NULL,
    NextCheckAt datetime2(0) NULL,
    PaidAt datetime2(0) NULL
);
-- معاملة واحدة عند المزود لا تُستعمل لطلبين.
CREATE UNIQUE INDEX UX_SubscriptionPayments_Transaction ON dbo.SubscriptionPayments (Provider, ProviderTransactionID) WHERE ProviderTransactionID IS NOT NULL;
CREATE INDEX IX_SubscriptionPayments_Order ON dbo.SubscriptionPayments (OrderID);
CREATE INDEX IX_SubscriptionPayments_Next ON dbo.SubscriptionPayments (NextCheckAt) WHERE NextCheckAt IS NOT NULL;
GO

-- صندوق إشعارات الدفع الواردة: يُحفظ الإشعار الموقّع قبل تأكيد استلامه، ويُعالَج في الخلفية. بصمته فريدة فلا يتكرر.
CREATE TABLE dbo.PaymentInbox
(
    PayloadHash varbinary(32) NOT NULL CONSTRAINT PK_PaymentInbox PRIMARY KEY,
    EventType nvarchar(60) NOT NULL,
    Reference nvarchar(100) NULL,
    Payload nvarchar(max) NOT NULL,
    ReceivedAt datetime2(0) NOT NULL CONSTRAINT DF_PaymentInbox_ReceivedAt DEFAULT (SYSUTCDATETIME()),
    Address nvarchar(64) NULL
);
GO

-- مهام خلفية (Transactional Outbox): تُكتب في معاملة العملية نفسها، وتُعاد حتى تنجح. JobKey يمنع تكرار المهمة.
CREATE TABLE dbo.PlatformJobs
(
    JobID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PlatformJobs PRIMARY KEY,
    Kind nvarchar(30) NOT NULL,
    JobKey nvarchar(150) NOT NULL CONSTRAINT UX_PlatformJobs_Key UNIQUE,
    Payload nvarchar(max) NOT NULL,
    Status nvarchar(10) NOT NULL CONSTRAINT DF_PlatformJobs_Status DEFAULT (N'Waiting')
        CONSTRAINT CK_PlatformJobs_Status CHECK (Status IN (N'Waiting', N'Done', N'Skipped', N'Dead')),
    Attempts int NOT NULL CONSTRAINT DF_PlatformJobs_Attempts DEFAULT (0),
    NextAttemptAt datetime2(3) NOT NULL CONSTRAINT DF_PlatformJobs_Next DEFAULT (SYSUTCDATETIME()),
    LastError nvarchar(500) NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PlatformJobs_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CompletedAt datetime2(0) NULL
);
CREATE INDEX IX_PlatformJobs_Next ON dbo.PlatformJobs (NextAttemptAt) WHERE Status = N'Waiting';
GO

-- السجل المالي: إضافة فقط.
CREATE TABLE dbo.FinancialLedger
(
    EntryID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_FinancialLedger PRIMARY KEY,
    OccurredAt datetime2(3) NOT NULL CONSTRAINT DF_FinancialLedger_OccurredAt DEFAULT (SYSUTCDATETIME()),
    EntryType nvarchar(40) NOT NULL,
    OrderID uniqueidentifier NULL,
    PaymentID uniqueidentifier NULL,
    AmountMinor bigint NULL,
    Currency nchar(3) NULL,
    Actor nvarchar(120) NOT NULL,
    Detail nvarchar(1000) NULL
);
CREATE INDEX IX_FinancialLedger_Order ON dbo.FinancialLedger (OrderID);
GO

CREATE TRIGGER dbo.TR_FinancialLedger_AppendOnly ON dbo.FinancialLedger INSTEAD OF UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51000, N'FinancialLedger is append-only.', 1;
END;
GO

-- كل تعديل يدوي حساس: من، متى، لماذا، قبل وبعد. إضافة فقط.
CREATE TABLE dbo.AdminAudit
(
    AuditID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AdminAudit PRIMARY KEY,
    OccurredAt datetime2(3) NOT NULL CONSTRAINT DF_AdminAudit_OccurredAt DEFAULT (SYSUTCDATETIME()),
    Actor nvarchar(120) NOT NULL,
    Action nvarchar(60) NOT NULL,
    TargetID nvarchar(100) NULL,
    Reason nvarchar(500) NULL,
    BeforeJson nvarchar(max) NULL,
    AfterJson nvarchar(max) NULL,
    Address nvarchar(64) NULL
);
GO

CREATE TRIGGER dbo.TR_AdminAudit_AppendOnly ON dbo.AdminAudit INSTEAD OF UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51000, N'AdminAudit is append-only.', 1;
END;
GO

-- تنبيهات الإدارة: مفتاح فريد فلا يتكرر التنبيه نفسه.
CREATE TABLE dbo.AdminAlerts
(
    AlertKey nvarchar(150) NOT NULL CONSTRAINT PK_AdminAlerts PRIMARY KEY,
    Message nvarchar(500) NOT NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_AdminAlerts_CreatedAt DEFAULT (SYSUTCDATETIME()),
    ResolvedAt datetime2(0) NULL
);
GO

CREATE TABLE dbo.PortalNotices
(
    NoticeID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PortalNotices PRIMARY KEY,
    AccountID uniqueidentifier NOT NULL CONSTRAINT FK_PortalNotices_Accounts REFERENCES dbo.PortalAccounts (AccountID),
    NoticeKey nvarchar(150) NOT NULL CONSTRAINT UX_PortalNotices_Key UNIQUE,
    Kind nvarchar(30) NOT NULL,
    CompanyName nvarchar(200) NULL,
    DueDate date NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PortalNotices_CreatedAt DEFAULT (SYSUTCDATETIME())
);
CREATE INDEX IX_PortalNotices_Account ON dbo.PortalNotices (AccountID, NoticeID DESC);
GO

-- رابط لمرة واحدة: ربط ترخيص قائم بحساب عميل، أو نقل ملكيته.
CREATE TABLE dbo.LicenseClaims
(
    TokenHash varbinary(32) NOT NULL CONSTRAINT PK_LicenseClaims PRIMARY KEY,
    LicenseID uniqueidentifier NOT NULL CONSTRAINT FK_LicenseClaims_Licenses REFERENCES dbo.Licenses (LicenseID),
    IssuedBy nvarchar(120) NOT NULL,
    FromAccountID uniqueidentifier NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_LicenseClaims_CreatedAt DEFAULT (SYSUTCDATETIME()),
    ExpiresAt datetime2(0) NOT NULL,
    UsedAt datetime2(0) NULL,
    UsedByAccountID uniqueidentifier NULL
);
GO

CREATE TABLE dbo.SalesLeads
(
    LeadID uniqueidentifier NOT NULL CONSTRAINT PK_SalesLeads PRIMARY KEY,
    SalespersonID uniqueidentifier NOT NULL CONSTRAINT FK_SalesLeads_Users REFERENCES dbo.VendorUsers (VendorUserID),
    CompanyName nvarchar(200) NOT NULL,
    Phone nvarchar(30) NULL,
    Note nvarchar(500) NULL,
    PlanID uniqueidentifier NULL,
    Branches int NULL,
    Devices int NULL,
    LinkHash varbinary(32) NULL,
    LinkExpiresAt datetime2(0) NULL,
    AccountID uniqueidentifier NULL,
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SalesLeads_CreatedAt DEFAULT (SYSUTCDATETIME())
);
CREATE INDEX IX_SalesLeads_User ON dbo.SalesLeads (SalespersonID, CreatedAt DESC);
CREATE UNIQUE INDEX UX_SalesLeads_Link ON dbo.SalesLeads (LinkHash) WHERE LinkHash IS NOT NULL;
GO

ALTER TABLE dbo.SubscriptionOrders ADD LeadID uniqueidentifier NULL;
GO

CREATE TABLE dbo.SalesCommissions
(
    OrderID uniqueidentifier NOT NULL CONSTRAINT PK_SalesCommissions PRIMARY KEY CONSTRAINT FK_SalesCommissions_Orders REFERENCES dbo.SubscriptionOrders (OrderID),
    SalespersonID uniqueidentifier NOT NULL CONSTRAINT FK_SalesCommissions_Users REFERENCES dbo.VendorUsers (VendorUserID),
    BasisPoints int NOT NULL,
    AmountMinor bigint NOT NULL,
    Currency nchar(3) NOT NULL,
    Status nvarchar(10) NOT NULL CONSTRAINT CK_SalesCommissions_Status CHECK (Status IN (N'Due', N'Paid', N'Reversed')),
    CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SalesCommissions_CreatedAt DEFAULT (SYSUTCDATETIME()),
    PaidAt datetime2(0) NULL
);
CREATE INDEX IX_SalesCommissions_User ON dbo.SalesCommissions (SalespersonID);
GO

CREATE TABLE dbo.PlatformSettings
(
    SettingKey nvarchar(60) NOT NULL CONSTRAINT PK_PlatformSettings PRIMARY KEY,
    SettingValue nvarchar(500) NOT NULL
);
INSERT INTO dbo.PlatformSettings (SettingKey, SettingValue) VALUES (N'RenewalNoticeDays', N'30,7,1');
GO

-- صلاحيات موظف المبيعات التي يحددها المالك. الأسعار والمدة والإصدار ليست منها إطلاقاً.
ALTER TABLE dbo.VendorUsers ADD SalesPermissions nvarchar(200) NOT NULL CONSTRAINT DF_VendorUsers_SalesPermissions DEFAULT (N'Leads,Customers,Commissions');
GO
