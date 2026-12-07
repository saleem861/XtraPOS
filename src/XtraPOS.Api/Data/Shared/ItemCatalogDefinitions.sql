-- Item definition: attribute lists, item images, item audit columns and the three item permissions.
-- ONE file, run as-is by BOTH migration runners (central 052 and branch 063), so every database has the same tables.
-- Central is the authority for writes; branches keep a read copy through SyncChangeLog.
-- Additive only. Safe to run again. Single batch (no GO): objects created here are referenced only through EXEC.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

-- 1) Attribute kinds (fixed reference rows).
IF OBJECT_ID(N'dbo.ItemAttributeKinds', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ItemAttributeKinds
    (
        KindCode nvarchar(30) NOT NULL CONSTRAINT PK_ItemAttributeKinds PRIMARY KEY,
        DisplayName nvarchar(60) NOT NULL,
        ItemColumn nvarchar(60) NOT NULL,
        NameOrder tinyint NULL,
        IsRequired bit NOT NULL CONSTRAINT DF_ItemAttributeKinds_IsRequired DEFAULT (0),
        SortOrder int NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_ItemAttributeKinds_IsActive DEFAULT (1)
    );
END;

EXEC (N'
MERGE dbo.ItemAttributeKinds AS target
USING (VALUES
    (N''Type'',            N''النوع'',       N''ItemType'',        CAST(1 AS tinyint), CAST(1 AS bit), 10),
    (N''Manufacturer'',    N''المصنع'',      N''Manufacturer'',    CAST(2 AS tinyint), CAST(0 AS bit), 20),
    (N''Taste'',           N''النكهة'',      N''Taste'',           CAST(3 AS tinyint), CAST(0 AS bit), 30),
    (N''Color'',           N''اللون'',       N''Color'',           CAST(4 AS tinyint), CAST(0 AS bit), 40),
    (N''Size'',            N''الحجم'',       N''Size'',            CAST(5 AS tinyint), CAST(0 AS bit), 50),
    (N''Packing'',         N''التبكيت'',     N''Packing'',         CAST(6 AS tinyint), CAST(0 AS bit), 60),
    (N''Category'',        N''التصنيف'',     N''Classification'',  NULL,               CAST(1 AS bit), 70),
    (N''CountryOfOrigin'', N''بلد المنشأ'',  N''CountryOfOrigin'', NULL,               CAST(0 AS bit), 80),
    (N''Supplier'',        N''المزود'',      N''DefaultSupplier'', NULL,               CAST(0 AS bit), 90)
) AS source (KindCode, DisplayName, ItemColumn, NameOrder, IsRequired, SortOrder)
ON target.KindCode = source.KindCode
WHEN NOT MATCHED THEN
    INSERT (KindCode, DisplayName, ItemColumn, NameOrder, IsRequired, SortOrder, IsActive)
    VALUES (source.KindCode, source.DisplayName, source.ItemColumn, source.NameOrder, source.IsRequired, source.SortOrder, 1);
');

-- 2) Attribute values: one table for every list.
IF OBJECT_ID(N'dbo.ItemAttributeValues', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ItemAttributeValues
    (
        AttributeValueID uniqueidentifier NOT NULL CONSTRAINT PK_ItemAttributeValues PRIMARY KEY,
        KindCode nvarchar(30) NOT NULL,
        Value nvarchar(200) NOT NULL,
        ValueEnglish nvarchar(200) NULL,
        ExcludeFromName bit NOT NULL CONSTRAINT DF_ItemAttributeValues_ExcludeFromName DEFAULT (0),
        SortOrder int NOT NULL CONSTRAINT DF_ItemAttributeValues_SortOrder DEFAULT (0),
        IsActive bit NOT NULL CONSTRAINT DF_ItemAttributeValues_IsActive DEFAULT (1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_ItemAttributeValues_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByUserID uniqueidentifier NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_ItemAttributeValues_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByUserID uniqueidentifier NULL,
        RowVersion rowversion NOT NULL,
        CONSTRAINT FK_ItemAttributeValues_Kind FOREIGN KEY (KindCode) REFERENCES dbo.ItemAttributeKinds (KindCode),
        CONSTRAINT UQ_ItemAttributeValues_Kind_Value UNIQUE (KindCode, Value)
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ItemAttributeValues_List' AND object_id = OBJECT_ID(N'dbo.ItemAttributeValues'))
    EXEC (N'CREATE INDEX IX_ItemAttributeValues_List ON dbo.ItemAttributeValues (KindCode, IsActive, SortOrder) INCLUDE (Value, ExcludeFromName);');

-- 3) New item columns.
IF COL_LENGTH(N'dbo.Items', N'NameIsManual') IS NULL
    ALTER TABLE dbo.Items ADD NameIsManual bit NOT NULL CONSTRAINT DF_Items_NameIsManual DEFAULT (0);
IF COL_LENGTH(N'dbo.Items', N'DefaultSupplier') IS NULL
    ALTER TABLE dbo.Items ADD DefaultSupplier nvarchar(200) NULL;
IF COL_LENGTH(N'dbo.Items', N'CreatedByUserID') IS NULL
    ALTER TABLE dbo.Items ADD CreatedByUserID uniqueidentifier NULL;
IF COL_LENGTH(N'dbo.Items', N'UpdatedByUserID') IS NULL
    ALTER TABLE dbo.Items ADD UpdatedByUserID uniqueidentifier NULL;
IF COL_LENGTH(N'dbo.Items', N'DeactivatedAt') IS NULL
    ALTER TABLE dbo.Items ADD DeactivatedAt datetime2(0) NULL;
IF COL_LENGTH(N'dbo.Items', N'DeactivatedByUserID') IS NULL
    ALTER TABLE dbo.Items ADD DeactivatedByUserID uniqueidentifier NULL;
IF COL_LENGTH(N'dbo.Items', N'CreateRequestID') IS NULL
    ALTER TABLE dbo.Items ADD CreateRequestID uniqueidentifier NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Items_CreateRequestID' AND object_id = OBJECT_ID(N'dbo.Items'))
    EXEC (N'CREATE UNIQUE INDEX UX_Items_CreateRequestID ON dbo.Items (CreateRequestID) WHERE CreateRequestID IS NOT NULL;');

-- 4) Item image: one per item, full (longest side 1200) and thumbnail (240), JPEG.
IF OBJECT_ID(N'dbo.ItemImages', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ItemImages
    (
        ItemID uniqueidentifier NOT NULL CONSTRAINT PK_ItemImages PRIMARY KEY,
        FullImage varbinary(max) NOT NULL,
        ThumbImage varbinary(max) NOT NULL,
        ContentType nvarchar(30) NOT NULL,
        FullWidth int NOT NULL,
        FullHeight int NOT NULL,
        ContentHash char(64) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_ItemImages_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByUserID uniqueidentifier NULL,
        RowVersion rowversion NOT NULL,
        CONSTRAINT FK_ItemImages_Items FOREIGN KEY (ItemID) REFERENCES dbo.Items (ItemID)
    );
END;

-- 5) First fill of the lists from the values already used by items (exact distinct, trimmed).
EXEC (N'
DECLARE @now datetime2(0) = SYSUTCDATETIME();
WITH used AS (
    SELECT N''Type'' AS KindCode, LTRIM(RTRIM(ItemType)) AS Value FROM dbo.Items WHERE ItemType IS NOT NULL
    UNION SELECT N''Manufacturer'', LTRIM(RTRIM(Manufacturer)) FROM dbo.Items WHERE Manufacturer IS NOT NULL
    UNION SELECT N''Taste'', LTRIM(RTRIM(Taste)) FROM dbo.Items WHERE Taste IS NOT NULL
    UNION SELECT N''Color'', LTRIM(RTRIM(Color)) FROM dbo.Items WHERE Color IS NOT NULL
    UNION SELECT N''Size'', LTRIM(RTRIM(Size)) FROM dbo.Items WHERE Size IS NOT NULL
    UNION SELECT N''Packing'', LTRIM(RTRIM(Packing)) FROM dbo.Items WHERE Packing IS NOT NULL
    UNION SELECT N''Category'', LTRIM(RTRIM(Classification)) FROM dbo.Items WHERE Classification IS NOT NULL
    UNION SELECT N''CountryOfOrigin'', LTRIM(RTRIM(CountryOfOrigin)) FROM dbo.Items WHERE CountryOfOrigin IS NOT NULL
),
ranked AS (
    SELECT KindCode, Value, ROW_NUMBER() OVER (PARTITION BY KindCode ORDER BY Value) AS Position
    FROM used
    WHERE Value <> N''''
)
INSERT INTO dbo.ItemAttributeValues (AttributeValueID, KindCode, Value, ExcludeFromName, SortOrder, IsActive, CreatedAt, UpdatedAt)
SELECT NEWID(), ranked.KindCode, ranked.Value,
       CASE WHEN ranked.Value IN (N''عام'', N''عادي'') THEN 1 ELSE 0 END,
       ranked.Position * 10, 1, @now, @now
FROM ranked
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.ItemAttributeValues AS existing
    WHERE existing.KindCode = ranked.KindCode AND existing.Value = ranked.Value);
');

-- Suppliers already used in purchase invoices (central only; the table does not exist on branches).
IF OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NOT NULL
    EXEC (N'
    DECLARE @now datetime2(0) = SYSUTCDATETIME();
    WITH names AS (
        SELECT DISTINCT LTRIM(RTRIM(SupplierName)) AS Value FROM dbo.SupplierLedger WHERE SupplierName IS NOT NULL
    ),
    ranked AS (
        SELECT Value, ROW_NUMBER() OVER (ORDER BY Value) AS Position FROM names WHERE Value <> N''''
    )
    INSERT INTO dbo.ItemAttributeValues (AttributeValueID, KindCode, Value, ExcludeFromName, SortOrder, IsActive, CreatedAt, UpdatedAt)
    SELECT NEWID(), N''Supplier'', ranked.Value, 0, ranked.Position * 10, 1, @now, @now
    FROM ranked
    WHERE NOT EXISTS (
        SELECT 1 FROM dbo.ItemAttributeValues AS existing
        WHERE existing.KindCode = N''Supplier'' AND existing.Value = ranked.Value);
    ');

-- 6) Permissions, granted to Admin only.
INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), source.Code, source.Name, N'Items', 1, SYSUTCDATETIME()
FROM (VALUES
    (N'Items.Create', N'إضافة صنف'),
    (N'Items.Deactivate', N'إيقاف صنف وإعادته'),
    (N'Items.ManageLists', N'إدارة قوائم الأصناف')
) AS source (Code, Name)
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = source.Code);

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission
    ON permission.PermissionCode IN (N'Items.Create', N'Items.Deactivate', N'Items.ManageLists')
WHERE role.RoleCode = N'Admin'
  AND NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
