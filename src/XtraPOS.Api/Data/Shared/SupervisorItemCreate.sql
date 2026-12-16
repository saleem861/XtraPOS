-- المشرف يضيف صنفاً جديداً ويوقفه/يعيده، مثل المدير (طلب المالك 16 ديسمبر 2026).
-- Items.Create يفتح أيضاً «قوائم الأصناف» في الواجهة. التكلفة وتكلفة المخزن تبقى كما هي.
-- إضافة صفوف صلاحيات فقط، آمن للتشغيل مرة ثانية.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission
    ON permission.PermissionCode IN (N'Items.Create', N'Items.Deactivate')
WHERE role.RoleCode = N'Supervisor'
  AND NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
