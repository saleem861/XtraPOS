-- المالك، 30 ديسمبر 2026: صاحب الموقع يحوّل المحل من تجربة إلى مدفوع (أو العكس) ويضع التواريخ بيده.
-- فارغ: يُحسب من الطلبات المدفوعة كما كان.
IF COL_LENGTH(N'dbo.CloudAccounts', N'PlanKind') IS NULL
    ALTER TABLE dbo.CloudAccounts ADD PlanKind nvarchar(10) NULL CONSTRAINT CK_CloudAccounts_PlanKind CHECK (PlanKind IN (N'Trial', N'Paid'));

IF COL_LENGTH(N'dbo.CloudAccounts', N'StartsOn') IS NULL
    ALTER TABLE dbo.CloudAccounts ADD StartsOn date NULL;
