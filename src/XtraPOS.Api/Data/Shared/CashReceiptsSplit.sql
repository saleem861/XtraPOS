-- Branch migration 086 and central migration 089 (same file). «نقد ووصولات» (owner decision 20 December 2026):
-- every money transfer between points and every budget records how much of its amount is receipts (Visa slips or any
-- paper with a money amount) and how much is cash, so the safe («جرار المخزن») always knows its real cash.
-- Amount stays the total; ReceiptsAmount is the receipts part (cash = Amount - ReceiptsAmount). Old rows are all cash (0).
-- A budget reversal is a negative row, so its receipts part is negative too (same sign as Amount, never larger).
-- Additive: one column with a default on each table and its CHECK. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CashTransfers', N'ReceiptsAmount') IS NULL
    ALTER TABLE dbo.CashTransfers
        ADD ReceiptsAmount decimal(19, 4) NOT NULL
            CONSTRAINT DF_CashTransfers_ReceiptsAmount DEFAULT (0) WITH VALUES;

IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashTransfers_ReceiptsAmount')
    EXEC (N'ALTER TABLE dbo.CashTransfers ADD CONSTRAINT CK_CashTransfers_ReceiptsAmount CHECK (ReceiptsAmount >= 0 AND ReceiptsAmount <= Amount);');

IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CashBudgets', N'ReceiptsAmount') IS NULL
    ALTER TABLE dbo.CashBudgets
        ADD ReceiptsAmount decimal(19, 4) NOT NULL
            CONSTRAINT DF_CashBudgets_ReceiptsAmount DEFAULT (0) WITH VALUES;

IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashBudgets_ReceiptsAmount')
    EXEC (N'ALTER TABLE dbo.CashBudgets ADD CONSTRAINT CK_CashBudgets_ReceiptsAmount CHECK
        ((Amount > 0 AND ReceiptsAmount >= 0 AND ReceiptsAmount <= Amount) OR (Amount < 0 AND ReceiptsAmount <= 0 AND ReceiptsAmount >= Amount));');
