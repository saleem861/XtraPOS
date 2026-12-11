-- Branch migration 068 and central migration 057 (same file). Negative quantity in a sale line returns the item inside the same sale (legacy behaviour, owner decision 11 December 2026).
-- A returned line has a negative Quantity, StockOwnerQuantity, and LineTotal. A sale whose returns outweigh its
-- sales has a negative Total and is paid back with one negative cash payment (TenderedAmount = Amount, ChangeAmount = 0).
-- Replaces the sign checks with "not zero" checks under the same names. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.SaleItems', N'U') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SaleItems_Quantity' AND parent_object_id = OBJECT_ID(N'dbo.SaleItems'))
        ALTER TABLE dbo.SaleItems DROP CONSTRAINT CK_SaleItems_Quantity;
    ALTER TABLE dbo.SaleItems WITH CHECK ADD CONSTRAINT CK_SaleItems_Quantity CHECK (Quantity <> 0);

    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SaleItems_StockOwnerQuantity' AND parent_object_id = OBJECT_ID(N'dbo.SaleItems'))
        ALTER TABLE dbo.SaleItems DROP CONSTRAINT CK_SaleItems_StockOwnerQuantity;
    ALTER TABLE dbo.SaleItems WITH CHECK ADD CONSTRAINT CK_SaleItems_StockOwnerQuantity CHECK (StockOwnerQuantity <> 0);

    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SaleItems_LineTotal' AND parent_object_id = OBJECT_ID(N'dbo.SaleItems'))
        ALTER TABLE dbo.SaleItems DROP CONSTRAINT CK_SaleItems_LineTotal;
    ALTER TABLE dbo.SaleItems WITH CHECK ADD CONSTRAINT CK_SaleItems_LineTotal CHECK ((Quantity > 0 AND LineTotal >= 0) OR (Quantity < 0 AND LineTotal <= 0));
END;

IF OBJECT_ID(N'dbo.Sales', N'U') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_Sales_Subtotal' AND parent_object_id = OBJECT_ID(N'dbo.Sales'))
        ALTER TABLE dbo.Sales DROP CONSTRAINT CK_Sales_Subtotal;

    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_Sales_Total' AND parent_object_id = OBJECT_ID(N'dbo.Sales'))
        ALTER TABLE dbo.Sales DROP CONSTRAINT CK_Sales_Total;
END;

IF OBJECT_ID(N'dbo.SalePayments', N'U') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_SalePayments_Amount' AND parent_object_id = OBJECT_ID(N'dbo.SalePayments'))
        ALTER TABLE dbo.SalePayments DROP CONSTRAINT CK_SalePayments_Amount;
    ALTER TABLE dbo.SalePayments WITH CHECK ADD CONSTRAINT CK_SalePayments_Amount CHECK (Amount > 0 OR (Amount < 0 AND PaymentMethodCode = N'Cash'));
END;
