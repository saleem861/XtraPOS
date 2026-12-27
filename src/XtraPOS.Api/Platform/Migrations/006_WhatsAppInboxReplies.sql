-- ردود المحل على رسائل واتساب (المالك 25 ديسمبر 2026): تُحفظ في الصندوق نفسه. Direction = In (واردة) أو Out (رد أرسلناه).
IF COL_LENGTH(N'dbo.WhatsAppInbox', N'Direction') IS NULL
    ALTER TABLE dbo.WhatsAppInbox ADD Direction nvarchar(3) NOT NULL CONSTRAINT DF_WhatsAppInbox_Direction DEFAULT (N'In');
IF COL_LENGTH(N'dbo.WhatsAppInbox', N'ToE164') IS NULL
    ALTER TABLE dbo.WhatsAppInbox ADD ToE164 nvarchar(20) NULL;
IF COL_LENGTH(N'dbo.WhatsAppInbox', N'SentByName') IS NULL
    ALTER TABLE dbo.WhatsAppInbox ADD SentByName nvarchar(120) NULL;
