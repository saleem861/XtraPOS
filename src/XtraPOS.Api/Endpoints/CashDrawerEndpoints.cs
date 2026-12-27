using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

public static class CashDrawerEndpoints
{
    public static void MapCashDrawerEndpoints(this WebApplication app)
    {
        app.MapGet("/api/cash-drawer/context", ContextAsync);
        app.MapPost("/api/cash-drawer/counts", SubmitAsync);
        app.MapPost("/api/cash-drawer/counts/{countId:guid}/justification", JustifyAsync);
        app.MapGet("/api/cash-drawer/counts/{countId:guid}/shift-report", ShiftReportAsync);
        app.MapGet("/api/cash-drawer/denominations", DenominationsAsync);
        app.MapPost("/api/cash-drawer/denominations", SaveDenominationAsync);
        app.MapGet("/api/cash-drawer/settings", SettingsAsync);
        app.MapPost("/api/cash-drawer/settings", SaveSettingsAsync);
        app.MapGet("/api/cash-drawer/reviews", ReviewAsync);
        app.MapGet("/api/cash-drawer/reviews/{countId:guid}", DetailAsync);
        app.MapPost("/api/cash-drawer/reviews/{countId:guid}/decision", DecideAsync);
        app.MapGet("/api/cash-transfers", TransfersAsync);
        app.MapGet("/api/cash-transfers/destinations", DestinationsAsync);
        app.MapGet("/api/cash-transfers/reasons", TransferReasonsAsync);
        app.MapGet("/api/cash-transfers/incoming-count", IncomingCountAsync);
        app.MapGet("/api/cash-transfers/points", PointSwitchesAsync);
        app.MapPut("/api/cash-transfers/points", SavePointSwitchAsync);
        app.MapPost("/api/cash-transfers", SendTransferAsync);
        app.MapPost("/api/cash-transfers/{transferId:guid}/accept", AcceptTransferAsync);
        app.MapPost("/api/cash-transfers/{transferId:guid}/reject", RejectTransferAsync);
        app.MapGet("/api/cash-expenses", ExpensesAsync);
        app.MapPost("/api/cash-expenses", AddExpenseAsync);
        app.MapPost("/api/cash-expenses/destinations", AddExpenseDestinationAsync);
        app.MapGet("/api/cash-budgets", BudgetsAsync);
        app.MapPost("/api/cash-budgets", AddBudgetAsync);
        app.MapPost("/api/cash-budgets/destinations", AddBudgetDestinationAsync);
        app.MapPost("/api/cash-budgets/{budgetId:guid}/approve", ApproveBudgetAsync);
    }

    // ---------------------------------------------------------------- الميزانية (بديل BudgetsFormArabic)

