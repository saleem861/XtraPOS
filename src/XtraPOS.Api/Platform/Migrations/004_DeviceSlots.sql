-- المالك، 21 ديسمبر 2026: الجهاز الذي لم يكتمل إعداده، والمفصول من «أجهزة الشركة»، لا يحجز مكاناً في الترخيص.
-- Used = يُحسب من حد الأجهزة؛ Pending = رُبط ولم يدخل عليه موظف بعد؛ Stopped = فصله المدير؛ Removed = أُلغي ربطه من المركز.
-- الأجهزة المسجّلة قبل الترحيل تبقى Used، ثم تُحدَّث من مركز شركتها (CompanyCentralResolver.SyncSlotsAsync).
IF COL_LENGTH(N'dbo.CompanyDevices', N'SlotState') IS NULL
    ALTER TABLE dbo.CompanyDevices ADD SlotState nvarchar(20) NOT NULL
        CONSTRAINT DF_CompanyDevices_SlotState DEFAULT (N'Used')
        CONSTRAINT CK_CompanyDevices_SlotState CHECK (SlotState IN (N'Used', N'Pending', N'Stopped', N'Removed'));
GO
