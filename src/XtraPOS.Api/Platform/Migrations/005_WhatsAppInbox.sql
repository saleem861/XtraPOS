-- رسائل واتساب الواردة لرقم VellPOS (ما ليس كود تحقق): يقرؤها مدير المحل من بطاقة «رسائل واتساب».
IF OBJECT_ID(N'dbo.WhatsAppInbox', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WhatsAppInbox
    (
        InboxID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_WhatsAppInbox PRIMARY KEY,
        MetaMessageID nvarchar(200) NOT NULL,
        FromE164 nvarchar(20) NULL,
        SenderName nvarchar(120) NULL,
        MessageType nvarchar(30) NOT NULL,
        Body nvarchar(4000) NULL,
        SentAt datetime2(0) NULL,
        ReceivedAt datetime2(0) NOT NULL CONSTRAINT DF_WhatsAppInbox_ReceivedAt DEFAULT (SYSUTCDATETIME()),
        ReadAt datetime2(0) NULL,
        CONSTRAINT UQ_WhatsAppInbox_MetaMessageID UNIQUE (MetaMessageID)
    );
    CREATE INDEX IX_WhatsAppInbox_ReceivedAt ON dbo.WhatsAppInbox (ReceivedAt DESC);
END;
