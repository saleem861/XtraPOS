using System.Globalization;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «التدقيق والمراجعة ← الميزانيات»: للمشرف والمدير (صلاحية مراجعة الجرد). المدير يرى كل الفروع، والمشرف فرعه.
/// «عكس الميزانية» يحتاج أيضاً صلاحية تسجيل الميزانيات (أو إدارة النظام). لا يوجد حذف.
/// </summary>
public static class CashBudgetReviewEndpoints
{
    public static void MapCashBudgetReviewEndpoints(this WebApplication app)
    {
        app.MapGet("/api/cash-budgets/review", ListAsync);
        app.MapGet("/api/cash-budgets/review/export", ExportAsync);
        app.MapPost("/api/cash-budgets/{budgetId:guid}/reverse", ReverseAsync);
    }

    private static async Task<IResult> ListAsync(
        DateOnly? from,
        DateOnly? to,
        Guid? branchId,
        Guid? stationId,
        Guid? destinationId,
        Guid? userId,
        string? status,
        string? search,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CashBudgetReviewService review,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var filter = Filter(from, to, branchId, stationId, destinationId, userId, status, search);
        return await RunAsync(() => review.ListAsync(caller.Context!, caller.ManageAll, caller.CanReverse, filter, cancellationToken));
    }

    private static async Task<IResult> ExportAsync(
        DateOnly? from,
        DateOnly? to,
        Guid? branchId,
        Guid? stationId,
        Guid? destinationId,
        Guid? userId,
        string? status,
        string? search,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CashBudgetReviewService review,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var (start, end) = Days(from, to);
        var filter = Filter(start, end, branchId, stationId, destinationId, userId, status, search);
        var (items, summary, source) = await review.ExportAsync(caller.Context!, caller.ManageAll, filter, cancellationToken);
        var zone = SalesInquiryEndpoints.BusinessZone();
        string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
        var headers = new[] { "التاريخ", "الفرع", "النقطة", "وجهة الميزانية", "المبلغ", "الملاحظة", "الموظف", "الحالة" };
        var rows = items.Select(item => (IReadOnlyList<string>)new[]
        {
            TimeZoneInfo.ConvertTimeFromUtc(item.PaidAt, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            item.BranchName ?? "",
            item.StationNumber is int number ? $"{number} {item.StationName}" : "",
            item.Destination,
            Money(item.Amount),
            item.Note ?? "",
            item.UserName,
            item.ReversalOf is not null ? "قيد عكس" : item.ReversedBy is not null ? "معكوسة" : "فعّالة",
        }).ToList();
        var meta = new List<string>
        {
            "الميزانيات",
            $"الفترة: {start:yyyy-MM-dd} — {end:yyyy-MM-dd}",
            $"المصدر: {(source == "central" ? "الإدارة المركزية" : "هذا الفرع")}",
            $"عدد الميزانيات: {summary.Count} — المجموع {Money(summary.Total)} — المعكوس {Money(summary.Reversed)} — الصافي {Money(summary.Net)}",
        };
        var bytes = SalesInquiryEndpoints.Workbook(meta, headers, rows);
        var fileName = $"الميزانيات-{start:yyyyMMdd}-{end:yyyyMMdd}.xlsx";
        http.Response.Headers["X-Export-File-Name"] = Uri.EscapeDataString(fileName);
        return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
    }

    private static async Task<IResult> ReverseAsync(
        Guid budgetId,
        ReverseBody? body,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CashBudgetReviewService review,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (!caller.CanReverse) return Results.Json(new { message = "عكس الميزانيات للمشرف والمدير فقط." }, statusCode: StatusCodes.Status403Forbidden);
        return await RunAsync(() => review.ReverseAsync(caller.Context!, caller.ManageAll, budgetId, body?.Reason, cancellationToken));
    }

    /// <summary>الافتراض: اليوم (بتوقيت المحل). الفترة لا تتجاوز سنة.</summary>
    public static (DateOnly From, DateOnly To) Days(DateOnly? from, DateOnly? to)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SalesInquiryEndpoints.BusinessZone()));
        var start = from ?? to ?? today;
        var end = to ?? start;
        if (end < start) (start, end) = (end, start);
        if (end.DayNumber - start.DayNumber > 366) start = end.AddDays(-366);
        return (start, end);
    }

    private static CashBudgetReviewFilter Filter(DateOnly? from, DateOnly? to, Guid? branchId, Guid? stationId, Guid? destinationId, Guid? userId, string? status, string? search)
    {
        var (start, end) = Days(from, to);
        var (startUtc, endUtc) = SalesInquiryLocal.LocalDayBounds(start, end, SalesInquiryEndpoints.BusinessZone());
        return new CashBudgetReviewFilter(startUtc, endUtc, branchId, stationId, destinationId, userId, status, search);
    }

    private static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (CashBudgetException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<(IResult? Result, PosDeviceContext? Context, bool ManageAll, bool CanReverse)> CallerAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword)
        {
            return (Results.Unauthorized(), null, false, false);
        }

        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        var manageAll = codes.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);
        if (!manageAll && !codes.Contains(PermissionCodes.CashDrawerReview, StringComparer.Ordinal))
        {
            return (Results.Forbid(), null, false, false);
        }

        var canReverse = manageAll || codes.Contains(PermissionCodes.CashDrawerBudget, StringComparer.Ordinal);
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null, false, false) : (null, context, manageAll, canReverse);
    }

    private sealed class ReverseBody
    {
        public string? Reason { get; set; }
    }
}
