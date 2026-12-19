-- «الأصناف السرية» (المالك 19 ديسمبر 2026): أصناف يجردها كل فرع يومياً، ولكل صنف كمية قصوى في الفرع.
-- القائمة نفسها جرد مخصص خاص (CustomInventoryID = BusinessID) يُعيَّن تلقائياً لكل فرع بيع، فينزل للفروع ويُجرد
-- من «الجرد ← جرد يدوي ← الجرد المخصص ← الأصناف السرية» ويظهر في «معالجة النواقص» كبقية الجرود.
-- هذا الجدول يحفظ الكمية القصوى لكل صنف فقط. إضافة فقط، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.SecretItemLimits', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SecretItemLimits
    (
        BusinessID uniqueidentifier NOT NULL,
        ItemID uniqueidentifier NOT NULL,
        MaxQuantity decimal(18, 4) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_SecretItemLimits_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByName nvarchar(200) NULL,
        CONSTRAINT PK_SecretItemLimits PRIMARY KEY (BusinessID, ItemID),
        CONSTRAINT CK_SecretItemLimits_Max CHECK (MaxQuantity >= 0)
    );
END;

-- آخر جرد مثبت للأصناف السرية في كل فرع (للإنذار): بحث سريع بالجرد المخصص والفرع.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_InventorySessions_Custom' AND object_id = OBJECT_ID(N'dbo.InventorySessions'))
BEGIN
    CREATE INDEX IX_InventorySessions_Custom ON dbo.InventorySessions (CustomInventoryID, BranchID, Status, CompletedAt);
END;
