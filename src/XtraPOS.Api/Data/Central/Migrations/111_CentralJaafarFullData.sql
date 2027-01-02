-- «جعفر» يقرأ كل البيانات لموظف يختاره المالك (2 يناير 2027). Central only. Additive. Safe to run again.
-- AiStaffAccess.FullData: 1 = يُجاب عن كل الفروع والموظفين والتكلفة والأرباح والرواتب كما يُجاب المدير (قراءة فقط). 0 = فرعه ونفسه.

IF COL_LENGTH(N'dbo.AiStaffAccess', N'FullData') IS NULL
    ALTER TABLE dbo.AiStaffAccess ADD FullData bit NOT NULL CONSTRAINT DF_AiStaffAccess_FullData DEFAULT (0);
