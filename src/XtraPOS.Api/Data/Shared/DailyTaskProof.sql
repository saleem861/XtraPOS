-- «سجل المهمات اليومية» المرحلة الثانية (المالك 26 ديسمبر 2026): الإثبات بالصور والفيديو، الاعتماد، الإعفاء، إعادة الإسناد، والمهمة الطارئة.
-- على المركز (100) وقاعدة الفرع (096). إضافي وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF COL_LENGTH(N'dbo.DailyTaskTemplates', N'Urgent') IS NULL
    -- مهمة طارئة أضافها المشرف: نموذج ليوم واحد لا يظهر بين النماذج.
    ALTER TABLE dbo.DailyTaskTemplates ADD Urgent bit NOT NULL CONSTRAINT DF_DailyTaskTemplates_Urgent DEFAULT (0);

IF COL_LENGTH(N'dbo.DailyTaskItems', N'Review') IS NULL
    ALTER TABLE dbo.DailyTaskItems ADD
        -- Waiting وApproved وReturned وRejected. NULL: لا اعتماد مطلوب.
        Review nvarchar(10) NULL,
        ReviewNote nvarchar(500) NULL,
        ReviewedByID uniqueidentifier NULL,
        ReviewedByName nvarchar(150) NULL,
        ReviewedAt datetime2(0) NULL,
        -- غيّرها المسؤول لهذا اليوم (موظف أو موعد)، فلا يعيدها النموذج كما كانت.
        Held bit NOT NULL CONSTRAINT DF_DailyTaskItems_Held DEFAULT (0),
        -- سُجلت بلا اتصال: FinishedAt بساعة الجهاز، وهذا وقت وصولها إلى الخادم.
        SentAt datetime2(0) NULL;

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_DailyTaskItems_Status' AND definition LIKE N'%Exempt%')
BEGIN
    IF OBJECT_ID(N'dbo.CK_DailyTaskItems_Status', N'C') IS NOT NULL ALTER TABLE dbo.DailyTaskItems DROP CONSTRAINT CK_DailyTaskItems_Status;
    ALTER TABLE dbo.DailyTaskItems ADD CONSTRAINT CK_DailyTaskItems_Status CHECK (Status IN (N'Pending', N'Draft', N'Done', N'Unable', N'Void', N'Exempt'));
END;

IF OBJECT_ID(N'dbo.DailyTaskFiles', N'U') IS NULL
BEGIN
    -- FileID معرّف الالتقاط من الجهاز: إعادة الرفع بعد انقطاع لا تضيف نسخة. لا يُستبدل ملف بعد رفعه، ومحتواه يُمحى بعد مدة الحفظ ويبقى أثره.
    CREATE TABLE dbo.DailyTaskFiles
    (
        FileID uniqueidentifier NOT NULL CONSTRAINT PK_DailyTaskFiles PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        ItemID uniqueidentifier NOT NULL CONSTRAINT FK_DailyTaskFiles_Item REFERENCES dbo.DailyTaskItems (ItemID),
        FieldKey nvarchar(40) NOT NULL,
        ContentType nvarchar(50) NOT NULL,
        Size int NOT NULL,
        Hash binary(32) NOT NULL,
        -- الملف نفسه مرفوع لمهمة أخرى من قبل: تنبيه للمراجع، لا حكم.
        Repeated bit NOT NULL,
        TakenAt datetime2(0) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_DailyTaskFiles_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL,
        Content varbinary(max) NULL,
        Thumb varbinary(max) NULL
    );

    CREATE INDEX IX_DailyTaskFiles_Item ON dbo.DailyTaskFiles (ItemID, CreatedAt);
    CREATE INDEX IX_DailyTaskFiles_Hash ON dbo.DailyTaskFiles (BusinessID, Hash);
END;
