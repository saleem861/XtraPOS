-- «العروض والحزم» (المالك 25 ديسمبر 2026): حزمة من صنف أو أكثر بسعر واحد، أو كمية من صنف بسعر (الثلاثة بعشرة).
-- على المركز (096) وعلى قاعدة الفرع (093). جدولان جديدان، وتوسيع مقاييس الأهداف على المركز. إضافي، وآمن للتكرار.
--   BundleOffers: التعريف. ComponentsJson: [{"quantity":1,"items":[{"itemId","itemNumber","itemName"}]}]؛ BranchesJson فارغ = كل الفروع.
--     يُضبط على المركز، وتسحبه قاعدة الفرع كل دقيقة، فيعمل العرض دون اتصال.
--   SaleOffers: ما طُبّق على كل بيعة (السالب مرتجع): العدد والقيمة والخصم والتكلفة، لقياس العرض والأهداف.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.BundleOffers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BundleOffers
    (
        OfferID uniqueidentifier NOT NULL CONSTRAINT PK_BundleOffers PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        OfferName nvarchar(150) NOT NULL,
        OfferPrice decimal(19, 4) NOT NULL,
        ComponentsJson nvarchar(max) NOT NULL,
        BranchesJson nvarchar(max) NULL,
        MaxPerSale int NULL,
        StartDate date NOT NULL,
        EndDate date NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_BundleOffers_IsActive DEFAULT (1),
        IsDeleted bit NOT NULL CONSTRAINT DF_BundleOffers_IsDeleted DEFAULT (0),
        CreatedAt datetime2(3) NOT NULL CONSTRAINT DF_BundleOffers_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByName nvarchar(200) NULL,
        UpdatedAt datetime2(3) NOT NULL CONSTRAINT DF_BundleOffers_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByName nvarchar(200) NULL,
        CONSTRAINT CK_BundleOffers_Price CHECK (OfferPrice > 0),
        CONSTRAINT CK_BundleOffers_Max CHECK (MaxPerSale IS NULL OR MaxPerSale > 0),
        CONSTRAINT CK_BundleOffers_Dates CHECK (EndDate >= StartDate)
    );
    CREATE INDEX IX_BundleOffers_Business ON dbo.BundleOffers (BusinessID, IsDeleted, IsActive, StartDate, EndDate);
END;

IF OBJECT_ID(N'dbo.SaleOffers', N'U') IS NULL AND OBJECT_ID(N'dbo.Sales', N'U') IS NOT NULL
BEGIN
    CREATE TABLE dbo.SaleOffers
    (
        SaleOfferID uniqueidentifier NOT NULL CONSTRAINT PK_SaleOffers PRIMARY KEY,
        SaleID uniqueidentifier NOT NULL,
        OfferID uniqueidentifier NOT NULL,
        OfferName nvarchar(150) NOT NULL,
        OfferPrice decimal(19, 4) NOT NULL,
        OfferCount int NOT NULL,
        RegularTotal decimal(19, 4) NOT NULL,
        DiscountTotal decimal(19, 4) NOT NULL,
        CostTotal decimal(19, 4) NULL,
        CONSTRAINT FK_SaleOffers_Sales FOREIGN KEY (SaleID) REFERENCES dbo.Sales (SaleID),
        CONSTRAINT CK_SaleOffers_Count CHECK (OfferCount <> 0)
    );
    CREATE INDEX IX_SaleOffers_Sale ON dbo.SaleOffers (SaleID);
    CREATE INDEX IX_SaleOffers_Offer ON dbo.SaleOffers (OfferID);
END;

-- «عدد العروض المبيوعة» في أهداف البائعين (المركز فقط): ItemID = العرض، أو فارغ لكل العروض.
IF OBJECT_ID(N'dbo.SalesTargets', N'U') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SalesTargets_Metric' AND parent_object_id = OBJECT_ID(N'dbo.SalesTargets'))
        ALTER TABLE dbo.SalesTargets DROP CONSTRAINT CK_SalesTargets_Metric;
    ALTER TABLE dbo.SalesTargets WITH CHECK ADD CONSTRAINT CK_SalesTargets_Metric CHECK
        (Metric IN (N'ItemQty', N'SalesTotal', N'MemberLink', N'MemberRegister', N'CustomerNotes', N'DrawerMatch', N'OfferCount'));
END;
