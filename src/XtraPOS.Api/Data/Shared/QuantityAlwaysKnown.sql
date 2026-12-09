-- Quantity is always known (9 Dec 2026): the system no longer keeps an "unknown" quantity.
-- Every unknown (NULL / not initialized) quantity becomes zero, on the branch and on central.
-- Same file on central (055) and branch (066). Safe to run again. Deletes nothing.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.BranchStockBalances', N'U') IS NOT NULL
BEGIN
    UPDATE dbo.BranchStockBalances
    SET OnHandQuantity = ISNULL(OnHandQuantity, 0),
        IsQuantityInitialized = 1,
        UpdatedAt = SYSUTCDATETIME()
    WHERE IsQuantityInitialized = 0 OR OnHandQuantity IS NULL;

    DECLARE @balanceDefault sysname;
    SELECT @balanceDefault = defaultConstraint.name
    FROM sys.default_constraints AS defaultConstraint
    INNER JOIN sys.columns AS initializedColumn
        ON initializedColumn.object_id = defaultConstraint.parent_object_id
       AND initializedColumn.column_id = defaultConstraint.parent_column_id
    WHERE defaultConstraint.parent_object_id = OBJECT_ID(N'dbo.BranchStockBalances')
      AND initializedColumn.name = N'IsQuantityInitialized'
      AND defaultConstraint.definition <> N'((1))';

    IF @balanceDefault IS NOT NULL
    BEGIN
        DECLARE @dropBalanceDefault nvarchar(400) =
            N'ALTER TABLE dbo.BranchStockBalances DROP CONSTRAINT ' + QUOTENAME(@balanceDefault);
        EXEC sys.sp_executesql @dropBalanceDefault;
        ALTER TABLE dbo.BranchStockBalances
            ADD CONSTRAINT DF_BranchStockBalances_IsQuantityInitialized DEFAULT (1) FOR IsQuantityInitialized;
    END;
END;

IF OBJECT_ID(N'dbo.BranchStockSnapshots', N'U') IS NOT NULL
BEGIN
    EXEC sys.sp_executesql N'
        UPDATE dbo.BranchStockSnapshots
        SET OnHandQuantity = ISNULL(OnHandQuantity, 0),
            IsQuantityInitialized = 1
        WHERE IsQuantityInitialized = 0 OR OnHandQuantity IS NULL;';
END;

IF OBJECT_ID(N'dbo.ItemBranchInventory', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.ItemBranchInventory', N'OnHandQuantity') IS NOT NULL
BEGIN
    EXEC sys.sp_executesql N'
        UPDATE dbo.ItemBranchInventory
        SET OnHandQuantity = 0
        WHERE OnHandQuantity IS NULL;';
END;
