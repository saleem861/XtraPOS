-- «المساعد الذكي» (AI) — central only.
-- AiSettings: one row per business. ApiKey is the Claude API key the system admin sets once from the AI screen
--   (read by the API at request time, never sent back to devices or browsers; only its last 4 characters are shown).
-- AiActivityLog: every AI call (analyze / answer / proposed write / confirmed write / cancelled write) with the user,
--   the question, the SQL, tokens and estimated cost in US dollars.
-- Additive only. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.AiSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiSettings
    (
        BusinessID uniqueidentifier NOT NULL CONSTRAINT PK_AiSettings PRIMARY KEY,
        ApiKey nvarchar(400) NULL,
        Model nvarchar(100) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiSettings_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByUserID uniqueidentifier NULL
    );
END;

IF OBJECT_ID(N'dbo.AiActivityLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiActivityLog
    (
        ActivityID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AiActivityLog PRIMARY KEY,
        BusinessID uniqueidentifier NULL,
        UserID uniqueidentifier NULL,
        UserName nvarchar(150) NULL,
        Kind nvarchar(30) NOT NULL,
        Question nvarchar(max) NULL,
        Detail nvarchar(max) NULL,
        SqlText nvarchar(max) NULL,
        AffectedRows int NULL,
        InputTokens int NOT NULL CONSTRAINT DF_AiActivityLog_In DEFAULT (0),
        OutputTokens int NOT NULL CONSTRAINT DF_AiActivityLog_Out DEFAULT (0),
        CostUsd decimal(19, 6) NOT NULL CONSTRAINT DF_AiActivityLog_Cost DEFAULT (0),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiActivityLog_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AiActivityLog_Created' AND object_id = OBJECT_ID(N'dbo.AiActivityLog'))
    CREATE INDEX IX_AiActivityLog_Created ON dbo.AiActivityLog (CreatedAt) INCLUDE (BusinessID, UserID, Kind);
