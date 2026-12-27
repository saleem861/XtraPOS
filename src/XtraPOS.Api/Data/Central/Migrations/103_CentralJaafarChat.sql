-- «جعفر»: المساعد داخل البرنامج (قرار المالك 27 ديسمبر 2026). Central only. Additive. Safe to run again.
-- AiConversations / AiMessages: محادثات المدير كما تظهر على الشاشة (نص السؤال والجواب فقط).
-- AiMemories: ما طلب المدير من جعفر أن يتذكره؛ يراه ويمسحه من الشاشة.
-- AiSettings.MonthlyCapUsd: السقف الشهري بالدولار لكل استهلاك الذكاء الاصطناعي (من AiActivityLog.CostUsd).

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF COL_LENGTH(N'dbo.AiSettings', N'MonthlyCapUsd') IS NULL
    ALTER TABLE dbo.AiSettings ADD MonthlyCapUsd decimal(9, 2) NULL;

IF OBJECT_ID(N'dbo.AiConversations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiConversations
    (
        ConversationID uniqueidentifier NOT NULL CONSTRAINT PK_AiConversations PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        UserID uniqueidentifier NOT NULL,
        Title nvarchar(120) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiConversations_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiConversations_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_AiConversations_User ON dbo.AiConversations (UserID, BusinessID, UpdatedAt DESC) INCLUDE (Title);
END;

IF OBJECT_ID(N'dbo.AiMessages', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiMessages
    (
        MessageID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AiMessages PRIMARY KEY,
        ConversationID uniqueidentifier NOT NULL CONSTRAINT FK_AiMessages_Conversation REFERENCES dbo.AiConversations (ConversationID),
        Author nvarchar(10) NOT NULL CONSTRAINT CK_AiMessages_Author CHECK (Author IN (N'user', N'jaafar')),
        Body nvarchar(max) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiMessages_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_AiMessages_Conversation ON dbo.AiMessages (ConversationID, MessageID);
END;

IF OBJECT_ID(N'dbo.AiMemories', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiMemories
    (
        MemoryID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AiMemories PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        UserID uniqueidentifier NOT NULL,
        Body nvarchar(300) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiMemories_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_AiMemories_User ON dbo.AiMemories (UserID, BusinessID, MemoryID);
END;
