-- «طباعة الباركود» (المالك 30 ديسمبر 2026): سجل ما أُرسل إلى طابعة الملصقات: من، متى، كم ملصقاً، الورق والطابعة والحالة.
-- على المركز (110) للأجهزة التابعة وعلى قاعدة الفرع (102). جدول جديد واحد، وآمن للتكرار. لا علاقة له بالمخزون ولا بالأصناف.
--   LinesJson: [{"itemId","itemNumber","itemName","details","count"}]، لإعادة القائمة إلى الشاشة. السعر لا يُحفظ لأنه يُقرأ بسعر اليوم.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.LabelPrintJobs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LabelPrintJobs
    (
        JobID uniqueidentifier NOT NULL CONSTRAINT PK_LabelPrintJobs PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        DeviceID uniqueidentifier NOT NULL,
        UserID uniqueidentifier NOT NULL,
        UserName nvarchar(200) NOT NULL,
        Status nvarchar(20) NOT NULL,
        StatusNote nvarchar(300) NULL,
        PaperName nvarchar(100) NOT NULL,
        PrinterName nvarchar(260) NULL,
        LabelCount int NOT NULL,
        ItemCount int NOT NULL,
        LinesJson nvarchar(max) NOT NULL,
        CreatedAt datetime2(3) NOT NULL CONSTRAINT DF_LabelPrintJobs_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_LabelPrintJobs_Status CHECK (Status IN (N'Sent', N'Window', N'Failed')),
        CONSTRAINT CK_LabelPrintJobs_Count CHECK (LabelCount > 0 AND ItemCount > 0)
    );
    CREATE INDEX IX_LabelPrintJobs_Branch ON dbo.LabelPrintJobs (BusinessID, BranchID, CreatedAt DESC);
END;
