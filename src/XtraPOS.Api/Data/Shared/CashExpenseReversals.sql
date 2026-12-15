-- «عكس النفقة» from «التدقيق والمراجعة ← النفقات»: an expense is never deleted. Reversing it records one more
-- CashExpenses row with the negative amount on the same branch, point and cash session, so the drawer's expected
-- amount goes back up and the net of the two rows is zero.
-- ReversalOfExpenseID = the reversed expense. One reversal per expense (filtered unique index), and a reversal
-- cannot itself be reversed (checked in code). Amount may now be negative but never zero.
-- Same file on the branch database and on XtraPOS_Central (branch 076, central 069). Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.CashExpenses', N'ReversalOfExpenseID') IS NULL
    ALTER TABLE dbo.CashExpenses ADD ReversalOfExpenseID uniqueidentifier NULL;

IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_CashExpenses_Amount'
      AND parent_object_id = OBJECT_ID(N'dbo.CashExpenses')
      AND definition NOT LIKE N'%ReversalOfExpenseID%')
    ALTER TABLE dbo.CashExpenses DROP CONSTRAINT CK_CashExpenses_Amount;

IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashExpenses_Amount' AND parent_object_id = OBJECT_ID(N'dbo.CashExpenses'))
    EXEC (N'ALTER TABLE dbo.CashExpenses ADD CONSTRAINT CK_CashExpenses_Amount CHECK (Amount <> 0 AND (Amount > 0 OR ReversalOfExpenseID IS NOT NULL));');

IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CashExpenses_ReversalOf' AND object_id = OBJECT_ID(N'dbo.CashExpenses'))
    EXEC (N'CREATE UNIQUE INDEX UX_CashExpenses_ReversalOf ON dbo.CashExpenses (ReversalOfExpenseID) WHERE ReversalOfExpenseID IS NOT NULL;');

IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashExpenses_SpentAt' AND object_id = OBJECT_ID(N'dbo.CashExpenses'))
    CREATE INDEX IX_CashExpenses_SpentAt ON dbo.CashExpenses (SpentAt) INCLUDE (BranchID, Amount);
