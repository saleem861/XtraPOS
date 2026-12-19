-- أرقام الطلب العالمية (قرار المالك 19 ديسمبر 2026): متوسط الطلب اليومي على أيام التوفر، مخزون الأمان، نقطة إعادة الطلب، مدة التوريد.
--   * ItemReorderBranchStats: لكل فرع وصنف مالك مخزون، يُحسب مرة في اليوم من آخر 60 يوماً (أرشيف النظام القديم + حركات VellPOS).
--   * ItemReorderSettings: مدة التوريد لكل صنف مالك مخزون: تلقائية من فواتير الشراء، ويدوية يحفظها المستخدم ولا يغيّرها الحساب.
--   * ReorderStatsStatus: يوم آخر حساب، حتى لا يتكرر في اليوم نفسه من أكثر من فرع.
--   * ShortageRunItems / ShortageRunItemBranches: ما استُخدم في المعالجة (الأمان، في الطريق، مدة التوريد) ليُعاد الحساب بعد التصحيح.
-- إضافة فقط، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.ItemReorderBranchStats', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ItemReorderBranchStats
    (
        BranchID uniqueidentifier NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        WindowDays int NOT NULL,
        InStockDays int NOT NULL,
        SoldQuantity decimal(18, 4) NOT NULL,
        DailyDemand decimal(18, 6) NOT NULL,
        SalesStdDev decimal(18, 6) NOT NULL,
        MaxDailySold decimal(18, 4) NOT NULL,
        CappedDays int NOT NULL,
        SafetyStock decimal(18, 4) NOT NULL,
        ReorderPoint decimal(18, 4) NOT NULL,
        ComputedAt datetime2(0) NOT NULL,
        CONSTRAINT PK_ItemReorderBranchStats PRIMARY KEY (BranchID, ItemID)
    );
    CREATE INDEX IX_ItemReorderBranchStats_Item ON dbo.ItemReorderBranchStats (ItemID);
END;

IF OBJECT_ID(N'dbo.ItemReorderSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ItemReorderSettings
    (
        ItemID uniqueidentifier NOT NULL CONSTRAINT PK_ItemReorderSettings PRIMARY KEY,
        LeadTimeAutoDays decimal(9, 2) NULL,
        LeadTimeSource nvarchar(20) NULL,
        SupplierName nvarchar(200) NULL,
        Deliveries int NULL,
        LeadTimeManualDays decimal(9, 2) NULL,
        ManualUpdatedByName nvarchar(200) NULL,
        ManualUpdatedAt datetime2(0) NULL,
        ComputedAt datetime2(0) NULL
    );
END;

IF OBJECT_ID(N'dbo.ReorderStatsStatus', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ReorderStatsStatus
    (
        StatusID tinyint NOT NULL CONSTRAINT PK_ReorderStatsStatus PRIMARY KEY,
        LastComputedDate date NULL,
        LastComputedAt datetime2(0) NULL,
        ItemCount int NOT NULL CONSTRAINT DF_ReorderStatsStatus_ItemCount DEFAULT (0)
    );
END;

IF OBJECT_ID(N'dbo.ShortageRunItems', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.ShortageRunItems', N'SafetyStock') IS NULL ALTER TABLE dbo.ShortageRunItems ADD SafetyStock decimal(18, 4) NULL;
    IF COL_LENGTH(N'dbo.ShortageRunItems', N'OnOrderQuantity') IS NULL ALTER TABLE dbo.ShortageRunItems ADD OnOrderQuantity decimal(18, 4) NULL;
    IF COL_LENGTH(N'dbo.ShortageRunItems', N'LeadTimeDays') IS NULL ALTER TABLE dbo.ShortageRunItems ADD LeadTimeDays decimal(9, 2) NULL;
    IF COL_LENGTH(N'dbo.ShortageRunItems', N'ReorderPoint') IS NULL ALTER TABLE dbo.ShortageRunItems ADD ReorderPoint decimal(18, 4) NULL;
END;

IF OBJECT_ID(N'dbo.ShortageRunItemBranches', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.ShortageRunItemBranches', N'SalesStdDev') IS NULL ALTER TABLE dbo.ShortageRunItemBranches ADD SalesStdDev decimal(18, 6) NULL;
    IF COL_LENGTH(N'dbo.ShortageRunItemBranches', N'SafetyStock') IS NULL ALTER TABLE dbo.ShortageRunItemBranches ADD SafetyStock decimal(18, 4) NULL;
END;
