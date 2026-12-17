-- «صلاحيات» لكل موظف في إدارة المستخدمين (طلب المالك 17 ديسمبر 2026).
-- أول صلاحية: «مشاهدة الأرباح» (Sales.ViewProfit). افتراضياً لدور المدير والمشرف كما كان من قبل.
-- جدول UserPermissionOverrides يحفظ ما يخالف الدور فقط لكل موظف: IsGranted = 1 تفعيل، 0 إلغاء.
-- إضافة فقط (صف صلاحية + منح للأدوار + جدول جديد)، آمن للتشغيل مرة ثانية.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'Sales.ViewProfit', N'مشاهدة الأرباح', N'Sales', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'Sales.ViewProfit');

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission ON permission.PermissionCode = N'Sales.ViewProfit'
WHERE role.RoleCode IN (N'Admin', N'Supervisor', N'Manager')
  AND NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);

IF OBJECT_ID(N'dbo.UserPermissionOverrides', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UserPermissionOverrides
    (
        UserID uniqueidentifier NOT NULL,
        PermissionCode nvarchar(100) NOT NULL,
        IsGranted bit NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_UserPermissionOverrides_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByUserID uniqueidentifier NULL,
        CONSTRAINT PK_UserPermissionOverrides PRIMARY KEY (UserID, PermissionCode),
        CONSTRAINT FK_UserPermissionOverrides_Users FOREIGN KEY (UserID) REFERENCES dbo.Users (UserID)
    );
END;
