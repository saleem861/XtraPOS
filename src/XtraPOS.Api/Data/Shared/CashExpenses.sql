-- Operating expenses paid out of the cash drawer (نفقات من شاشة الجرار).
-- CashExpenseDestinations: the allowed spending destinations. Central master data: a destination added on any
--   branch is pushed to XtraPOS_Central and every branch pulls it (same DestinationID everywhere).
--   Seeded from the legacy saleemPOSDB.dbo.OPEXDestinations (LegacySerial = legacy Serial) with fixed IDs,
--   so the seed rows have the same ID on every database.
-- CashExpenses: one row per expense. It leaves the drawer at once (subtracted from the expected amount of its
--   cash session) and is copied to central by the cash drawer sync (RelayedAt NULL = not copied yet).
-- No foreign keys to branches, stations, devices or users on purpose (central relay must never stop on FK 547).
-- Same file on the branch database and on XtraPOS_Central (branch 072, central 061). Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashExpenseDestinations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashExpenseDestinations
    (
        DestinationID uniqueidentifier NOT NULL CONSTRAINT PK_CashExpenseDestinations PRIMARY KEY,
        Name nvarchar(100) NOT NULL,
        IsDefault bit NOT NULL CONSTRAINT DF_CashExpenseDestinations_IsDefault DEFAULT (0),
        SortOrder int NOT NULL CONSTRAINT DF_CashExpenseDestinations_SortOrder DEFAULT (0),
        IsActive bit NOT NULL CONSTRAINT DF_CashExpenseDestinations_IsActive DEFAULT (1),
        LegacySerial int NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_CashExpenseDestinations_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt datetime2(3) NOT NULL CONSTRAINT DF_CashExpenseDestinations_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CashExpenseDestinations_Name' AND object_id = OBJECT_ID(N'dbo.CashExpenseDestinations'))
    CREATE UNIQUE INDEX UX_CashExpenseDestinations_Name ON dbo.CashExpenseDestinations (Name);

IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashExpenses
    (
        ExpenseID uniqueidentifier NOT NULL CONSTRAINT PK_CashExpenses PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        POSStationID uniqueidentifier NOT NULL,
        DeviceID uniqueidentifier NOT NULL,
        CashSessionID uniqueidentifier NULL,
        DestinationID uniqueidentifier NOT NULL,
        DestinationName nvarchar(100) NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        Note nvarchar(300) NULL,
        UserID uniqueidentifier NOT NULL,
        UserName nvarchar(150) NOT NULL,
        SpentAt datetime2(0) NOT NULL,
        RelayedAt datetime2(0) NULL,
        CONSTRAINT CK_CashExpenses_Amount CHECK (Amount > 0)
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashExpenses_Session' AND object_id = OBJECT_ID(N'dbo.CashExpenses'))
    CREATE INDEX IX_CashExpenses_Session ON dbo.CashExpenses (CashSessionID) INCLUDE (Amount);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashExpenses_Relay' AND object_id = OBJECT_ID(N'dbo.CashExpenses'))
    CREATE INDEX IX_CashExpenses_Relay ON dbo.CashExpenses (RelayedAt, SpentAt);

INSERT INTO dbo.CashExpenseDestinations (DestinationID, Name, IsDefault, SortOrder, LegacySerial)
SELECT seed.DestinationID, seed.Name, seed.IsDefault, seed.SortOrder, seed.LegacySerial
FROM (VALUES
    (N'53D2E7F2-54AE-5331-8670-A304E976853B', N'ضيافة', 0, 10, 28),
    (N'D1CBE8FA-2BF9-54FF-BEFB-9D2F0A112FD8', N'ادوات كهربائية', 0, 20, 29),
    (N'4C850664-24BA-58EB-8A56-D4DCB7A400D1', N'لوازم مطبخ', 0, 30, 30),
    (N'861B836A-D3BC-5E25-BD34-16DB4EDDF077', N'منظفات', 1, 40, 31),
    (N'F71909AA-D564-57A7-A518-D245CB9105F2', N'شحن كهرباء', 0, 50, 32),
    (N'BBB976D3-905D-555D-A033-5557F2F657AB', N'شركة الاتصالات', 0, 60, 33),
    (N'7EE6FCF5-8B86-542C-8908-9EE59530B122', N'انترنت حضارة', 0, 70, 34),
    (N'91EBBC76-7532-5CDF-BA6D-D0531689D51B', N'رسوم ترخيص البلدية', 0, 80, 35),
    (N'D03AE858-9AE2-5C9B-A365-B5837CEE9BCF', N'رسوم الغرفة التجارية', 0, 90, 36),
    (N'1B397BFA-E247-54C6-B96C-C7D1EA0E013A', N'شركة جوال', 0, 100, 37),
    (N'3A377C4D-D500-56AB-B218-530BB5A4CC16', N'دعاية', 0, 110, 38),
    (N'057A0771-00A2-5797-9E0E-D4EE2D3E8713', N'المحاسب', 0, 120, 39),
    (N'2BFE4282-F285-5AF2-8A8B-026D242B54C6', N'ضريبة', 0, 130, 40),
    (N'25B26857-88F5-596F-9F51-DAE4D48ACCA0', N'ايجار مخزن', 0, 140, 41),
    (N'5016ED8E-14E6-5D27-BA4B-82151C8791F3', N'ايجار الفرع الاول', 0, 150, 42),
    (N'08BD4442-7E36-509D-A15D-2B31DF524A0A', N'ايجار الفرع الثاني', 0, 160, 43),
    (N'7190DC41-FB79-531F-BB10-131CA5CC41BF', N'ايجار الشقة', 0, 170, 44),
    (N'82A223A9-009C-55F3-A1B9-0A8C9FAF0E2C', N'معاملات قانونية', 0, 180, 45),
    (N'3366AC17-13AE-501D-AE10-FDD46DDCEEBB', N'ادوات مكتبية', 0, 190, 46),
    (N'A05A9E0B-D45B-58C4-85BD-5743170654C1', N'فروقات عملة', 0, 200, 47),
    (N'6024674F-A34E-5D73-A39D-0772454B2E54', N'ديون معدومة', 0, 210, 48),
    (N'67EAB4BC-C1FA-510F-B17D-AA769E743CFD', N'مسحوبات الدكتور', 0, 220, 49),
    (N'DDD69C82-9B66-5C1D-900E-C17402C57586', N'مواصلات', 0, 230, 50),
    (N'9E393834-91D3-531E-A477-ED6A7E155C55', N'عمل اضافي', 0, 240, 51),
    (N'C8603A47-75A9-5B0C-912C-3275BC810C0A', N'مكافأة', 0, 250, 52),
    (N'CDF42B24-DF0D-5112-A1E2-A2FD9839056D', N'صيانة اراجيل', 0, 260, 53),
    (N'15C6B2B2-9283-57C4-B770-2DA0BB67D458', N'الشقة', 0, 270, 54),
    (N'6409B1C5-3BEE-5EAF-A8EC-5F185ACC6FD0', N'نفقات شاربل', 0, 280, 55),
    (N'AC245E90-2E07-52F7-98DB-3985B36B44AB', N'مسحوبات شاربل', 0, 290, 56)
) AS seed (DestinationID, Name, IsDefault, SortOrder, LegacySerial)
WHERE NOT EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations AS existing WHERE existing.DestinationID = seed.DestinationID OR existing.Name = seed.Name);

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'CashDrawer.Expense', N'تسجيل النفقات من الجرار', N'CashDrawer', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'CashDrawer.Expense');

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'CashDrawer.ViewExpected', N'رؤية قيمة الجرار المتوقعة', N'CashDrawer', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'CashDrawer.ViewExpected');

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission
    ON (permission.PermissionCode = N'CashDrawer.Expense' AND role.RoleCode IN (N'Admin', N'Supervisor'))
    OR (permission.PermissionCode = N'CashDrawer.ViewExpected' AND role.RoleCode = N'Admin')
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
