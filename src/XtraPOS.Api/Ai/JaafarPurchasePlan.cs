using System.Data;
using System.Globalization;
using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Endpoints;

namespace XtraPOS.Api.Ai;

/// <summary>التزام: دفعة مخططة. Ledger أسماؤه في كشف التجار، فارغة = لا يُتابع. Since: تُحسب دفعاته من هذا اليوم (إن دُفع مثله قبل الخطة بقليل).</summary>
public sealed record PlanDue(string Label, decimal Amount, IReadOnlyList<string>? Ledger = null, DateOnly? Since = null);

/// <summary>Income: ما يُتوقع أن يدخل السيولة بعد اليوم. Target: مبيعات اليوم المتوقعة كلها، تُقارن بالفعلية.</summary>
public sealed record PlanDay(DateOnly Date, decimal Income, IReadOnlyList<PlanDue>? Dues = null, decimal? Target = null);

public sealed record PlanLine(string Item, decimal Quantity, string Unit, decimal Amount, string? Number = null, decimal? Stock = null, decimal? DailySales = null);

public sealed record PlanOrder(DateOnly Date, string Supplier, IReadOnlyList<PlanLine> Lines, IReadOnlyList<string>? Ledger = null);

/// <summary>الخطة كما تُحفظ في PurchasePlans.Body.</summary>
public sealed record PurchasePlan(string Title, decimal OpeningCash, IReadOnlyList<PlanDay> Days, IReadOnlyList<PlanOrder> Orders, string? Notes = null);

/// <summary>حركة تاجر من كشفه: Invoiced ما سُجّل من فواتيره، و Paid ما دُفع له.</summary>
public sealed record PlanEntry(string Supplier, DateOnly Date, decimal Invoiced, decimal Paid);

/// <summary>Paid: ما دُفع فعلاً لأصحاب الالتزام، و null = لا يُتابع.</summary>
public sealed record PlanDueView(string Label, decimal Amount, decimal? Paid);

/// <summary>Sales: مبيعات اليوم الفعلية كلها حتى الآن، و null ليوم لم يأت. Opening و Closing من أرقام الخطة وحدها.</summary>
public sealed record PlanDayView(DateOnly Date, decimal Opening, decimal Due, decimal Purchases, decimal Income, decimal Closing, decimal? Target, decimal? Sales, IReadOnlyList<PlanDueView> Dues);

public sealed record PlanOrderView(DateOnly Date, string Supplier, decimal Amount, IReadOnlyList<PlanLine> Lines);

/// <summary>مجموع التاجر في الخطة كلها مقابل ما سُجّل منذ أول يوم فيها. null = لا يُتابع.</summary>
public sealed record PlanSupplierView(string Supplier, decimal Planned, decimal? Invoiced, decimal? Paid);

public sealed record PurchasePlanView(string Title, string? Notes, DateOnly From, DateOnly To, DateOnly Today, DateTime UpdatedAt,
    IReadOnlyList<PlanDayView> Days, IReadOnlyList<PlanOrderView> Orders, IReadOnlyList<PlanSupplierView> Suppliers);

/// <summary>
/// خطة الشراء داخل «جعفر» (طلب المالك 2 يناير 2027): الخطة تُحفظ على المركز، وبجانبها ما حصل فعلاً من كشف التجار والمبيعات.
/// لمدير النظام ولمن فُتحت له كل البيانات، لأن فيها النقد والتكلفة.
/// </summary>
public static class JaafarPurchasePlan
{
    public const string Name = "purchase_plan";
    public const string None = "لا توجد خطة شراء محفوظة.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly Tool Tool = new()
    {
        Name = Name,
        Description = "خطة الشراء الحالية: النقد والالتزامات والمشتريات لكل يوم، وطلبية كل تاجر بأصنافها وكمياتها، وبجانبها ما سُجّل فعلاً من فواتير ودفعات ومبيعات منذ بدايتها. استعملها لكل سؤال عن الخطة: شو نطلب اليوم، كم علينا ندفع، شو انشرى منها وشو باقي.",
        InputSchema = new() { Properties = new Dictionary<string, JsonElement>() },
    };

