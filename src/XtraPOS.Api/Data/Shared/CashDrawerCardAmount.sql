-- Card payments counted inside the cash drawer, as if they were cash (owner option «فئة البطاقات»).
-- CashDrawerSettings: one row; CardsEnabled turns the card tile on in the drawer count and adds
-- the session's card payments to the expected amount. Newer UpdatedAt wins when branch and central sync.
-- CashDrawerCounts.CardAmount: the card total the cashier entered, included in CountedAmount.
-- Same file on the branch database and on XtraPOS_Central. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashDrawerSettings', N'U') IS NULL
    CREATE TABLE dbo.CashDrawerSettings
    (
        SettingsID tinyint NOT NULL CONSTRAINT PK_CashDrawerSettings PRIMARY KEY,
        CardsEnabled bit NOT NULL CONSTRAINT DF_CashDrawerSettings_CardsEnabled DEFAULT (0),
        UpdatedAt datetime2(3) NOT NULL CONSTRAINT DF_CashDrawerSettings_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_CashDrawerSettings_Single CHECK (SettingsID = 1)
    );

IF COL_LENGTH(N'dbo.CashDrawerCounts', N'CardAmount') IS NULL
    ALTER TABLE dbo.CashDrawerCounts
        ADD CardAmount decimal(19, 4) NOT NULL
            CONSTRAINT DF_CashDrawerCounts_CardAmount DEFAULT (0) WITH VALUES;

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashDrawerCounts_CardAmount')
    EXEC (N'ALTER TABLE dbo.CashDrawerCounts ADD CONSTRAINT CK_CashDrawerCounts_CardAmount CHECK (CardAmount >= 0 AND CardAmount <= CountedAmount);');
