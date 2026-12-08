-- Price type names in Arabic, as in the legacy item form, and the duplicate "Retail" type hidden.
-- Same file on central (053) and branch (064). Safe to run again. Deletes nothing.
-- Price0 is the selling price ("السعر العادي"). Retail duplicated it and is never priced by the importers,
-- so it is deactivated only when no active item price and no customer classification uses it.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

UPDATE type
SET PriceName = names.PriceName,
    SortOrder = names.SortOrder
FROM dbo.PriceTypes AS type
INNER JOIN (VALUES
    (N'Price0', N'السعر العادي', 10),
    (N'Dealer', N'الجملة', 20),
    (N'SpecialCustomer', N'المميز', 30),
    (N'Price3', N'برونزي', 40),
    (N'Price2', N'فضي', 50),
    (N'Price1', N'ذهبي', 60),
    (N'MajorCustomer', N'مستهلك', 70)
) AS names (PriceCode, PriceName, SortOrder) ON names.PriceCode = type.PriceCode
WHERE type.PriceName <> names.PriceName OR type.SortOrder <> names.SortOrder;

IF OBJECT_ID(N'dbo.CustomerClassifications', N'U') IS NULL
    UPDATE retail
    SET IsActive = 0, SortOrder = 90
    FROM dbo.PriceTypes AS retail
    WHERE retail.PriceCode = N'Retail'
      AND retail.IsActive = 1
      AND NOT EXISTS (SELECT 1 FROM dbo.ItemPrices AS price WHERE price.PriceTypeID = retail.PriceTypeID AND price.IsActive = 1);
ELSE
    EXEC (N'
    UPDATE retail
    SET IsActive = 0, SortOrder = 90
    FROM dbo.PriceTypes AS retail
    WHERE retail.PriceCode = N''Retail''
      AND retail.IsActive = 1
      AND NOT EXISTS (SELECT 1 FROM dbo.ItemPrices AS price WHERE price.PriceTypeID = retail.PriceTypeID AND price.IsActive = 1)
      AND NOT EXISTS (SELECT 1 FROM dbo.CustomerClassifications AS classification WHERE classification.DefaultPriceTypeID = retail.PriceTypeID);
    ');