    private static async Task<IResult> BudgetsAsync(HttpContext http, AuthService auth, PermissionService permissions, CashBudgetService budgets, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerBudget, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        var canApprove = current is not null && await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CashDrawerBudgetApprove, cancellationToken);
        var canAddDestination = CashExpenseService.MayAddDestination(await auth.GetCurrentAsync(http, cancellationToken));
        return await BudgetResultAsync(() => budgets.ScreenAsync(actor.Context!, canApprove, canAddDestination, cancellationToken));
    }

    private static async Task<IResult> AddBudgetAsync(ExpenseBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashBudgetService budgets, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerBudget, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await BudgetResultAsync(() => budgets.AddBudgetAsync(
            actor.Context!,
            body?.RequestId ?? Guid.Empty,
            body?.DestinationId ?? Guid.Empty,
            body?.Amount,
            body?.Note,
            cancellationToken,
            body?.ReceiptsAmount));
    }

    private static async Task<IResult> AddBudgetDestinationAsync(DestinationBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashBudgetService budgets, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerBudget, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        if (!CashExpenseService.MayAddDestination(await auth.GetCurrentAsync(http, cancellationToken)))
        {
            return Results.Json(new { message = CashExpenseService.AddDestinationForbidden }, statusCode: StatusCodes.Status403Forbidden);
        }

        return await BudgetResultAsync(() => budgets.AddDestinationAsync(body?.Name, cancellationToken));
    }

    private static async Task<IResult> ApproveBudgetAsync(Guid budgetId, HttpContext http, AuthService auth, PermissionService permissions, CashBudgetService budgets, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerBudgetApprove, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await BudgetResultAsync(() => budgets.ApproveAsync(actor.Context!, budgetId, cancellationToken));
    }

    private static async Task<IResult> BudgetResultAsync(Func<Task<object>> action)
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

    private static async Task<IResult> ExpensesAsync(HttpContext http, AuthService auth, PermissionService permissions, CashExpenseService expenses, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerExpense, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        return await ExpenseResultAsync(() => expenses.ScreenAsync(
            actor.Context!,
            CashExpenseService.MaySeeSalaryAdvance(current),
            CashExpenseService.MayAddDestination(current),
            cancellationToken));
    }

    private static async Task<IResult> AddExpenseAsync(ExpenseBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashExpenseService expenses, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerExpense, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        var seeSalaryAdvance = CashExpenseService.MaySeeSalaryAdvance(await auth.GetCurrentAsync(http, cancellationToken));
        return await ExpenseResultAsync(() => expenses.AddExpenseAsync(
            actor.Context!,
            body?.RequestId ?? Guid.Empty,
            body?.DestinationId ?? Guid.Empty,
            body?.Amount,
            body?.Note,
            seeSalaryAdvance,
            body?.EmployeeId,
            cancellationToken));
    }

    private static async Task<IResult> AddExpenseDestinationAsync(DestinationBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashExpenseService expenses, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerExpense, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        if (!CashExpenseService.MayAddDestination(await auth.GetCurrentAsync(http, cancellationToken)))
        {
            return Results.Json(new { message = CashExpenseService.AddDestinationForbidden }, statusCode: StatusCodes.Status403Forbidden);
        }

        return await ExpenseResultAsync(() => expenses.AddDestinationAsync(body?.Name, cancellationToken));
    }

    private static async Task<IResult> ExpenseResultAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (CashExpenseException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> TransfersAsync(HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerTransfer, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await TransferResultAsync(() => transfers.ListAsync(actor.Context!, cancellationToken));
    }

    /// <summary>إشارة الهيدر: عدد ومجموع المبالغ المعلقة للاستلام في هذه النقطة. قراءة محلية فقط (السحب من المركز يقوم به CashTransferRelayWorker).</summary>
    private static async Task<IResult> IncomingCountAsync(HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerTransfer, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return Results.Ok(await transfers.IncomingCountAsync(actor.Context!, cancellationToken));
    }

    private static async Task<IResult> DestinationsAsync(HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerTransfer, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return Results.Ok(await transfers.DestinationsAsync(actor.Context!, cancellationToken));
    }

    /// <summary>«سبب التحويل»: أسماء وجهات الإنفاق لمن يحوّل المال (الكاشير لا يملك صلاحية النفقات).</summary>
    private static async Task<IResult> TransferReasonsAsync(HttpContext http, AuthService auth, PermissionService permissions, CashExpenseService expenses, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerTransfer, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        // «سلفة على الراتب الشهري» للمدير والمشرف فقط (طلب المالك 23 ديسمبر 2026).
        var seesSalaryAdvance = CashExpenseService.MaySeeSalaryAdvance(await auth.GetCurrentAsync(http, cancellationToken));
        return await ExpenseResultAsync(() => expenses.TransferReasonsAsync(seesSalaryAdvance, cancellationToken));
    }

    /// <summary>«نقاط إرسال واستقبال المال» في الإعدادات: لمن يضبط الجرار (المدير والمشرف).</summary>
    private static async Task<IResult> PointSwitchesAsync(HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerConfigure, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await TransferResultAsync(() => transfers.PointSwitchesAsync(actor.Context!, cancellationToken));
    }

    private static async Task<IResult> SavePointSwitchAsync(PointSwitchBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerConfigure, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await TransferResultAsync(() => transfers.SavePointSwitchAsync(
            actor.Context!,
            body?.BranchId ?? Guid.Empty,
            body?.StationNumber ?? 0,
            body?.CanSend ?? false,
            body?.CanReceive ?? false,
            cancellationToken));
    }

    private static async Task<IResult> SendTransferAsync(TransferBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerTransfer, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await TransferResultAsync(() => transfers.SendAsync(
            actor.Context!,
            body?.RequestId ?? Guid.Empty,
            body?.ToStationId ?? Guid.Empty,
            body?.Amount,
            body?.ConfirmAmount,
            body?.Note,
            cancellationToken,
            body?.ReceiptsAmount,
            body?.ConfirmReceiptsAmount));
    }

    private static async Task<IResult> AcceptTransferAsync(Guid transferId, HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerTransfer, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await TransferResultAsync(() => transfers.AcceptAsync(actor.Context!, transferId, cancellationToken));
    }

    private static async Task<IResult> RejectTransferAsync(Guid transferId, RejectBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashTransferService transfers, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerTransfer, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return await TransferResultAsync(() => transfers.RejectAsync(actor.Context!, transferId, body?.Reason, cancellationToken));
    }

    private static async Task<IResult> TransferResultAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (CashTransferException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> ContextAsync(HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerCount, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        object? transferSummary = null;
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        var canSpend = current is not null && await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CashDrawerExpense, cancellationToken);
        var canSeeExpected = current is not null && await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CashDrawerViewExpected, cancellationToken);
        var canBudget = current is not null && await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CashDrawerBudget, cancellationToken);
        if (current is not null && await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CashDrawerTransfer, cancellationToken))
        {
            try
            {
                transferSummary = await http.RequestServices.GetRequiredService<CashTransferService>().SummaryAsync(actor.Context!, cancellationToken);
            }
            catch (Microsoft.Data.SqlClient.SqlException)
            {
                // شاشة الجرد تعمل حتى لو تعذر ملخص التحويلات.
            }
        }

        return Results.Ok(await drawer.ContextAsync(actor.Context!, cancellationToken, transferSummary, canSpend, canSeeExpected, canBudget));
    }

    private static async Task<IResult> SubmitAsync(CountBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerCount, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        try
        {
            var lines = (body?.Lines ?? []).Select(line => (line.DenominationId, line.Quantity)).ToArray();
            return Results.Ok(await drawer.SubmitAsync(actor.Context!, body?.ParentCountId, lines, body?.Justification, cancellationToken, body?.DeferredAmount ?? 0m, body?.CardAmount ?? 0m, body?.Finish ?? true, body?.CountType));
        }
        catch (CashDrawerException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (Microsoft.Data.SqlClient.SqlException exception)
        {
            // كان يعود 500 بلا نص فلا يظهر للكاشير شيء عند «تأكيد العد». الآن يظهر سبب الخطأ.
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CashDrawer").LogError(exception, "Cash drawer count failed.");
            return Results.Json(
                new { message = "تعذر حفظ الجرد: " + SalesInquiryLocal.SqlFailure(exception.Number, exception.Message) },
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidCastException or FormatException or NullReferenceException)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CashDrawer").LogError(exception, "Cash drawer count failed.");
            return Results.Json(
                new { message = "تعذر حفظ الجرد: " + exception.GetType().Name + " " + exception.Message },
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> JustifyAsync(Guid countId, JustificationBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerCount, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        try
        {
            return Results.Ok(await drawer.JustifyAsync(actor.Context!, countId, body?.Justification, cancellationToken));
        }
        catch (CashDrawerException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    /// <summary>تقرير الشيفت: الموظف يرى تقرير جرده، والمراجع (التدقيق والمراجعة) يرى أي تقرير.</summary>
    private static async Task<IResult> ShiftReportAsync(Guid countId, HttpContext http, AuthService auth, PermissionService permissions, CashShiftReportService reports, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerCount, cancellationToken);
        if (actor.Result is not null)
        {
            actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerReview, cancellationToken);
            if (actor.Result is not null) return actor.Result;
        }

        var current = await auth.GetCurrentAsync(http, cancellationToken);
        var reviewer = current is not null && await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CashDrawerReview, cancellationToken);
        try
        {
            return Results.Ok(await reports.ReportAsync(countId, reviewer ? null : actor.Context!.UserId, cancellationToken));
        }
        catch (CashDrawerException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (Microsoft.Data.SqlClient.SqlException exception)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CashDrawer").LogError(exception, "Shift report failed.");
            return Results.Json(new { message = "تعذر قراءة تقرير الشيفت: " + SalesInquiryLocal.SqlFailure(exception.Number, exception.Message) }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> DenominationsAsync(bool? activeOnly, HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var code = activeOnly == true ? PermissionCodes.CashDrawerCount : PermissionCodes.CashDrawerConfigure;
        var actor = await RequireAsync(http, auth, permissions, code, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return Results.Ok(await drawer.DenominationsAsync(activeOnly == true, cancellationToken));
    }

    private static async Task<IResult> SaveDenominationAsync(DenominationBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerConfigure, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        try
        {
            var saved = await drawer.SaveDenominationAsync(body?.DenominationId, body?.UnitValue ?? 0m, body?.DisplayName ?? "", body?.SortOrder ?? 0, body?.IsActive ?? true, cancellationToken);
            return Results.Ok(saved);
        }
        catch (CashDrawerException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> SettingsAsync(HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerConfigure, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return Results.Ok(await drawer.SettingsAsync(cancellationToken));
    }

    private static async Task<IResult> SaveSettingsAsync(SettingsBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerConfigure, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        try
        {
            return Results.Ok(await drawer.SaveSettingsAsync(body?.CardsEnabled ?? false, cancellationToken));
        }
        catch (Microsoft.Data.SqlClient.SqlException)
        {
            return Results.Json(new { message = "تعذر حفظ الخيار. حدّث قاعدة البيانات ثم أعد المحاولة." }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> ReviewAsync(
        Guid? branchId,
        Guid? stationId,
        Guid? userId,
        DateTime? dateFrom,
        DateTime? dateTo,
        string? status,
        string? decision,
        string? countType,
        int? attempt,
        int? skip,
        int? take,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CashDrawerService drawer,
        CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerReview, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        return Results.Ok(await drawer.ReviewAsync(branchId, stationId, userId, dateFrom, dateTo, status, decision, skip ?? 0, take ?? 50, cancellationToken, countType, attempt));
    }

    private static async Task<IResult> DetailAsync(Guid countId, HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerReview, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        try
        {
            return Results.Ok(await drawer.DetailAsync(countId, cancellationToken));
        }
        catch (CashDrawerException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> DecideAsync(Guid countId, DecisionBody? body, HttpContext http, AuthService auth, PermissionService permissions, CashDrawerService drawer, CancellationToken cancellationToken)
    {
        var actor = await RequireAsync(http, auth, permissions, PermissionCodes.CashDrawerReview, cancellationToken);
        if (actor.Result is not null) return actor.Result;
        try
        {
            return Results.Ok(await drawer.DecideAsync(actor.Context!, countId, body?.DecisionCode ?? "", body?.Note ?? "", cancellationToken));
        }
        catch (CashDrawerException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<(IResult? Result, PosDeviceContext? Context)> RequireAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        string permission,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword)
        {
            return (Results.Unauthorized(), null);
        }

        if (!await permissions.HasPermissionAsync(current.UserId, permission, cancellationToken))
        {
            return (Results.Forbid(), null);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null) : (null, context);
    }

    private sealed class CountBody
    {
        public Guid? ParentCountId { get; set; }
        public string? Justification { get; set; }
        public List<CountLineBody> Lines { get; set; } = [];

        public decimal DeferredAmount { get; set; }

        public decimal CardAmount { get; set; }

        /// <summary>false في العد الثاني = اعرض النتيجة دون حفظ؛ true = احفظ.</summary>
        public bool Finish { get; set; } = true;

        /// <summary>Periodic | ShiftReceive | ShiftEnd (الفارغ = دوري).</summary>
        public string? CountType { get; set; }
    }

    private sealed class JustificationBody
    {
        public string? Justification { get; set; }
    }

    private sealed class CountLineBody
    {
        public Guid DenominationId { get; set; }
        public int Quantity { get; set; }
    }

    private sealed class DenominationBody
    {
        public Guid? DenominationId { get; set; }
        public decimal UnitValue { get; set; }
        public string DisplayName { get; set; } = "";
        public int SortOrder { get; set; }
        public bool IsActive { get; set; } = true;
    }

    private sealed class SettingsBody
    {
        public bool CardsEnabled { get; set; }
    }

    private sealed class TransferBody
    {
        public Guid RequestId { get; set; }
        public Guid ToStationId { get; set; }
        public decimal? Amount { get; set; }
        public decimal? ConfirmAmount { get; set; }
        /// <summary>«نقد ووصولات»: Amount = النقد، وهذان للوصولات (اختياريان).</summary>
        public decimal? ReceiptsAmount { get; set; }
        public decimal? ConfirmReceiptsAmount { get; set; }
        public string? Note { get; set; }
    }

    private sealed class ExpenseBody
    {
        public Guid RequestId { get; set; }
        public Guid DestinationId { get; set; }
        public decimal? Amount { get; set; }
        /// <summary>النفقة فقط: الموظف المستفيد من سلفة أو مكافأة أو عمل إضافي.</summary>
        public Guid? EmployeeId { get; set; }
        /// <summary>الميزانية فقط: جزء الوصولات (اختياري)؛ Amount = النقد.</summary>
        public decimal? ReceiptsAmount { get; set; }
        public string? Note { get; set; }
    }

    private sealed class DestinationBody
    {
        public string? Name { get; set; }
    }

    private sealed class PointSwitchBody
    {
        public Guid BranchId { get; set; }
        public int StationNumber { get; set; }
        public bool CanSend { get; set; }
        public bool CanReceive { get; set; }
    }

    private sealed class RejectBody
    {
        public string? Reason { get; set; }
    }

    private sealed class DecisionBody
    {
        public string DecisionCode { get; set; } = "";
        public string Note { get; set; } = "";
    }
}
