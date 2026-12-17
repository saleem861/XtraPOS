-- «دفع التجار» نقداً: الدفعة النقدية تخرج من الجرار الحالي كصف في CashExpenses بوجهة ثابتة «دفع تاجر»،
-- فتُطرح من المتوقع وتظهر في تقرير الشيفت وحركات الجرار وتُرحَّل للمركز كأي نفقة.
-- The destination has a fixed ID on every database and IsActive = 0, so it is not offered in the expenses screen
-- (only the supplier payment screen writes it, and only it reverses it).
-- Same file on the branch database and on XtraPOS_Central (branch 081, central 079). Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashExpenseDestinations', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE DestinationID = N'5E1A7C3D-2B9F-5C1E-9A44-7D0F3B6E2A10')
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE Name = N'دفع تاجر')
        UPDATE dbo.CashExpenseDestinations SET Name = N'دفع تاجر (قديم)', UpdatedAt = SYSUTCDATETIME() WHERE Name = N'دفع تاجر';

    INSERT INTO dbo.CashExpenseDestinations (DestinationID, Name, IsDefault, SortOrder, IsActive, LegacySerial, CreatedAt, UpdatedAt)
    VALUES (N'5E1A7C3D-2B9F-5C1E-9A44-7D0F3B6E2A10', N'دفع تاجر', 0, 100000, 0, NULL, SYSUTCDATETIME(), '2000-01-01');
END;
