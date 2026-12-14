-- أرشيف مبيعات النظام القديم (قرار المالك 14 ديسمبر 2026): فواتير وأسطر Shop1 و Shop2 و swstore كما هي.
-- جداول منفصلة عن مبيعات النظام الجديد: لا حركات مخزون، لا كميات، لا سرعات، ولا تدخل في شاشات البيع أو الصندوق أو التقارير الحالية.
-- الأوقات محلية (توقيت فلسطين) كما سجّلها النظام القديم، بخلاف مبيعات النظام الجديد المخزّنة UTC.
-- ضغط PAGE لتصغير الحجم (SQL Server Express حده 10 GB للقاعدة). إضافة فقط، وآمن للتكرار.
-- التعبئة بسكربتات database/central/legacy-sales/ (على دفعات، قابلة للإعادة).

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.LegacySalesInvoices', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LegacySalesInvoices
    (
        LegacyInvoiceID bigint IDENTITY(1, 1) NOT NULL,
        SourceDb nvarchar(20) NOT NULL,
        LegacyOrderID int NOT NULL,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        LegacyBranchNumber int NULL,
        LegacyPOSNumber int NULL,
        SaleDate date NULL,
        SaleTime time(0) NULL,
        SoldAtLocal datetime2(0) NULL,
        SaleDayHijri tinyint NULL,
        SaleMonthHijri tinyint NULL,
        SaleYearHijri smallint NULL,
        CashierUserID uniqueidentifier NULL,
        CashierEmployeeNumber nvarchar(50) NULL,
        CashierName nvarchar(100) NULL,
        CustomerID uniqueidentifier NULL,
        CustomerName nvarchar(300) NULL,
        CustomerPhone nvarchar(100) NULL,
        CustomerType nvarchar(100) NULL,
        PriceType nvarchar(100) NULL,
        PaymentMethod nvarchar(100) NULL,
        CurrencyName nvarchar(100) NULL,
        CurrencyRate decimal(18, 6) NULL,
        HeaderTotal decimal(19, 4) NULL,
        PaidAmount decimal(19, 4) NULL,
        ChangeAmount decimal(19, 4) NULL,
        CardLast4 nvarchar(4) NULL,
        CardHolderName nvarchar(200) NULL,
        IsOrderToBranchConfirmed bit NULL,
        HasLegacyHeader bit NOT NULL,
        LineCount int NOT NULL,
        ReturnLineCount int NOT NULL,
        ItemsTotal decimal(19, 4) NOT NULL,
        CostTotal decimal(19, 4) NOT NULL,
        ProfitTotal decimal(19, 4) NOT NULL,
        Comments nvarchar(1000) NULL,
        ImportedAt datetime2(0) NOT NULL CONSTRAINT DF_LegacySalesInvoices_ImportedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_LegacySalesInvoices PRIMARY KEY CLUSTERED (LegacyInvoiceID) WITH (DATA_COMPRESSION = PAGE),
        CONSTRAINT UQ_LegacySalesInvoices_Source UNIQUE (SourceDb, LegacyOrderID) WITH (DATA_COMPRESSION = PAGE)
    );

    CREATE INDEX IX_LegacySalesInvoices_Branch_Date
        ON dbo.LegacySalesInvoices (BranchID, SaleDate)
        INCLUDE (ItemsTotal, CostTotal, ProfitTotal, LineCount, CustomerID, CashierUserID)
        WITH (DATA_COMPRESSION = PAGE);

    CREATE INDEX IX_LegacySalesInvoices_Customer
        ON dbo.LegacySalesInvoices (CustomerID, SaleDate)
        INCLUDE (BranchID, ItemsTotal, ProfitTotal)
        WHERE CustomerID IS NOT NULL
        WITH (DATA_COMPRESSION = PAGE);
END;

IF OBJECT_ID(N'dbo.LegacySalesLines', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LegacySalesLines
    (
        LegacyLineID bigint IDENTITY(1, 1) NOT NULL,
        LegacyInvoiceID bigint NOT NULL,
        SourceDb nvarchar(20) NOT NULL,
        LegacySalesSerial int NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        SaleDate date NULL,
        SaleTime time(0) NULL,
        ItemID uniqueidentifier NULL,
        ItemNumber nvarchar(200) NULL,
        ItemName nvarchar(500) NULL,
        Quantity decimal(18, 4) NOT NULL,
        OriginalPrice decimal(19, 4) NULL,
        CustomerPrice decimal(19, 4) NULL,
        UnitPrice decimal(19, 4) NULL,
        LineTotal decimal(19, 4) NOT NULL,
        UnitCost decimal(19, 4) NULL,
        LineCost decimal(19, 4) NOT NULL,
        LineProfit decimal(19, 4) NOT NULL,
        IsModified bit NULL,
        CountOfInternalUnits int NULL,
        InternalUnitItemNumber nvarchar(200) NULL,
        InternalUnitItemName nvarchar(500) NULL,
        QuantityBeforeSale float NULL,
        QuantityAfterSale float NULL,
        ParentItemNumber nvarchar(100) NULL,
        InPackageItems nvarchar(1000) NULL,
        InPackageQuantities nvarchar(1000) NULL,
        TotalInPackageQuantity float NULL,
        WeightInPackage float NULL,
        ProductType nvarchar(100) NULL,
        Variations nvarchar(1000) NULL,
        VariationLabels nvarchar(1000) NULL,
        Comments nvarchar(1000) NULL,
        CONSTRAINT PK_LegacySalesLines PRIMARY KEY CLUSTERED (LegacyInvoiceID, LegacyLineID) WITH (DATA_COMPRESSION = PAGE),
        CONSTRAINT UQ_LegacySalesLines_Source UNIQUE (SourceDb, LegacySalesSerial) WITH (DATA_COMPRESSION = PAGE),
        CONSTRAINT FK_LegacySalesLines_Invoice FOREIGN KEY (LegacyInvoiceID) REFERENCES dbo.LegacySalesInvoices (LegacyInvoiceID)
    );

    CREATE INDEX IX_LegacySalesLines_Item_Date
        ON dbo.LegacySalesLines (ItemID, SaleDate)
        INCLUDE (BranchID, Quantity, LineTotal, LineCost, LineProfit)
        WHERE ItemID IS NOT NULL
        WITH (DATA_COMPRESSION = PAGE);

    CREATE INDEX IX_LegacySalesLines_Branch_Date
        ON dbo.LegacySalesLines (BranchID, SaleDate)
        INCLUDE (ItemNumber, Quantity, LineTotal, LineCost, LineProfit)
        WITH (DATA_COMPRESSION = PAGE);
END;


-- للعدادات في شاشة البيع (نمو المبيعات مقارنة بالسنوات السابقة): رأس كل فاتورة قديمة بتاريخها المحلي ومجموعها.
EXEC (N'CREATE OR ALTER VIEW dbo.LegacySalesForGrowth
AS
SELECT invoice.BranchID, invoice.SaleDate, invoice.SaleTime, invoice.ItemsTotal AS Total,
       invoice.SaleMonthHijri, invoice.SaleYearHijri
FROM dbo.LegacySalesInvoices AS invoice
WHERE invoice.SaleDate IS NOT NULL;');
