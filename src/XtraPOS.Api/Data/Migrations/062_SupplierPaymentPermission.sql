-- Supplier payments (phase 2 of purchase invoices): the permission to reverse a supplier payment.
-- Paying a supplier uses Purchases.Manage (migration 060). Reversal is a separate permission, given to Admin by default.
-- The payments themselves live only on XtraPOS_Central (central migration 051).
-- Adds one permission row and its Admin grant. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), N'Purchases.ReversePayment', N'إلغاء دفعة تاجر', N'Purchases', 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'Purchases.ReversePayment');

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission ON permission.PermissionCode = N'Purchases.ReversePayment'
WHERE role.RoleCode = N'Admin'
  AND NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
