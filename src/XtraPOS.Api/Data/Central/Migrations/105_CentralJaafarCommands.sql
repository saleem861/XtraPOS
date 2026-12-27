-- أوامر «جعفر» (قرار المالك 27 ديسمبر 2026). Central only. Additive. Safe to run again.
-- كل أمر بطاقة «قبل وبعد» تنتظر موافقة المدير. السجل يبقى حتى لو حُذفت المحادثة، فلا مفتاح أجنبي إليها.
-- OrderData: الأمر كما يُنفَّذ (JSON). CardData: ما يظهر في البطاقة. BeforeState: ما كانت عليه القيم عند الاقتراح
--   (إن تغيّرت قبل الموافقة توقف التنفيذ). UndoData: ما يلزم للتراجع بعد التنفيذ.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.AiCommands', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiCommands
    (
        CommandID uniqueidentifier NOT NULL CONSTRAINT PK_AiCommands PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        UserID uniqueidentifier NOT NULL,
        ConversationID uniqueidentifier NOT NULL,
        MessageID bigint NULL,
        Kind nvarchar(20) NOT NULL,
        TargetKey nvarchar(400) NOT NULL,
        Title nvarchar(300) NOT NULL,
        OrderData nvarchar(max) NOT NULL,
        CardData nvarchar(max) NOT NULL,
        BeforeState nvarchar(400) NOT NULL,
        UndoData nvarchar(max) NULL,
        NeedsProof bit NOT NULL,
        Status nvarchar(20) NOT NULL CONSTRAINT DF_AiCommands_Status DEFAULT (N'Pending'),
        ResultText nvarchar(500) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiCommands_CreatedAt DEFAULT (SYSUTCDATETIME()),
        DecidedAt datetime2(0) NULL,
        UndoneAt datetime2(0) NULL,
        CONSTRAINT CK_AiCommands_Status CHECK (Status IN (N'Pending', N'Running', N'Done', N'Failed', N'Cancelled', N'Undoing', N'Undone'))
    );
    CREATE INDEX IX_AiCommands_User ON dbo.AiCommands (UserID, BusinessID, CreatedAt DESC);
    CREATE INDEX IX_AiCommands_Conversation ON dbo.AiCommands (ConversationID, Status);
END;
