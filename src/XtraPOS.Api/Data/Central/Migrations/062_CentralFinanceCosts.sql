-- «الأرباح والخسائر» و«التكاليف الثابتة» (central only).
-- FinanceFixedCosts: fixed periodic company costs entered by staff (rent, telecom, tax...).
--   BranchID NULL = whole company (shared over branches by their share of sales); otherwise one branch.
--   PeriodType: Daily | Weekly | Monthly | Yearly. Items are never deleted, only deactivated.
-- FinanceCostHistory: actual variable costs per day (wages, salaries, electricity...), used to estimate the
--   daily variable cost from the recent past. For now filled from the legacy swstore cash book
--   (database/central/import-legacy-finance-costs.sql); later from VellPOS expenses. (Source, SourceRef) is
--   unique so an import can run again without duplicates.
-- Additive only. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.FinanceFixedCosts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.FinanceFixedCosts
    (
        FixedCostID uniqueidentifier NOT NULL CONSTRAINT PK_FinanceFixedCosts PRIMARY KEY CONSTRAINT DF_FinanceFixedCosts_ID DEFAULT (NEWID()),
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NULL,
        Name nvarchar(150) NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        PeriodType nvarchar(20) NOT NULL CONSTRAINT CK_FinanceFixedCosts_Period CHECK (PeriodType IN (N'Daily', N'Weekly', N'Monthly', N'Yearly')),
        Notes nvarchar(400) NULL,
        IsActive bit NOT NULL CONSTRAINT DF_FinanceFixedCosts_IsActive DEFAULT (1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_FinanceFixedCosts_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByUserID uniqueidentifier NULL,
        UpdatedAt datetime2(0) NULL,
        UpdatedByUserID uniqueidentifier NULL
    );
END;

IF OBJECT_ID(N'dbo.FinanceCostHistory', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.FinanceCostHistory
    (
        CostHistoryID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_FinanceCostHistory PRIMARY KEY,
        BusinessID uniqueidentifier NULL,
        BranchID uniqueidentifier NULL,
        CostDate date NOT NULL,
        Category nvarchar(100) NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        Description nvarchar(400) NULL,
        Source nvarchar(60) NOT NULL,
        SourceRef nvarchar(100) NOT NULL,
        ImportedAt datetime2(0) NOT NULL CONSTRAINT DF_FinanceCostHistory_ImportedAt DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_FinanceCostHistory_Source' AND object_id = OBJECT_ID(N'dbo.FinanceCostHistory'))
    CREATE UNIQUE INDEX UX_FinanceCostHistory_Source ON dbo.FinanceCostHistory (Source, SourceRef);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_FinanceCostHistory_Date' AND object_id = OBJECT_ID(N'dbo.FinanceCostHistory'))
    CREATE INDEX IX_FinanceCostHistory_Date ON dbo.FinanceCostHistory (CostDate) INCLUDE (Category, Amount, BusinessID, BranchID);
