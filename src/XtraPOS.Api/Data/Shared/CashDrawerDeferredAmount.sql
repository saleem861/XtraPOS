-- Deferred amount on paper (IOU) counted inside the cash drawer.
-- Entered as one amount, not as quantity x denomination, and included in CountedAmount.
-- Same file on the branch database and on XtraPOS_Central. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF COL_LENGTH(N'dbo.CashDrawerCounts', N'DeferredAmount') IS NULL
    ALTER TABLE dbo.CashDrawerCounts
        ADD DeferredAmount decimal(19, 4) NOT NULL
            CONSTRAINT DF_CashDrawerCounts_DeferredAmount DEFAULT (0) WITH VALUES;

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashDrawerCounts_DeferredAmount')
    EXEC (N'ALTER TABLE dbo.CashDrawerCounts ADD CONSTRAINT CK_CashDrawerCounts_DeferredAmount CHECK (DeferredAmount >= 0 AND DeferredAmount <= CountedAmount);');
