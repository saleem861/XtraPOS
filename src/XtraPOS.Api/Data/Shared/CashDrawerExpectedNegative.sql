-- The expected drawer amount may be below zero: money sent by transfer or paid as expenses can be more
-- than the cash sales of the session. The old CHECK (ExpectedAmount >= 0) made «تأكيد العد» fail with
-- SQL error 547 (branch Shop1P2, 13 Dec 2026: 7,300 sent by transfer from a session opened with 0).
-- The counted amount still cannot be negative. Same file on the branch database and on XtraPOS_Central.
-- Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_CashDrawerCounts_Amounts'
      AND parent_object_id = OBJECT_ID(N'dbo.CashDrawerCounts')
      AND definition LIKE N'%ExpectedAmount%')
    ALTER TABLE dbo.CashDrawerCounts DROP CONSTRAINT CK_CashDrawerCounts_Amounts;

IF OBJECT_ID(N'dbo.CashDrawerCounts', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashDrawerCounts_Amounts' AND parent_object_id = OBJECT_ID(N'dbo.CashDrawerCounts'))
    EXEC (N'ALTER TABLE dbo.CashDrawerCounts ADD CONSTRAINT CK_CashDrawerCounts_Amounts CHECK (CountedAmount >= 0);');