    public static async Task<bool> ExistsAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.PurchasePlans WHERE BusinessID = @business) THEN 1 ELSE 0 END;", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    public static async Task<PurchasePlanView?> ReadAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        PurchasePlan plan;
        DateTime updatedAt;
        await using (var command = new SqlCommand("SELECT TOP (1) Body, CreatedAt FROM dbo.PurchasePlans WHERE BusinessID = @business ORDER BY PlanID DESC;", central))
        {
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            plan = Parse(reader.GetString(0));
            updatedAt = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
        }

        var today = JaafarAccess.Today();
        var entries = await EntriesAsync(central, businessId, plan.Days[0].Date, plan.Days[^1].Date, cancellationToken);
        var sales = new Dictionary<DateOnly, decimal>();
        foreach (var day in plan.Days.Where(day => day.Date <= today))
        {
            sales[day.Date] = (await SalesInquiryEndpoints.BranchSalesAsync(central, businessId, day.Date, day.Date, cancellationToken)).Sum(branch => branch.Sales);
        }

        return View(plan, entries, sales, today, updatedAt);
    }

    public static PurchasePlan Parse(string body)
    {
        try
        {
            if (JsonSerializer.Deserialize<PurchasePlan>(body, Json) is { Title: not null, Days.Count: > 0, Orders: not null } plan)
            {
                return plan with { Days = plan.Days.OrderBy(day => day.Date).ToList(), Orders = plan.Orders.OrderBy(order => order.Date).ToList() };
            }
        }
        catch (JsonException)
        {
            // يُقال للسائل إن الخطة لا تُقرأ.
        }

        throw new AiAssistantException("الخطة المحفوظة غير صالحة للقراءة.");
    }

    public static PurchasePlanView View(PurchasePlan plan, IReadOnlyCollection<PlanEntry> entries, IReadOnlyDictionary<DateOnly, decimal> sales, DateOnly today, DateTime updatedAt)
    {
        decimal? Sum(IReadOnlyList<string>? ledger, DateOnly? since, Func<PlanEntry, decimal> value) => ledger is not { Count: > 0 } ? null
            : entries.Where(entry => ledger.Contains(entry.Supplier) && (since is null || entry.Date >= since)).Sum(value);

        var orders = plan.Orders.Select(order => new PlanOrderView(order.Date, order.Supplier, order.Lines.Sum(line => line.Amount), order.Lines)).ToList();
        var days = new List<PlanDayView>();
        var cash = plan.OpeningCash;
        foreach (var day in plan.Days)
        {
            var dues = (day.Dues ?? []).Select(due => new PlanDueView(due.Label, due.Amount, Sum(due.Ledger, due.Since, entry => entry.Paid))).ToList();
            var (due, purchases) = (dues.Sum(item => item.Amount), orders.Where(order => order.Date == day.Date).Sum(order => order.Amount));
            var closing = cash - due - purchases;
            days.Add(new(day.Date, cash, due, purchases, day.Income, closing, day.Target, sales.TryGetValue(day.Date, out var sold) ? sold : null, dues));
            cash = closing + day.Income;
        }

        var suppliers = plan.Orders.GroupBy(order => order.Supplier).Select(group =>
        {
            var ledger = group.SelectMany(order => order.Ledger ?? []).Distinct().ToList();
            return new PlanSupplierView(group.Key, group.Sum(order => order.Lines.Sum(line => line.Amount)), Sum(ledger, null, entry => entry.Invoiced), Sum(ledger, null, entry => entry.Paid));
        }).ToList();
        return new(plan.Title, plan.Notes, days[0].Date, days[^1].Date, today, updatedAt, days, orders, suppliers);
    }

    public static async Task<string> RunAsync(SqlConnection central, AiCaller caller, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(central, caller.BusinessId, cancellationToken) is { } view ? Text(view) : None;
        }
        catch (SqlException)
        {
            throw new AiAssistantException("تعذرت القراءة من المركز.");
        }
    }

    public static string Text(PurchasePlanView view)
    {
        var lines = new List<string>
        {
            $"{view.Title}: من {Date(view.From)} إلى {Date(view.To)}. اليوم {Date(view.Today)}{(view.Today > view.To ? " (انتهت مدة الخطة)" : "")}.",
            "CashStart و CashEnd و Income (ما يدخل السيولة بعد اليوم) و ExpectedSales توقعات الخطة. ActualSales كل مبيعات اليوم (ومنها الدين والفيزا). «غير معروف» = لا يُتابع في كشف التجار.",
        };
        if (!string.IsNullOrWhiteSpace(view.Notes)) lines.Add("ملاحظات: " + view.Notes);
        lines.Add("Day|CashStart|Dues|Purchases|CashEnd|Income|ExpectedSales|ActualSales");
        lines.AddRange(view.Days.Select(day => string.Join('|', Date(day.Date), Money(day.Opening), Money(day.Due), Money(day.Purchases), Money(day.Closing), Money(day.Income), day.Target is { } target ? Money(target) : "", day.Sales is { } sold ? Money(sold) : "")));
        lines.Add("الالتزامات");
        lines.Add("Day|Due|Amount|PaidSincePlanStart");
        lines.AddRange(view.Days.SelectMany(day => day.Dues.Select(due => $"{Date(day.Date)}|{AiAssistantService.Cell(due.Label)}|{Money(due.Amount)}|{Known(due.Paid)}")));
        lines.Add("التجار: المخطط مقابل المسجل منذ بداية الخطة (الفاتورة قد تكون لبضاعة غير المخططة)");
        lines.Add("Supplier|Planned|Invoiced|Paid");
        lines.AddRange(view.Suppliers.Select(supplier => $"{AiAssistantService.Cell(supplier.Supplier)}|{Money(supplier.Planned)}|{Known(supplier.Invoiced)}|{Known(supplier.Paid)}"));
        lines.Add("الطلبيات (Stock رصيد الفرعين يوم إعداد الخطة، والرصيد الآن من item_stock)");
        lines.Add("Day|Supplier|ItemNumber|Item|Quantity|Unit|Amount|Stock|DailySales");
        lines.AddRange(view.Orders.SelectMany(order => order.Lines.Select(line => string.Join('|', Date(order.Date), AiAssistantService.Cell(order.Supplier), line.Number, AiAssistantService.Cell(line.Item),
            Money(line.Quantity), line.Unit, Money(line.Amount), line.Stock is { } stock ? Money(stock) : "", line.DailySales is { } daily ? Money(daily) : ""))));
        return string.Join('\n', lines);
    }

    private static async Task<List<PlanEntry>> EntriesAsync(SqlConnection central, Guid businessId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT SupplierName, EntryDate, SUM(CASE WHEN EntryType IN (N'Invoice', N'InvoiceReversal') THEN Amount ELSE 0 END),
                   SUM(CASE WHEN EntryType IN (N'Payment', N'PaymentReversal') THEN -Amount ELSE 0 END)
            FROM dbo.SupplierLedger
            WHERE BusinessID = @business AND EntryDate >= @from AND EntryDate <= @to
            GROUP BY SupplierName, EntryDate;
            """, central) { CommandTimeout = 60 };
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@from", SqlDbType.Date).Value = from.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@to", SqlDbType.Date).Value = to.ToDateTime(TimeOnly.MinValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var entries = new List<PlanEntry>();
        while (await reader.ReadAsync(cancellationToken)) entries.Add(new(reader.GetString(0), DateOnly.FromDateTime(reader.GetDateTime(1)), reader.GetDecimal(2), reader.GetDecimal(3)));
        return entries;
    }

    private static string Known(decimal? value) => value is { } number ? Money(number) : "غير معروف";

    private static string Money(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
