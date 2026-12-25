using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;
using XtraPOS.Api.Targets;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «أهداف البائعين» و«ملاحظات الزبائن» (المالك 19 ديسمبر 2026).
/// الضبط والتقرير والشكاوى: مدير النظام، المدير، المشرف (أو صلاحية مراجعة الجرار).
/// المؤشر في شاشة البيع وتسجيل ملاحظة زبون: من يبيع.
/// </summary>
public static class SalesTargetEndpoints
{
    public static void MapSalesTargetEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/seller-targets");
        group.MapGet("/", ConfigAsync);
        group.MapPost("/", SaveAsync);
        group.MapDelete("/{targetId:guid}", DeleteAsync);
        group.MapPut("/settings", SettingsAsync);
        group.MapGet("/items", ItemsAsync);
        group.MapGet("/progress", ProgressAsync);
        group.MapGet("/report", ReportAsync);

        var feedback = app.MapGroup("/api/customer-feedback");
        feedback.MapPost("/", CreateFeedbackAsync);
        feedback.MapGet("/", ListFeedbackAsync);
        feedback.MapPost("/{feedbackId:guid}/resolve", ResolveFeedbackAsync);
        feedback.MapGet("/alerts", FeedbackAlertsAsync);
    }

    public sealed record SettingsBody(string? EveningStart);

    public sealed record ResolveBody(string? Action);

    private static Task<IResult> ConfigAsync(HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, (actor, _) => targets.ConfigAsync(actor, cancellationToken), cancellationToken);

    private static Task<IResult> SaveAsync(SalesTargetsService.TargetRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, (actor, _) => targets.SaveTargetAsync(actor, body ?? new(), cancellationToken), cancellationToken);

    private static Task<IResult> DeleteAsync(Guid targetId, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, (actor, _) => targets.DeleteTargetAsync(actor, targetId, cancellationToken), cancellationToken);

    private static Task<IResult> SettingsAsync(SettingsBody? body, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, (actor, _) => targets.SaveEveningStartAsync(actor, body?.EveningStart, cancellationToken), cancellationToken);

    private static Task<IResult> ItemsAsync(string? q, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        SellerAsync(http, auth, permissions, _ => targets.SearchItemsAsync(q, cancellationToken), cancellationToken);

    private static Task<IResult> ProgressAsync(HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        SellerAsync(http, auth, permissions, actor => targets.ProgressAsync(actor, cancellationToken), cancellationToken);

    private static Task<IResult> ReportAsync(DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, async (actor, _) => await targets.ReportAsync(
            actor, from, to, cancellationToken, EffectivePermissions.CanSeeProfit(await permissions.GetPermissionCodesAsync(actor.UserId, cancellationToken))), cancellationToken);

    private static Task<IResult> CreateFeedbackAsync(SalesTargetsService.FeedbackRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        SellerAsync(http, auth, permissions, actor => targets.CreateFeedbackAsync(actor, body ?? new(), cancellationToken), cancellationToken);

    private static Task<IResult> ListFeedbackAsync(string? status, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, (actor, all) => targets.ListFeedbackAsync(actor, all, status, cancellationToken), cancellationToken);

    private static Task<IResult> ResolveFeedbackAsync(Guid feedbackId, ResolveBody? body, HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, (actor, all) => targets.ResolveFeedbackAsync(actor, feedbackId, body?.Action, all, cancellationToken), cancellationToken);

    /// <summary>شارة الشكاوى في الهيدر: للمدير والمشرف فقط؛ لغيرهما لا شارة (ليس خطأ، فالطلب دوري).</summary>
    private static async Task<IResult> FeedbackAlertsAsync(HttpContext http, AuthService auth, PermissionService permissions, SalesTargetsService targets, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var lead = await LeadKindAsync(current, permissions, cancellationToken);
        if (lead is null) return Results.Ok(new { available = false, open = 0, quality = 0, price = 0, latestAt = (DateTime?)null });
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (actor is null) return Results.Unauthorized();
        return Results.Ok(await targets.FeedbackAlertsAsync(actor, lead.Value, cancellationToken));
    }

    /// <summary>
    /// null = ليس مديراً ولا مشرفاً. true = يرى كل الفروع (مدير النظام والمدير)، false = فرعه فقط (المشرف).
    /// </summary>
    public static bool? LeadKind(IEnumerable<string> permissionCodes, IEnumerable<(string Code, string Name)> roles)
    {
        var codes = permissionCodes.ToHashSet(StringComparer.Ordinal);
        var list = roles.ToList();
        if (codes.Contains(PermissionCodes.SystemAdminister)
            || list.Any(role => role.Code is "Admin" or "Manager" || role.Name is "مدير" or "مدير النظام"))
        {
            return true;
        }

        if (codes.Contains("CashDrawer.Review") || list.Any(role => role.Code == "Supervisor" || role.Name == "مشرف")) return false;
        return null;
    }

    private static async Task<bool?> LeadKindAsync(CurrentUserResponse current, PermissionService permissions, CancellationToken cancellationToken)
    {
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        return LeadKind(codes, current.Roles.Select(role => (role.RoleCode, role.RoleName)));
    }

    internal static async Task<IResult> LeadAsync(
        HttpContext http, AuthService auth, PermissionService permissions, Func<PosDeviceContext, bool, Task<object>> action, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var lead = await LeadKindAsync(current, permissions, cancellationToken);
        if (lead is null) return Results.Json(new { message = "هذه الشاشة للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (actor is null) return Results.Unauthorized();
        return await RunAsync(() => action(actor, lead.Value));
    }

    internal static async Task<IResult> SellerAsync(
        HttpContext http, AuthService auth, PermissionService permissions, Func<PosDeviceContext, Task<object>> action, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains(PermissionCodes.PosSell)
            && LeadKind(codes, current.Roles.Select(role => (role.RoleCode, role.RoleName))) is null)
        {
            return Results.Json(new { message = "ليست لديك صلاحية البيع." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (actor is null) return Results.Unauthorized();
        return await RunAsync(() => action(actor));
    }

    private static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (InventoryException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }
}
