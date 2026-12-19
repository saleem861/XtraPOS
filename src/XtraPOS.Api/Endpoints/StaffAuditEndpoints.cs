using XtraPOS.Api.Audit;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «التدقيق والمراجعة ← تقييم الموظفين»: للمشرف والمدير (صلاحية مراجعة الجرد). المدير يرى كل الفروع ويعتمد العلامة،
/// والمشرف يسجّل فحوص فرعه. كل البيانات على المركز.
/// </summary>
public static class StaffAuditEndpoints
{
    public static void MapStaffAuditEndpoints(this WebApplication app)
    {
        app.MapGet("/api/staff-audit/setup", SetupAsync);
        app.MapGet("/api/staff-audit/checks", ChecksAsync);
        app.MapGet("/api/staff-audit/overview", OverviewAsync);
        app.MapPost("/api/staff-audit/checks", CreateAsync);
        app.MapPut("/api/staff-audit/checks/{checkId:guid}", UpdateAsync);
        app.MapGet("/api/staff-audit/checks/{checkId:guid}/history", HistoryAsync);
        app.MapPost("/api/staff-audit/approve", ApproveAsync);
    }

    private static async Task<IResult> SetupAsync(HttpContext http, AuthService auth, PermissionService permissions, StaffAuditService audit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        return caller.Result ?? await RunAsync(() => audit.SetupAsync(caller.Context!, caller.ManageAll, cancellationToken));
    }

    private static async Task<IResult> ChecksAsync(Guid? employeeId, string? role, string? month, Guid? branchId, HttpContext http, AuthService auth, PermissionService permissions, StaffAuditService audit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        return caller.Result ?? await RunAsync(() => audit.ChecksAsync(caller.Context!, caller.ManageAll, employeeId ?? Guid.Empty, role, month, branchId, cancellationToken));
    }

    private static async Task<IResult> OverviewAsync(string? month, Guid? branchId, HttpContext http, AuthService auth, PermissionService permissions, StaffAuditService audit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        return caller.Result ?? await RunAsync(() => audit.OverviewAsync(caller.Context!, caller.ManageAll, month, branchId, cancellationToken));
    }

    private static async Task<IResult> CreateAsync(StaffAuditService.CheckRequest? body, HttpContext http, AuthService auth, PermissionService permissions, StaffAuditService audit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.BadRequest(new { message = "بيانات الفحص مطلوبة." });
        return await RunAsync(() => audit.SaveAsync(caller.Context!, caller.ManageAll, null, body, cancellationToken));
    }

    private static async Task<IResult> UpdateAsync(Guid checkId, StaffAuditService.CheckRequest? body, HttpContext http, AuthService auth, PermissionService permissions, StaffAuditService audit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.BadRequest(new { message = "بيانات الفحص مطلوبة." });
        return await RunAsync(() => audit.SaveAsync(caller.Context!, caller.ManageAll, checkId, body, cancellationToken));
    }

    private static async Task<IResult> HistoryAsync(Guid checkId, HttpContext http, AuthService auth, PermissionService permissions, StaffAuditService audit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        return caller.Result ?? await RunAsync(() => audit.HistoryAsync(caller.Context!, caller.ManageAll, checkId, cancellationToken));
    }

    private static async Task<IResult> ApproveAsync(StaffAuditService.ApproveRequest? body, HttpContext http, AuthService auth, PermissionService permissions, StaffAuditService audit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.BadRequest(new { message = "اختر الموظف والشهر." });
        return await RunAsync(() => audit.ApproveAsync(caller.Context!, caller.ManageAll, body, cancellationToken));
    }

    private static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (StaffAuditException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<(IResult? Result, PosDeviceContext? Context, bool ManageAll)> CallerAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (Results.Unauthorized(), null, false);
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        var manageAll = codes.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);
        if (!manageAll && !codes.Contains(PermissionCodes.CashDrawerReview, StringComparer.Ordinal))
        {
            return (Results.Json(new { message = "تقييم الموظفين للمشرف والمدير فقط." }, statusCode: StatusCodes.Status403Forbidden), null, false);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null, false) : (null, context, manageAll);
    }
}
