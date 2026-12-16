-- «عكس الحركة» for budgets (ميزانية) from «التدقيق والمراجعة ← الميزانيات»: a budget is never deleted. Reversing it
-- records one more CashBudgets row with the negative amount on the same branch, point and cash session, so the
-- drawer's expected amount goes back up and the net of the two rows is zero (same design as CashExpenseReversals).
-- ReversalOfBudgetID = the reversed budget. One reversal per budget (filtered unique index), and a reversal cannot
-- itself be reversed (checked in code). Amount may now be negative but never zero.
-- Same file on the branch database and on XtraPOS_Central (branch 079, central 073). Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.CashBudgets', N'ReversalOfBudgetID') IS NULL
    ALTER TABLE dbo.CashBudgets ADD ReversalOfBudgetID uniqueidentifier NULL;

IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_CashBudgets_Amount'
      AND parent_object_id = OBJECT_ID(N'dbo.CashBudgets')
      AND definition NOT LIKE N'%ReversalOfBudgetID%')
    ALTER TABLE dbo.CashBudgets DROP CONSTRAINT CK_CashBudgets_Amount;

IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashBudgets_Amount' AND parent_object_id = OBJECT_ID(N'dbo.CashBudgets'))
    EXEC (N'ALTER TABLE dbo.CashBudgets ADD CONSTRAINT CK_CashBudgets_Amount CHECK (Amount <> 0 AND (Amount > 0 OR ReversalOfBudgetID IS NOT NULL));');

IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CashBudgets_ReversalOf' AND object_id = OBJECT_ID(N'dbo.CashBudgets'))
    EXEC (N'CREATE UNIQUE INDEX UX_CashBudgets_ReversalOf ON dbo.CashBudgets (ReversalOfBudgetID) WHERE ReversalOfBudgetID IS NOT NULL;');

IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashBudgets_PaidAt' AND object_id = OBJECT_ID(N'dbo.CashBudgets'))
    CREATE INDEX IX_CashBudgets_PaidAt ON dbo.CashBudgets (PaidAt) INCLUDE (BranchID, Amount);
