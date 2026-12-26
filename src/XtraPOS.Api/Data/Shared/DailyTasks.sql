-- «سجل المهمات اليومية» (المالك 26 ديسمبر 2026): النماذج وإصداراتها، مهام كل يوم، وسجل الأحداث.
-- الإصدار لا يتغير بعد حفظه، فتعديل النموذج لا يمس نتائج سابقة. لا حذف: ما يُلغى يصير Void ويبقى سببه في السجل.
-- الأوقات UTC، وWorkDate يوم العمل بتوقيت المحل. على المركز (099) وعلى قاعدة الفرع (095): مع المركز تُستعمل جداوله وحدها،
-- والجهاز الواحد بلا مركز يستعمل قاعدته. جداول جديدة، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.DailyTaskSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DailyTaskSettings
    (
        BusinessID uniqueidentifier NOT NULL CONSTRAINT PK_DailyTaskSettings PRIMARY KEY,
        Settings nvarchar(max) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_DailyTaskSettings_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByID uniqueidentifier NOT NULL,
        UpdatedByName nvarchar(150) NOT NULL
    );
END;

IF OBJECT_ID(N'dbo.DailyTaskTemplates', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DailyTaskTemplates
    (
        TemplateID uniqueidentifier NOT NULL CONSTRAINT PK_DailyTaskTemplates PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        TemplateName nvarchar(120) NOT NULL,
        State nvarchar(10) NOT NULL CONSTRAINT DF_DailyTaskTemplates_State DEFAULT (N'Active'),
        LastVersion int NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_DailyTaskTemplates_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT CK_DailyTaskTemplates_State CHECK (State IN (N'Active', N'Stopped', N'Archived'))
    );

    CREATE INDEX IX_DailyTaskTemplates_Business ON dbo.DailyTaskTemplates (BusinessID, State);
END;

IF OBJECT_ID(N'dbo.DailyTaskVersions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DailyTaskVersions
    (
        VersionID uniqueidentifier NOT NULL CONSTRAINT PK_DailyTaskVersions PRIMARY KEY,
        TemplateID uniqueidentifier NOT NULL CONSTRAINT FK_DailyTaskVersions_Template REFERENCES dbo.DailyTaskTemplates (TemplateID),
        VersionNumber int NOT NULL,
        EffectiveFrom date NOT NULL,
        Definition nvarchar(max) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_DailyTaskVersions_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT UX_DailyTaskVersions UNIQUE (TemplateID, VersionNumber)
    );
END;

IF OBJECT_ID(N'dbo.DailyTaskItems', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DailyTaskItems
    (
        ItemID uniqueidentifier NOT NULL CONSTRAINT PK_DailyTaskItems PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        WorkDate date NOT NULL,
        TemplateID uniqueidentifier NOT NULL,
        VersionID uniqueidentifier NOT NULL CONSTRAINT FK_DailyTaskItems_Version REFERENCES dbo.DailyTaskVersions (VersionID),
        TaskKey uniqueidentifier NOT NULL,
        -- دقيقة الموعد من اليوم، حتى يستقل كل موعد من مواعيد المهمة المتكررة في اليوم نفسه. 0 لغيرها.
        Slot int NOT NULL,
        -- الموظف للمهمة الفردية، والفرع للمهمة الجماعية.
        OwnerID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NULL,
        EmployeeName nvarchar(150) NULL,
        BranchID uniqueidentifier NOT NULL,
        BranchName nvarchar(200) NOT NULL,
        Title nvarchar(150) NOT NULL,
        Priority tinyint NOT NULL,
        Weight decimal(9, 2) NOT NULL,
        SortOrder int NOT NULL,
        DueKind nvarchar(10) NOT NULL,
        OpensAt datetime2(0) NULL,
        DueAt datetime2(0) NULL,
        GraceMinutes int NOT NULL,
        Status nvarchar(10) NOT NULL CONSTRAINT DF_DailyTaskItems_Status DEFAULT (N'Pending'),
        FinishedAt datetime2(0) NULL,
        DoneByID uniqueidentifier NULL,
        DoneByName nvarchar(150) NULL,
        Late bit NOT NULL CONSTRAINT DF_DailyTaskItems_Late DEFAULT (0),
        Issue bit NOT NULL CONSTRAINT DF_DailyTaskItems_Issue DEFAULT (0),
        Reason nvarchar(500) NULL,
        FieldValues nvarchar(max) NULL,
        RecordVersion int NOT NULL CONSTRAINT DF_DailyTaskItems_RecordVersion DEFAULT (1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_DailyTaskItems_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_DailyTaskItems_Status CHECK (Status IN (N'Pending', N'Draft', N'Done', N'Unable', N'Void'))
    );

    -- المهمة نفسها لا تُنشأ مرتين مهما أُعيد التشغيل أو فُتح التطبيق من أجهزة معاً.
    CREATE UNIQUE INDEX UX_DailyTaskItems_Once ON dbo.DailyTaskItems (BusinessID, WorkDate, TemplateID, TaskKey, Slot, OwnerID);
END;

IF OBJECT_ID(N'dbo.DailyTaskEvents', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DailyTaskEvents
    (
        EventID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_DailyTaskEvents PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        ItemID uniqueidentifier NULL,
        TemplateID uniqueidentifier NULL,
        Action nvarchar(20) NOT NULL,
        ActorID uniqueidentifier NOT NULL,
        ActorName nvarchar(150) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_DailyTaskEvents_CreatedAt DEFAULT (SYSUTCDATETIME()),
        OldValues nvarchar(max) NULL,
        NewValues nvarchar(max) NULL,
        -- معرّف الضغطة: إعادة الإرسال بعد انقطاع لا تُسجَّل مرتين.
        RequestKey uniqueidentifier NULL
    );

    CREATE INDEX IX_DailyTaskEvents_Item ON dbo.DailyTaskEvents (ItemID, EventID) WHERE ItemID IS NOT NULL;
    CREATE UNIQUE INDEX UX_DailyTaskEvents_Request ON dbo.DailyTaskEvents (RequestKey) WHERE RequestKey IS NOT NULL;
END;
