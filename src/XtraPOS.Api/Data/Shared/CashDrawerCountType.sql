-- نوع جرد الجرار (طلب المالك 16 ديسمبر 2026): عند بدء الجرد يختار الموظف «استلام شيفت» أو «إنهاء شيفت» أو «جرد طبيعي دوري».
-- CashDrawerCounts.CountType: Periodic (الافتراضي، ومنه كل الجرود القديمة) | ShiftReceive | ShiftEnd.
-- تقرير الشيفت يُبنى من جرد «إنهاء شيفت» وما قبله حتى آخر «استلام شيفت» على الجلسة نفسها.
-- Same file on the branch database and on XtraPOS_Central (branch 080, central 075). Additive, safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashDrawerCounts', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.CashDrawerCounts', N'CountType') IS NULL
    ALTER TABLE dbo.CashDrawerCounts
        ADD CountType nvarchar(20) NOT NULL
            CONSTRAINT DF_CashDrawerCounts_CountType DEFAULT (N'Periodic') WITH VALUES;

IF OBJECT_ID(N'dbo.CashDrawerCounts', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CashDrawerCounts_CountType')
    EXEC (N'ALTER TABLE dbo.CashDrawerCounts ADD CONSTRAINT CK_CashDrawerCounts_CountType CHECK (CountType IN (N''Periodic'', N''ShiftReceive'', N''ShiftEnd''));');

IF OBJECT_ID(N'dbo.CashDrawerCounts', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashDrawerCounts_SessionType' AND object_id = OBJECT_ID(N'dbo.CashDrawerCounts'))
    EXEC (N'CREATE INDEX IX_CashDrawerCounts_SessionType ON dbo.CashDrawerCounts (CashSessionID, CountedAt) INCLUDE (CountType, IsFinal, CountedAmount, CardAmount, DifferenceAmount, Status);');
