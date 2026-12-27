using System.Globalization;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Purchases;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «الفواتير والتجار ← الدفعات»: قراءة وتصدير فقط، بصلاحية Purchases.Manage.
/// دفعات التجار لكل من يفتح الشاشة (كما في «رصيد التاجر»). النفقات والمرتجعات والميزانيات والتحويلات:
/// كل الفروع للمدير والمشرف، وفرعه فقط لمن عنده مراجعة الجرار.
/// </summary>
public static class PaymentRegisterEndpoints
{
    public static void MapPaymentRegisterEndpoints(this WebApplication app)
    {
        app.MapGet("/api/purchases/payments/register", ([AsParameters] Query query, HttpContext http, AuthService auth, PermissionService permissions, PaymentRegisterService service, CancellationToken token) =>
            RunAsync(http, auth, permissions, token, async (actor, access) => Results.Ok(await service.ListAsync(actor, access, query.Filter(), token))));
        app.MapGet("/api/purchases/payments/register/export", ([AsParameters] Query query, HttpContext http, AuthService auth, PermissionService permissions, PaymentRegisterService service, CancellationToken token) =>
            RunAsync(http, auth, permissions, token, async (actor, access) =>
            {
                var filter = query.Filter();
                return Export(http, filter, await service.ReadAsync(actor, access, filter, token));
            }));
    }

    public sealed class Query
    {
        public DateOnly? From { get; set; }
        public DateOnly? To { get; set; }
        public string? DateBy { get; set; }
        public string? Kind { get; set; }
        public string? Method { get; set; }
        public string? Cheque { get; set; }
        public string? Bank { get; set; }
        public string? Branch { get; set; }
        public string? Point { get; set; }
        public string? User { get; set; }
        public string? Status { get; set; }
        public string? Due { get; set; }
        public string? Search { get; set; }
        public decimal? Min { get; set; }
        public decimal? Max { get; set; }

        public PaymentRegisterFilter Filter()
        {
            var (from, to) = CashBudgetReviewEndpoints.Days(From, To);
            return new PaymentRegisterFilter(from, to)
            {
                DateBy = DateBy, Kind = Kind, Method = Method, Cheque = Cheque, Bank = Bank, Branch = Branch, Point = Point,
                User = User, Status = Status, Due = Due, Search = Search, Min = Min, Max = Max,
            };
        }
    }

    private static IResult Export(HttpContext http, PaymentRegisterFilter filter, PaymentRegisterService.Register register)
    {
        var zone = SalesInquiryEndpoints.BusinessZone();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
        string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
        string Day(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        var headers = new[]
        {
            "تاريخ الدفع", "النوع", "المدفوع له", "المبلغ", "الطريقة", "رقم الشيك", "البنك", "الاستحقاق", "الحالة",
            "الفواتير", "المستلم", "الفرع", "النقطة", "نفّذها", "المرجع", "الملاحظة", "سبب الإلغاء",
        };
        var rows = register.Items.Select(item => (IReadOnlyList<string>)new[]
        {
            Day(item.Date),
            PaymentRegisterRules.KindText(item.Kind),
            item.Party,
            Money(item.Amount),
            PaymentRegisterRules.MethodText(item.Method),
            item.ChequeNumber ?? "",
            item.BankName ?? "",
            Day(item.DueDate),
            PaymentRegisterRules.StatusText(item, today),
            string.Join("، ", item.Invoices.Select(line => $"{line.InvoiceNumber?.ToString(CultureInfo.InvariantCulture) ?? "؟"} ({Money(line.Amount)})")),
            item.ReceiverName ?? "",
            item.BranchName ?? "",
            item.Point ?? "",
            item.UserName ?? "",
            item.Reference ?? "",
            item.Note ?? item.ChequeSource ?? "",
            item.CancelReason ?? "",
        }).ToList();
        var summary = register.Summary;
        var everyPeriod = SupplierPaymentRules.CleanChequeNumber(filter.Cheque).Length > 0;
        var meta = new List<string>
        {
            "الدفعات",
            everyPeriod
                ? $"رقم الشيك: {filter.Cheque} (كل الفترات)"
                : $"الفترة: {Day(filter.From)} — {Day(filter.To)} ({(filter.DateBy == PaymentRegisterRules.DateByDue ? "حسب استحقاق الشيك" : "حسب تاريخ الدفع")})",
            $"إجمالي المدفوع {Money(summary.Total)}: نقدي {Money(summary.Cash)}، شيكات {Money(summary.Cheques)}، شيكات خارجية {Money(summary.ExternalCheques)}",
            $"منه شيكات لم تستحق بعد {Money(summary.Upcoming)} ({summary.UpcomingCount})",
            $"حركات داخلية خارج الإجمالي {Money(summary.Internal)} ({summary.InternalCount})",
            $"ملغاة خارج الإجمالي {Money(summary.Cancelled)} ({summary.CancelledCount})",
        };
        if (register.ReadTruncated) meta.Add("تنبيه: الفترة كبيرة ولم تُقرأ كلها. ضيّق الفترة.");
        var fileName = $"الدفعات-{filter.From:yyyyMMdd}-{filter.To:yyyyMMdd}.xlsx";
        http.Response.Headers["X-Export-File-Name"] = Uri.EscapeDataString(fileName);
        return Results.File(SalesInquiryEndpoints.Workbook(meta, headers, rows), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
    }

    private static async Task<IResult> RunAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken,
        Func<PosDeviceContext, PaymentRegisterAccess, Task<IResult>> action)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains(PurchaseEndpoints.Manage))
        {
            return Results.Json(new { message = "ليست لديك صلاحية للفواتير والتجار." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        var all = AuditReviewAccess.IsFullReviewer(current, codes);
        var access = new PaymentRegisterAccess(all, all || codes.Contains(PermissionCodes.CashDrawerReview), all || CashExpenseService.MaySeeSalaryAdvance(current));
        try
        {
            return await action(context, access);
        }
        catch (PurchaseException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (InventoryException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }
}
