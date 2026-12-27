-- «سجل المهمات اليومية» (المالك 27 ديسمبر 2026): رفع ملف الإثبات على أجزاء صغيرة.
-- خادم الويب يرفض الطلب فوق 1 ميغابايت، والفيديو أكبر. الأجزاء تُجمع هنا ثم تُحذف عند اكتمال الملف.
-- على المركز (102) وقاعدة الفرع (098). إضافي وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.DailyTaskFileParts', N'U') IS NULL
    CREATE TABLE dbo.DailyTaskFileParts
    (
        FileID uniqueidentifier NOT NULL,
        PartIndex int NOT NULL,
        BusinessID uniqueidentifier NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        CreatedByID uniqueidentifier NOT NULL,
        Data varchar(max) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_DailyTaskFileParts_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_DailyTaskFileParts PRIMARY KEY (FileID, PartIndex)
    );
