using System.Globalization;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «التدقيق والمراجعة ← حركات الجرار»: للمشرف والمدير (صلاحية مراجعة الجرد). قراءة وتصدير فقط.
/// </summary>
public static class CashDrawerMovementsEndpoints
{
    public static void MapCashDrawerMovementsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/cash-drawer/movements", ListAsync);
        app.MapGet("/api/cash-drawer/movements/export", ExportAsync);
        app.MapPost("/api/cash-drawer/movements/reject", RejectAsync);
    }

    private static async Task<IResult> ListAsync(
        DateOnly? from,
        DateOnly? to,
        Guid? branchId,
        Guid? stationId,
        string? kind,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CashDrawerMovementsService movements,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var (start, end) = CashBudgetReviewEndpoints.Days(from, to);
        try
        {
            return Results.Ok(await movements.ListAsync(caller.Context!, caller.ManageAll, Filter(start, end, branchId, stationId, kind), cancellationToken));
        }
        catch (CashDrawerMovementsException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> ExportAsync(
        DateOnly? from,
        DateOnly? to,
        Guid? branchId,
        Guid? stationId,
        string? kind,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CashDrawerMovementsService movements,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var (start, end) = CashBudgetReviewEndpoints.Days(from, to);
        IReadOnlyList<CashDrawerMovementItem> items;
        CashDrawerMovementsSummary summary;
        string source;
        string point;
        try
        {
            (items, summary, source, point) = await movements.ExportAsync(caller.Context!, caller.ManageAll, Filter(start, end, branchId, stationId, kind), cancellationToken);
        }
        catch (CashDrawerMovementsException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }

        var zone = SalesInquiryEndpoints.BusinessZone();
        string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
        var headers = new[] { "التاريخ", "النوع", "من / إلى / الوجهة", "الأثر على الجرار", "منها وصولات", "الحالة", "الملاحظة", "الموظف", "المرجع" };
        var rows = items.Select(item => (IReadOnlyList<string>)new[]
        {
            TimeZoneInfo.ConvertTimeFromUtc(item.At, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            CashDrawerMovementsService.KindText(item),
            item.Counterpart,
            item.Counted ? Money(item.Amount) : $"({Money(item.Amount)}) لا يمس الجرار",
            item.Receipts == 0m ? "" : Money(item.Receipts),
            CashDrawerMovementsService.StatusText(item),
            item.Note ?? "",
            item.UserName,
            item.Reference ?? "",
        }).ToList();
        var meta = new List<string>
        {
            "حركات الجرار",
            $"النقطة: {point}",
            $"الفترة: {start:yyyy-MM-dd} — {end:yyyy-MM-dd}",
            $"المصدر: {(source == "central" ? "الإدارة المركزية" : "هذا الفرع")}",
            $"وارد {Money(summary.TotalIn)} — صادر {Money(summary.TotalOut)} — الصافي {Money(summary.Net)} (منه وصولات {Money(summary.ReceiptsNet)})",
        };
        var bytes = SalesInquiryEndpoints.Workbook(meta, headers, rows);
        var fileName = $"حركات-الجرار-{start:yyyyMMdd}-{end:yyyyMMdd}.xlsx";
        http.Response.Headers["X-Export-File-Name"] = Uri.EscapeDataString(fileName);
        return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
    }

    private static async Task<IResult> RejectAsync(
        RejectBody? body,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CashDrawerMovementsService movements,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null || body.Id == Guid.Empty)
        {
            return Results.Json(new { message = "الحركة غير موجودة." }, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Ok(await movements.RejectAsync(caller.Context!, caller.ManageAll, body.Kind, body.Id, body.Reason, cancellationToken));
        }
        catch (CashDrawerMovementsException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private sealed class RejectBody
    {
        public string? Kind { get; set; }
        public Guid Id { get; set; }
        public string? Reason { get; set; }
    }

    private static CashDrawerMovementsFilter Filter(DateOnly start, DateOnly end, Guid? branchId, Guid? stationId, string? kind)
    {
        var (startUtc, endUtc) = SalesInquiryLocal.LocalDayBounds(start, end, SalesInquiryEndpoints.BusinessZone());
        return new CashDrawerMovementsFilter(startUtc, endUtc, branchId, stationId, kind);
    }

    private static async Task<(IResult? Result, PosDeviceContext? Context, bool ManageAll)> CallerAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword)
        {
            return (Results.Unauthorized(), null, false);
        }

        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        var manageAll = AuditReviewAccess.IsFullReviewer(current, codes);
        if (!manageAll && !codes.Contains(PermissionCodes.CashDrawerReview, StringComparer.Ordinal))
        {
            return (Results.Forbid(), null, false);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null, false) : (null, context, manageAll);
    }
}
