namespace XtraPOS.Api.Security;

/// <summary>
/// صلاحيات الموظف = صلاحيات دوره، مع ما فُعّل أو أُلغي له وحده من زر «صلاحيات» في إدارة المستخدمين
/// (جدول UserPermissionOverrides). نفس الاستعلام على الفرع وعلى المركز.
/// </summary>
public static class EffectivePermissions
{
    /// <summary>الصلاحيات التي تظهر في نافذة «صلاحيات» الموظف، بالترتيب.</summary>
    public static readonly IReadOnlyList<(string Code, string Name)> Toggleable =
    [
        (PermissionCodes.SalesViewProfit, "مشاهدة الأرباح"),
        (PermissionCodes.PayrollView, "الرواتب: عرض"),
        (PermissionCodes.PayrollPrepare, "الرواتب: إعداد الإضافات والخصميات"),
        (PermissionCodes.PayrollApprove, "الرواتب: اعتماد المستحقات"),
        (PermissionCodes.PayrollPay, "الرواتب: دفع الموظفين"),
        (PermissionCodes.PayrollAdvances, "الرواتب: السلف"),
        (PermissionCodes.PayrollSettings, "الرواتب: الإعدادات"),
        (PermissionCodes.PayrollAudit, "الرواتب: التواقيع والتدقيق"),
    ];

    public static bool IsToggleable(string? code) =>
        code is not null && Toggleable.Any(item => string.Equals(item.Code, code, StringComparison.Ordinal));

    /// <summary>
    /// عمود واحد اسمه Value، والمعامل @user. قبل ترحيل الجدول (قاعدة لم تُحدَّث بعد) يرجع صلاحيات الدور فقط.
    /// </summary>
    public const string Sql =
        """
        IF OBJECT_ID(N'dbo.UserPermissionOverrides', N'U') IS NULL
            SELECT DISTINCT permission.PermissionCode AS Value
            FROM dbo.UserRoles AS userRole
            JOIN dbo.Roles AS role ON role.RoleID = userRole.RoleID AND role.IsActive = 1
            JOIN dbo.RolePermissions AS rolePermission ON rolePermission.RoleID = role.RoleID
            JOIN dbo.Permissions AS permission ON permission.PermissionID = rolePermission.PermissionID AND permission.IsActive = 1
            WHERE userRole.UserID = @user;
        ELSE
            SELECT permission.PermissionCode AS Value
            FROM dbo.UserRoles AS userRole
            JOIN dbo.Roles AS role ON role.RoleID = userRole.RoleID AND role.IsActive = 1
            JOIN dbo.RolePermissions AS rolePermission ON rolePermission.RoleID = role.RoleID
            JOIN dbo.Permissions AS permission ON permission.PermissionID = rolePermission.PermissionID AND permission.IsActive = 1
            WHERE userRole.UserID = @user
              AND NOT EXISTS (
                  SELECT 1 FROM dbo.UserPermissionOverrides AS denied
                  WHERE denied.UserID = @user AND denied.PermissionCode = permission.PermissionCode AND denied.IsGranted = 0)
            UNION
            SELECT permission.PermissionCode
            FROM dbo.UserPermissionOverrides AS granted
            JOIN dbo.Permissions AS permission ON permission.PermissionCode = granted.PermissionCode AND permission.IsActive = 1
            WHERE granted.UserID = @user AND granted.IsGranted = 1;
        """;

    /// <summary>هل يرى الموظف الأرباح والتكلفة في المبيعات والتقارير. مدير النظام يرى كل شيء.</summary>
    public static bool CanSeeProfit(IReadOnlyCollection<string> codes) =>
        codes.Contains(PermissionCodes.SystemAdminister) || codes.Contains(PermissionCodes.SalesViewProfit);
}
