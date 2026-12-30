-- «تكلفة صنف» (المالك 30 ديسمبر 2026). Central only. Additive. Safe to run again.
-- نسخة للقراءة من فواتير الشراء المثبّتة في الأجهزة المستقلة (حاسوب المخزن): المركز كان يصله منها قيد التاجر فقط بلا أصنافها.
-- ليست PurchaseInvoices: لا تُثبَّت ولا تُعدَّل ولا تُحذف من هنا، والجهاز صاحبها يجعلها مطابقة لما عنده (PurchaseMirrorWorker).
-- SourceKey: هوية قاعدة الجهاز. SourceUpdatedAt: آخر تعديل للفاتورة فيها.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.BranchPurchaseInvoices', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BranchPurchaseInvoices
    (
        InvoiceID uniqueidentifier NOT NULL CONSTRAINT PK_BranchPurchaseInvoices PRIMARY KEY,
        SourceKey uniqueidentifier NOT NULL,
        SourceUpdatedAt datetime2(0) NOT NULL,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        InvoiceNumber int NOT NULL,
        SupplierName nvarchar(200) NOT NULL,
        SupplierInvoiceNumber nvarchar(100) NULL,
        PaymentMethod nvarchar(20) NOT NULL,
        InvoiceDate date NOT NULL,
        Notes nvarchar(1000) NULL,
        TotalCost decimal(19, 4) NOT NULL,
        CreatedByName nvarchar(200) NULL,
        CreatedAt datetime2(0) NOT NULL,
        ApprovedByName nvarchar(200) NULL,
        ApprovedAt datetime2(0) NULL,
        ReceivedAt datetime2(0) NOT NULL CONSTRAINT DF_BranchPurchaseInvoices_ReceivedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_BranchPurchaseInvoices_Source ON dbo.BranchPurchaseInvoices (SourceKey) INCLUDE (SourceUpdatedAt);
END;

IF OBJECT_ID(N'dbo.BranchPurchaseInvoiceLines', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BranchPurchaseInvoiceLines
    (
        LineID uniqueidentifier NOT NULL CONSTRAINT PK_BranchPurchaseInvoiceLines PRIMARY KEY,
        InvoiceID uniqueidentifier NOT NULL
            CONSTRAINT FK_BranchPurchaseInvoiceLines_Invoice REFERENCES dbo.BranchPurchaseInvoices (InvoiceID) ON DELETE CASCADE,
        LineNumber int NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        ItemNumber nvarchar(100) NOT NULL,
        ItemName nvarchar(500) NOT NULL,
        Quantity decimal(18, 4) NOT NULL,
        UnitCost decimal(19, 4) NOT NULL,
        LineTotal decimal(19, 4) NOT NULL
    );
    CREATE INDEX IX_BranchPurchaseInvoiceLines_Invoice ON dbo.BranchPurchaseInvoiceLines (InvoiceID, LineNumber);
    CREATE INDEX IX_BranchPurchaseInvoiceLines_Item ON dbo.BranchPurchaseInvoiceLines (ItemID);
END;
