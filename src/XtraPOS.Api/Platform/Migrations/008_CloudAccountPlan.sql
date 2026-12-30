-- المالك، 30 ديسمبر 2026: صاحب الموقع يحوّل المحل من تجربة إلى مدفوع (أو العكس) ويضع التواريخ بيده.
-- PlanKind فارغ: يُحسب من الطلبات المدفوعة كما كان. مدفوع بلا تاريخ انتهاء في الترخيص = نسخة دائمة.
IF COL_LENGTH(N'dbo.CloudAccounts', N'PlanKind') IS NULL
    ALTER TABLE dbo.CloudAccounts ADD PlanKind nvarchar(10) NULL CONSTRAINT CK_CloudAccounts_PlanKind CHECK (PlanKind IN (N'Trial', N'Paid'));

IF COL_LENGTH(N'dbo.CloudAccounts', N'StartsOn') IS NULL
    ALTER TABLE dbo.CloudAccounts ADD StartsOn date NULL;

-- صاحب أكثر من محل على الرقم نفسه: كل محل حساب بقاعدته واشتراكه.
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CloudAccounts_Phone' AND object_id = OBJECT_ID(N'dbo.CloudAccounts'))
BEGIN
    DROP INDEX UX_CloudAccounts_Phone ON dbo.CloudAccounts;
    CREATE INDEX IX_CloudAccounts_Phone ON dbo.CloudAccounts (Phone, CreatedAt);
END;

-- التفعيل على الثقة: المشترك يطلب الخدمة المدفوعة فتعمل فوراً (Claimed) ومعه 24 ساعة للتحويل، ثم يفحص صاحب الموقع الحوالة: Paid أو Rejected.
-- القيم السابقة تُحفظ، فيرجع إليها اشتراك كان يعمل قبل حوالة لم تصل.
IF COL_LENGTH(N'dbo.CloudOrders', N'ClaimedAt') IS NULL
BEGIN
    ALTER TABLE dbo.CloudOrders ADD
        ClaimedAt datetime2(0) NULL,
        PreviousExpiresAt date NULL,
        PreviousPoints int NULL,
        PreviousDevices int NULL,
        PreviousPaid bit NULL;
    ALTER TABLE dbo.CloudOrders DROP CONSTRAINT CK_CloudOrders_Status;
    ALTER TABLE dbo.CloudOrders ADD CONSTRAINT CK_CloudOrders_Status CHECK (Status IN (N'Waiting', N'Claimed', N'Paid', N'Rejected', N'Cancelled'));
    -- حوالة واحدة بانتظار الفحص لكل محل.
    CREATE UNIQUE INDEX UX_CloudOrders_Claimed ON dbo.CloudOrders (AccountID) WHERE Status = N'Claimed';
END;
