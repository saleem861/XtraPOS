-- Owner decision 17 Dec 2026: a stock transfer that needs receipt confirmation is received only by the POS point
-- the sender chose (e.g. «كاونتر 5» in «المخزن»), not by any device of the receiving branch, and not by a manager
-- on another branch. Two nullable columns on central; old transfers keep NULL (any point of the receiving branch).
-- Additive and safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.StockTransfers', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.StockTransfers', N'ToPosNumber') IS NULL
    ALTER TABLE dbo.StockTransfers ADD ToPosNumber int NULL;

IF OBJECT_ID(N'dbo.StockTransfers', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.StockTransfers', N'ToPosName') IS NULL
    ALTER TABLE dbo.StockTransfers ADD ToPosName nvarchar(200) NULL;
