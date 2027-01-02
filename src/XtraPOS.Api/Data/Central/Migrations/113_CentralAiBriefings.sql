-- ما اتفق عليه المدير خارج البرنامج، يقرؤه «جعفر» (2 يناير 2027). Central only. Additive. Safe to run again.
-- AiBriefings: صف واحد لكل موضوع، والتحديث يستبدل نصه.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.AiBriefings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiBriefings
    (
        BriefingID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AiBriefings PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        Topic nvarchar(120) NOT NULL,
        Body nvarchar(max) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiBriefings_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT UQ_AiBriefings_Topic UNIQUE (BusinessID, Topic)
    );
END;
