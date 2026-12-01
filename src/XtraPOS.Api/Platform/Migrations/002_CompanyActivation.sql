-- المسار 2 (1 ديسمبر 2026): مفتاح الشركة (يُعطى لحاسوب الشركة عند التفعيل ويُحفظ مُجزّأً هنا)،
-- ومن أين فُعّل الترخيص.
IF COL_LENGTH(N'dbo.Companies', N'CompanyKeyHash') IS NULL
    ALTER TABLE dbo.Companies ADD CompanyKeyHash varbinary(32) NULL;
GO

IF COL_LENGTH(N'dbo.Companies', N'ActivatedByDeviceID') IS NULL
    ALTER TABLE dbo.Companies ADD ActivatedByDeviceID uniqueidentifier NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Companies_CompanyKeyHash' AND object_id = OBJECT_ID(N'dbo.Companies'))
    CREATE UNIQUE INDEX UX_Companies_CompanyKeyHash ON dbo.Companies (CompanyKeyHash) WHERE CompanyKeyHash IS NOT NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Companies_BusinessID' AND object_id = OBJECT_ID(N'dbo.Companies'))
    CREATE UNIQUE INDEX UX_Companies_BusinessID ON dbo.Companies (BusinessID) WHERE BusinessID IS NOT NULL;
GO
