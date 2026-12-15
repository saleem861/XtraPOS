-- Owner decision, 15 December 2026: the legacy item speed fades out gradually instead of staying frozen.
-- LegacySalesRate keeps the speed copied from the old program; the daily central job blends it with VellPOS sales:
-- rate = (legacy × (30 − days) + sold in VellPOS) ÷ 30, days = days since the branch's first VellPOS sale (1..30).
-- After 30 days the rate is VellPOS sales only. Additive: one nullable column, filled from the locked rows. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.BranchStockSnapshots', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.BranchStockSnapshots', N'LegacySalesRate') IS NULL
BEGIN
    ALTER TABLE dbo.BranchStockSnapshots ADD LegacySalesRate decimal(18, 6) NULL;
END;

IF COL_LENGTH(N'dbo.BranchStockSnapshots', N'LegacySalesRate') IS NOT NULL
   AND COL_LENGTH(N'dbo.BranchStockSnapshots', N'SalesRateLocked') IS NOT NULL
BEGIN
    EXEC (N'UPDATE dbo.BranchStockSnapshots
            SET LegacySalesRate = DailySalesRate
            WHERE SalesRateLocked = 1 AND LegacySalesRate IS NULL AND DailySalesRate IS NOT NULL;');
END;
