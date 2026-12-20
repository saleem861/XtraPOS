namespace XtraPOS.Api.Security;

/// <summary>
/// «التدقيق والمراجعة» (الأخطاء، النفقات، الميزانيات، حركات الجرار): صلاحيات كاملة للمدير وللمشرف.
/// المشرف (دور Supervisor) يرى كل الفروع ويختار الفرع، ويعكس ويرفض مثل المدير (طلب المالك 20 ديسمبر 2026).
/// </summary>
public static class AuditReviewAccess
{
    public static bool IsFullReviewer(CurrentUserResponse user, IReadOnlyCollection<string> codes) =>
        codes.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)
        || user.Roles.Any(role => role.RoleCode is RoleCodes.Admin or RoleCodes.Supervisor);
}
