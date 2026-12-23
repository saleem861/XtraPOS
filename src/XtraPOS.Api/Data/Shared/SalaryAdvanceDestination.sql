-- وجهة نفقة ثابتة «سلفة على الراتب الشهري» (المالك 23 ديسمبر 2026): موجودة دائماً على كل قاعدة، حتى عند تنزيل التطبيق من جديد.
-- The fixed ID is the one of the destination «سلفة» that staff added by hand on 21 Dec 2026, so that row (and the
-- expense already saved on it) becomes the fixed destination instead of leaving two similar ones.
-- A new row gets an old UpdatedAt, so a freshly installed database never overrides central in the destinations sync.
-- Same file on the branch database and on XtraPOS_Central (branch 088, central 091). Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashExpenseDestinations', N'U') IS NOT NULL
BEGIN
    -- نفس الاسم بمعرّف آخر: يتنحّى للوجهة الثابتة (الأسماء فريدة).
    UPDATE dbo.CashExpenseDestinations
    SET Name = N'سلفة على الراتب الشهري (قديم)', IsActive = 0, UpdatedAt = SYSUTCDATETIME()
    WHERE Name = N'سلفة على الراتب الشهري' AND DestinationID <> N'3DB40A23-2C19-488E-9792-1C7F04B4BC65';

    IF EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE DestinationID = N'3DB40A23-2C19-488E-9792-1C7F04B4BC65')
        UPDATE dbo.CashExpenseDestinations
        SET Name = N'سلفة على الراتب الشهري', IsActive = 1, SortOrder = 245, UpdatedAt = SYSUTCDATETIME()
        WHERE DestinationID = N'3DB40A23-2C19-488E-9792-1C7F04B4BC65'
          AND (Name <> N'سلفة على الراتب الشهري' OR IsActive = 0);
    ELSE
        INSERT INTO dbo.CashExpenseDestinations (DestinationID, Name, IsDefault, SortOrder, IsActive, LegacySerial, CreatedAt, UpdatedAt)
        VALUES (N'3DB40A23-2C19-488E-9792-1C7F04B4BC65', N'سلفة على الراتب الشهري', 0, 245, 1, NULL, SYSUTCDATETIME(), '2000-01-01');
END;
