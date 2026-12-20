-- Branch migration 087 and central migration 090 (same file). «التكلفة قبل» in purchase invoices (owner 20 December 2026):
-- each approved line keeps the last purchase cost of its item before that invoice, in the line's own unit
-- (a purchase of the outer or inner unit is converted by the unit factor); an item never bought before takes the item card cost.
-- CostBefore stays as it was (company cost of the stock owner, used to restore the cost on unapproval).
-- Additive: one nullable column. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PurchaseInvoiceLines', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.PurchaseInvoiceLines', N'PreviousCost') IS NULL
BEGIN
    ALTER TABLE dbo.PurchaseInvoiceLines ADD PreviousCost decimal(19, 4) NULL;
END;
