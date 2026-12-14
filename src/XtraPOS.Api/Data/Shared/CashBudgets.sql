-- Budgets (ميزانية) paid out of the cash drawer: cash taken from the drawer to a destination such as the bank.
-- Replaces the legacy BudgetsFormArabic (button «ميزانية» in CashDrawerFormArabic), BudgetDestinationsFormArabic
-- and BudgetsApprovingFormArabic («تدقيق الميزانيات»).
-- CashBudgetDestinations: the allowed destinations. Central master data: a destination added on any branch is pushed
--   to XtraPOS_Central and every branch pulls it (same DestinationID everywhere). Seeded from the legacy
--   saleemPOSDB.dbo.BudgetDestinations (البنك, Serial 3, default) plus «الشقة» used in legacy Budgets rows; fixed IDs.
-- CashBudgets: one row per budget. It leaves the drawer at once (subtracted from the expected amount of its cash
--   session) and is copied to central by the cash drawer sync (RelayedAt NULL = not copied yet).
--   Approved = the manager's audit (legacy Budgets.Approved), set once, never undone; re-copied to central.
-- No foreign keys to branches, stations, devices or users on purpose (central relay must never stop on FK 547).
-- Same file on the branch database and on XtraPOS_Central (branch 074, central 064). Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashBudgetDestinations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashBudgetDestinations
    (
        DestinationID uniqueidentifier NOT NULL CONSTRAINT PK_CashBudgetDestinations PRIMARY KEY,
        Name nvarchar(100) NOT NULL,
        IsDefault bit NOT NULL CONSTRAINT DF_CashBudgetDestinations_IsDefault DEFAULT (0),
        SortOrder int NOT NULL CONSTRAINT DF_CashBudgetDestinations_SortOrder DEFAULT (0),
        IsActive bit NOT NULL CONSTRAINT DF_CashBudgetDestinations_IsActive DEFAULT (1),
        LegacySerial int NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_CashBudgetDestinations_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt datetime2(3) NOT NULL CONSTRAINT DF_CashBudgetDestinations_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CashBudgetDestinations_Name' AND object_id = OBJECT_ID(N'dbo.CashBudgetDestinations'))
    CREATE UNIQUE INDEX UX_CashBudgetDestinations_Name ON dbo.CashBudgetDestinations (Name);

IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashBudgets
    (
        BudgetID uniqueidentifier NOT NULL CONSTRAINT PK_CashBudgets PRIMARY KEY,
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
        PaidAt datetime2(0) NOT NULL,
        Approved bit NOT NULL CONSTRAINT DF_CashBudgets_Approved DEFAULT (0),
        ApprovedByUserID uniqueidentifier NULL,
        ApprovedByName nvarchar(150) NULL,
        ApprovedAt datetime2(0) NULL,
        RelayedAt datetime2(0) NULL,
        CONSTRAINT CK_CashBudgets_Amount CHECK (Amount > 0)
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashBudgets_Session' AND object_id = OBJECT_ID(N'dbo.CashBudgets'))
    CREATE INDEX IX_CashBudgets_Session ON dbo.CashBudgets (CashSessionID) INCLUDE (Amount, PaidAt);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashBudgets_Station' AND object_id = OBJECT_ID(N'dbo.CashBudgets'))
    CREATE INDEX IX_CashBudgets_Station ON dbo.CashBudgets (POSStationID, PaidAt DESC);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CashBudgets_Relay' AND object_id = OBJECT_ID(N'dbo.CashBudgets'))
    CREATE INDEX IX_CashBudgets_Relay ON dbo.CashBudgets (RelayedAt, PaidAt);

INSERT INTO dbo.CashBudgetDestinations (DestinationID, Name, IsDefault, SortOrder, LegacySerial)
SELECT seed.DestinationID, seed.Name, seed.IsDefault, seed.SortOrder, seed.LegacySerial
FROM (VALUES
    (N'1F69A951-BA98-5036-BA38-F0F6C93B2911', N'البنك', 1, 10, 3),
    (N'0658B7F9-639C-50C0-A71A-F3DCC0D017A9', N'الشقة', 0, 20, NULL)
) AS seed (DestinationID, Name, IsDefault, SortOrder, LegacySerial)
WHERE NOT EXISTS (SELECT 1 FROM dbo.CashBudgetDestinations AS existing WHERE existing.DestinationID = seed.DestinationID OR existing.Name = seed.Name);

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'CashDrawer.Budget', N'تسجيل الميزانية من الجرار', N'CashDrawer', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'CashDrawer.Budget');

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'CashDrawer.BudgetApprove', N'تدقيق الميزانيات', N'CashDrawer', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'CashDrawer.BudgetApprove');

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission
    ON (permission.PermissionCode = N'CashDrawer.Budget' AND role.RoleCode IN (N'Admin', N'Supervisor'))
    OR (permission.PermissionCode = N'CashDrawer.BudgetApprove' AND role.RoleCode = N'Admin')
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
