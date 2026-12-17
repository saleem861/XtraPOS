-- «تحديد المواقع» (owner, 17 Dec 2026): the manager or supervisor stands in a shop, picks its branch and saves the
-- current map position for it. Later, a stocktake started for another branch while the phone is at this shop shows a
-- warning («أنت موجود في فرع …»). Nullable columns on central dbo.Branches only. Additive and safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.Branches', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.Branches', N'Latitude') IS NULL
    ALTER TABLE dbo.Branches ADD Latitude decimal(9, 6) NULL;

IF OBJECT_ID(N'dbo.Branches', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.Branches', N'Longitude') IS NULL
    ALTER TABLE dbo.Branches ADD Longitude decimal(9, 6) NULL;

IF OBJECT_ID(N'dbo.Branches', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.Branches', N'LocationSetAt') IS NULL
    ALTER TABLE dbo.Branches ADD LocationSetAt datetime2(0) NULL;

IF OBJECT_ID(N'dbo.Branches', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.Branches', N'LocationSetBy') IS NULL
    ALTER TABLE dbo.Branches ADD LocationSetBy nvarchar(200) NULL;
