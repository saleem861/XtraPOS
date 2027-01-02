using System.Data;
using System.Globalization;
using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Ai;

/// <summary>
/// الموظف المسموح له: فرع الجهاز الذي دخل عليه (كما في الشاشات) وصلاحياته.
/// FullData: فتح له المالك قراءة كل البيانات (2 يناير 2027)؛ الطلبات تبقى على فرعه وبموافقة المدير.
/// Lead كما في شاشة «متابعة المهمات»: null ليس مسؤولاً، و false مشرف على الفروع المسموحة له، و true مدير يرى كل الفروع.
/// </summary>
public sealed record JaafarStaff(Guid BranchId, string BranchName, bool CanCommand, IReadOnlyCollection<string> Permissions, bool? Lead = null, bool FullData = false)
{
    public bool Can(string permission) => Permissions.Contains(permission);

    /// <summary>طلب الموظف يخص فرعه: كميته، أو تحويل منه أو إليه.</summary>
    public void CheckOrder(JaafarOrder order)
    {
        if (order.Kind == JaafarKinds.Quantity && order.BranchId != BranchId) throw new AiAssistantException($"الموظف يطلب تصحيح كمية في فرعه «{BranchName}» فقط.");
        if (order.Kind == JaafarKinds.Transfer && order.BranchId != BranchId && order.ToBranchId != BranchId) throw new AiAssistantException($"الموظف يطلب تحويلاً من فرعه «{BranchName}» أو إليه فقط.");
    }
}

/// <summary>
/// أدوات «جعفر» للموظف: أسئلة محددة كتبناها نحن على فرعه وعلى نفسه، ولا تقرأ عمود تكلفة أو ربح أو راتب.
/// لا استعلام حر: حصر جملة يكتبها النموذج بفرع واحد لا يُضمن. إلا من فُتحت له كل البيانات (FullData): له أدوات القراءة التي للمدير.
/// </summary>
public static class JaafarStaffTools
{
    public const int MaxDays = 366;
    private const string Nothing = "(لا شيء)";
    private const string TransfersManage = "Transfers.Manage";

    private static readonly Tool ItemInfo = Make("item_info", "سعر بيع صنف وكميته في فرع الموظف. ابحث برقم الصنف أو جزء من اسمه.", new() { ["item"] = Text("رقم الصنف أو جزء من اسمه") }, "item");

    private static readonly Tool BranchSales = Make("branch_sales", "مبيعات فرع الموظف في فترة (أيام محلية)، مجموعة أو موزعة. حسب الصنف: أعلى 30 صنفاً بالمبلغ.",
        new()
        {
            ["from"] = Text("yyyy-MM-dd"), ["to"] = Text("yyyy-MM-dd"),
            ["by"] = JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "total", "day", "employee", "item" } }),
            ["item"] = Text("مع by=item فقط: رقم صنف أو جزء من اسمه لحصر النتيجة (اختياري)"),
        }, "from", "to", "by");

    private static readonly Tool MyAttendance = Make("my_attendance", "أوقات دخول الموظف نفسه وخروجه في فترة.", new() { ["from"] = Text("yyyy-MM-dd"), ["to"] = Text("yyyy-MM-dd") }, "from", "to");

    private static readonly Tool MyTasks = Make("my_tasks", "مهام الموظف نفسه ومهام فرعه الجماعية في يوم. لا تعرض المهام المسجلة باسم زملائه.", new() { ["day"] = Text("yyyy-MM-dd") }, "day");

    private static readonly Tool StaffTasks = Make("staff_tasks",
        "سجل المهمات اليومية لموظفي كل الفروع التي يشرف عليها، في يوم. بلا employee: ملخص لكل موظف. مع employee: مهامه واحدة واحدة. من عمود Attended «لا» لم يسجل دوامه ذلك اليوم، فلا تعتبر مهامه تقصيراً.",
        new() { ["day"] = Text("yyyy-MM-dd"), ["employee"] = Text("اسم الموظف أو جزء منه (اختياري)"), ["branch"] = Text("اسم الفرع أو جزء منه (اختياري)") }, "day");

    private static readonly Tool Transfers = Make("branch_transfers", "تحويلات البضاعة من فرع الموظف وإليه في فترة، بأصنافها وكمياتها.", new() { ["from"] = Text("yyyy-MM-dd"), ["to"] = Text("yyyy-MM-dd") }, "from", "to");

    /// <summary>الأدوات المتاحة لهذا الموظف: ما لا صلاحية له فيه من شاشته لا أداة له هنا.</summary>
    public static IReadOnlyList<Tool> For(JaafarStaff staff)
    {
        var tools = new List<Tool>();
        if (staff.FullData)
        {
            tools.AddRange([ItemInfo, AiAssistantService.ItemStock, AiAssistantService.SalesTotals, JaafarHours.Tool, JaafarPurchasePlan.Tool, JaafarBriefings.Tool, StaffTasks, AiAssistantService.DescribeTable, AiAssistantService.RunSelect]);
            if (staff.CanCommand) tools.AddRange(JaafarTools.All.Where(tool => MayAsk(staff, tool.Name)));
            return tools;
        }

        if (staff.Can(PermissionCodes.PosSell) || staff.Can(PermissionCodes.ItemsView)) tools.Add(ItemInfo);
        if (staff.Can(PermissionCodes.PosSell)) tools.Add(BranchSales);
        tools.Add(MyAttendance);
        tools.Add(MyTasks);
        if (staff.Lead is not null) tools.Add(StaffTasks);
        if (staff.Can(TransfersManage)) tools.Add(Transfers);
        if (staff.CanCommand) tools.AddRange(JaafarTools.All.Where(tool => MayAsk(staff, tool.Name)));
        return tools;
    }

    /// <summary>عكس النفقات وتوزيع المهام تبقى للمدير. والبطاقة التي تعرض بيانات زبون أو رصيد فرع آخر لمن يراها في شاشتها.</summary>
    private static bool MayAsk(JaafarStaff staff, string tool) => tool switch
    {
        "propose_quantity" or "propose_price" => true,
        "propose_transfer" => staff.Can(PermissionCodes.ItemsView) || staff.Can(TransfersManage),
        "propose_special_price" => staff.Can(PermissionCodes.CustomersView),
        "propose_credit_limit" => staff.Can(PermissionCodes.CreditView),
        _ => false,
    };

    public static async Task<string> RunAsync(SqlConnection central, AiCaller caller, JaafarStaff staff, string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken cancellationToken)
    {
        try
        {
            switch (name)
            {
                case "item_info":
                    return await ItemInfoAsync(central, staff, Arg(input, "item"), cancellationToken);
                case "branch_sales":
                {
                    var (from, to) = Period(input);
                    return await BranchSalesAsync(central, caller, staff, from, to, Arg(input, "by"), Arg(input, "item"), cancellationToken);
                }
                case "my_attendance":
                {
                    var (from, to) = Period(input);
                    return await TableAsync(central, "WorkDate|Branch|In|Out",
                        """
                        SELECT TOP (100) WorkDate, BranchName, InAt, OutAt FROM dbo.StaffAttendance
                        WHERE BusinessID = @business AND EmployeeID = @user AND Voided = 0 AND WorkDate >= @from AND WorkDate <= @to ORDER BY InAt;
                        """,
                        reader => $"{Day(reader.GetDateTime(0))}|{reader.GetString(1)}|{Local(reader.GetDateTime(2))}|{(reader.IsDBNull(3) ? "لم يخرج بعد" : Local(reader.GetDateTime(3)))}",
                        cancellationToken, ("@business", caller.BusinessId), ("@user", caller.UserId), ("@from", from.ToDateTime(TimeOnly.MinValue)), ("@to", to.ToDateTime(TimeOnly.MinValue)));
                }
                case "my_tasks":
                {
                    var tasks = await TableAsync(central, "Title|Status|Due|Late",
                        """
                        SELECT TOP (100) Title, Status, DueAt, Late FROM dbo.DailyTaskItems
                        WHERE BusinessID = @business AND WorkDate = @day AND Status <> N'Void' AND (EmployeeID = @user OR (EmployeeID IS NULL AND BranchID = @branch))
                        ORDER BY SortOrder, DueAt;
                        """,
                        reader => $"{AiAssistantService.Cell(reader.GetString(0))}|{reader.GetString(1)}|{(reader.IsDBNull(2) ? "" : Local(reader.GetDateTime(2)))}|{(reader.GetBoolean(3) ? "متأخرة" : "")}",
                        cancellationToken, ("@business", caller.BusinessId), ("@user", caller.UserId), ("@branch", staff.BranchId), ("@day", Date(input, "day").ToDateTime(TimeOnly.MinValue)));
                    return tasks.EndsWith(Nothing, StringComparison.Ordinal) ? "لا مهام باسم الموظف نفسه ولا مهام جماعية لفرعه في هذا اليوم. مهام زملائه، إن وُجدت، لا تظهر هنا." : tasks;
                }
                case "staff_tasks" when staff.FullData || staff.Lead is not null:
                    return await StaffTasksAsync(central, caller, staff.FullData || staff.Lead == true, Date(input, "day"), Arg(input, "employee"), Arg(input, "branch"), cancellationToken);
                case "branch_transfers":
                {
                    var (from, to) = Period(input);
                    var (start, end) = SalesInquiryLocal.LocalDayBounds(from, to, SalesInquiryEndpoints.BusinessZone());
                    return await TableAsync(central, "Number|From|To|Status|Created|Item|Quantity|Received",
                        """
                        SELECT TOP (100) transfer.TransferNumber, sender.BranchName, receiver.BranchName, transfer.Status, transfer.CreatedAt,
                               ISNULL(line.ItemName, N'') + N' (' + line.ItemNumber + N')', line.Quantity, line.ReceivedQuantity
                        FROM dbo.StockTransfers AS transfer
                        JOIN dbo.StockTransferLines AS line ON line.TransferID = transfer.TransferID
                        JOIN dbo.Branches AS sender ON sender.BranchID = transfer.FromBranchID
                        JOIN dbo.Branches AS receiver ON receiver.BranchID = transfer.ToBranchID
                        WHERE transfer.BusinessID = @business AND (transfer.FromBranchID = @branch OR transfer.ToBranchID = @branch)
                          AND transfer.CreatedAt >= @from AND transfer.CreatedAt < @to
                        ORDER BY transfer.CreatedAt DESC, line.LineNumber;
                        """,
                        reader => string.Join('|', reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Local(reader.GetDateTime(4)), AiAssistantService.Cell(reader.GetString(5)), AiAssistantService.Cell(reader.GetValue(6)), AiAssistantService.Cell(reader.GetValue(7))),
                        cancellationToken, ("@business", caller.BusinessId), ("@branch", staff.BranchId), ("@from", start), ("@to", end));
                }
                default:
                    throw new AiAssistantException("أداة غير معروفة.");
            }
        }
        catch (SqlException)
        {
            throw new AiAssistantException("تعذرت القراءة من المركز.");
        }
    }

    /// <summary>نطاق شاشة «متابعة المهمات» نفسه: المشرف على الفروع المفعّلة له، لا فرع جهازه وحده.</summary>
    private static async Task<string> StaffTasksAsync(SqlConnection central, AiCaller caller, bool all, DateOnly day, string employee, string branch, CancellationToken cancellationToken)
    {
        if (employee.Length > 100 || branch.Length > 100) throw new AiAssistantException("الاسم طويل.");
        (string, object)[] scope = [("@business", caller.BusinessId), ("@actor", caller.UserId), ("@all", all), ("@day", day.ToDateTime(TimeOnly.MinValue)), ("@employee", employee), ("@branch", branch)];
        var source =
            $"""
             FROM dbo.DailyTaskItems AS item
             OUTER APPLY (SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.StaffAttendance AS work WHERE work.BusinessID = item.BusinessID AND work.EmployeeID = item.EmployeeID
                                                   AND work.WorkDate = item.WorkDate AND work.Voided = 0) THEN 1 ELSE 0 END AS Yes) AS attended
             WHERE item.BusinessID = @business AND item.WorkDate = @day AND item.Status <> N'Void'
               AND (@all = 1 OR item.BranchID IN (SELECT access.BranchID FROM dbo.UserBranchAccess AS access WHERE access.UserID = @actor AND access.IsActive = 1))
               AND (@employee = N'' OR {JaafarOrders.Plain("item.EmployeeName")} LIKE N'%' + {JaafarOrders.Plain("@employee")} + N'%')
               AND (@branch = N'' OR {JaafarOrders.Plain("item.BranchName")} LIKE N'%' + {JaafarOrders.Plain("@branch")} + N'%')
             """;
        static string Who(SqlDataReader reader) =>
            $"{AiAssistantService.Cell(reader.GetString(0))}|{(reader.IsDBNull(1) ? "جماعية" : AiAssistantService.Cell(reader.GetString(1)))}|{(reader.IsDBNull(1) ? "" : reader.GetInt32(2) == 1 ? "نعم" : "لا")}";

        var found = employee.Length == 0
            ? await TableAsync(central, "Branch|Employee|Attended|Tasks|Done|DoneLate|Unable|NotDone",
                $"""
                 SELECT TOP (100) item.BranchName, item.EmployeeName, attended.Yes, COUNT(*), SUM(CASE WHEN item.Status = N'Done' THEN 1 ELSE 0 END),
                        SUM(CASE WHEN item.Status = N'Done' AND item.Late = 1 THEN 1 ELSE 0 END), SUM(CASE WHEN item.Status = N'Unable' THEN 1 ELSE 0 END),
                        SUM(CASE WHEN item.Status IN (N'Pending', N'Draft') THEN 1 ELSE 0 END)
                 {source}
                 GROUP BY item.BranchName, item.EmployeeID, item.EmployeeName, attended.Yes ORDER BY item.BranchName, item.EmployeeName;
                 """,
                reader => $"{Who(reader)}|{string.Join('|', Enumerable.Range(3, 5).Select(reader.GetInt32))}", cancellationToken, scope)
            : await TableAsync(central, "Branch|Employee|Attended|Title|Status|Due|Finished|Late|Reason",
                $"""
                 SELECT TOP (150) item.BranchName, item.EmployeeName, attended.Yes, item.Title, item.Status, item.DueAt, item.FinishedAt, item.Late, item.Reason
                 {source}
                 ORDER BY item.BranchName, item.EmployeeName, item.SortOrder, item.DueAt;
                 """,
                reader => string.Join('|', Who(reader), AiAssistantService.Cell(reader.GetString(3)), reader.GetString(4), reader.IsDBNull(5) ? "" : Local(reader.GetDateTime(5)),
                    reader.IsDBNull(6) ? "" : Local(reader.GetDateTime(6)), reader.GetBoolean(7) ? "متأخرة" : "", AiAssistantService.Cell(reader.GetValue(8))), cancellationToken, scope);
        return found.EndsWith(Nothing, StringComparison.Ordinal) ? "لا مهام مسجلة بهذا اليوم والاسم في الفروع التي يشرف عليها." : found;
    }

    private static Task<string> ItemInfoAsync(SqlConnection central, JaafarStaff staff, string item, CancellationToken cancellationToken)
    {
        if (item.Length is 0 or > 100) throw new AiAssistantException("اكتب رقم الصنف أو اسمه.");
        return TableAsync(central, "ItemNumber|ItemName|Price|Quantity",
            $"""
             SELECT TOP (10) item.ItemNumber, item.ItemName, price.Price, stock.OnHandQuantity
             FROM dbo.Items AS item
             LEFT JOIN dbo.BranchStockSnapshots AS stock ON stock.ItemID = item.ItemID AND stock.BranchID = @branch AND stock.IsQuantityInitialized = 1
             OUTER APPLY (SELECT TOP (1) entry.Price FROM dbo.ItemPrices AS entry JOIN dbo.PriceTypes AS kind ON kind.PriceTypeID = entry.PriceTypeID
                          WHERE entry.ItemID = item.ItemID AND kind.PriceCode = @code AND entry.IsActive = 1) AS price
             WHERE item.IsActive = 1 AND (item.ItemNumber = @text OR {JaafarOrders.Plain("item.ItemName")} LIKE N'%' + {JaafarOrders.Plain("@text")} + N'%')
             ORDER BY CASE WHEN item.ItemNumber = @text THEN 0 ELSE 1 END, item.ItemName;
             """,
            reader => $"{reader.GetString(0)}|{AiAssistantService.Cell(reader.GetString(1))}|{AiAssistantService.Cell(reader.GetValue(2))}|{(reader.IsDBNull(3) ? "غير معروفة" : AiAssistantService.Cell(reader.GetValue(3)))}",
            cancellationToken, ("@branch", staff.BranchId), ("@code", PricingResolver.DefaultPriceCode), ("@text", item));
    }

    /// <summary>مبيعات VellPOS ومبيعات النظام القديم معاً، بلا تكلفة ولا ربح.</summary>
    private static async Task<string> BranchSalesAsync(SqlConnection central, AiCaller caller, JaafarStaff staff, DateOnly from, DateOnly to, string by, string item, CancellationToken cancellationToken)
    {
        var zone = SalesInquiryEndpoints.BusinessZone();
        var (start, end) = SalesInquiryLocal.LocalDayBounds(from, to, zone);
        (string, object)[] scope =
        [
            ("@business", caller.BusinessId), ("@branch", staff.BranchId), ("@start", start), ("@end", end),
            ("@from", from.ToDateTime(TimeOnly.MinValue)), ("@to", to.ToDateTime(TimeOnly.MinValue)), ("@text", item),
        ];
        const string sales = "sale.BusinessID = @business AND sale.BranchID = @branch AND sale.Status = N'Completed' AND sale.CompletedAt >= @start AND sale.CompletedAt < @end";
        const string legacy = "old.BusinessID = @business AND old.BranchID = @branch AND old.SaleDate >= @from AND old.SaleDate <= @to AND old.LineCount > 0";

        if (by is "employee" or "item")
        {
            var source = by == "employee"
                ? $"""
                   SELECT ISNULL(cashier.DisplayName, N'') AS Label, COUNT(DISTINCT sale.SaleID) AS Sales, SUM(line.Quantity) AS Quantity, SUM(line.LineTotal) AS Total
                   FROM dbo.Sales AS sale JOIN dbo.SaleItems AS line ON line.SaleID = sale.SaleID LEFT JOIN dbo.Users AS cashier ON cashier.UserID = sale.CashierUserID
                   WHERE {sales} GROUP BY cashier.DisplayName
                   UNION ALL
                   SELECT ISNULL(old.CashierName, N''), COUNT(*), NULL, SUM(old.ItemsTotal) FROM dbo.LegacySalesInvoices AS old WHERE {legacy} GROUP BY old.CashierName
                   """
                : $"""
                   SELECT item.ItemName + N' (' + item.ItemNumber + N')' AS Label, COUNT(DISTINCT sale.SaleID) AS Sales, SUM(line.Quantity) AS Quantity, SUM(line.LineTotal) AS Total
                   FROM dbo.Sales AS sale JOIN dbo.SaleItems AS line ON line.SaleID = sale.SaleID JOIN dbo.Items AS item ON item.ItemID = line.ItemID
                   WHERE {sales} AND (@text = N'' OR item.ItemNumber = @text OR {JaafarOrders.Plain("item.ItemName")} LIKE N'%' + {JaafarOrders.Plain("@text")} + N'%')
                   GROUP BY item.ItemName, item.ItemNumber
                   UNION ALL
                   SELECT ISNULL(line.ItemName, N'') + N' (' + ISNULL(line.ItemNumber, N'') + N')', COUNT(DISTINCT line.LegacyInvoiceID), SUM(line.Quantity), SUM(line.LineTotal)
                   FROM dbo.LegacySalesLines AS line JOIN dbo.LegacySalesInvoices AS old ON old.LegacyInvoiceID = line.LegacyInvoiceID
                   WHERE {legacy} AND line.BranchID = @branch AND line.SaleDate >= @from AND line.SaleDate <= @to
                     AND (@text = N'' OR line.ItemNumber = @text OR {JaafarOrders.Plain("line.ItemName")} LIKE N'%' + {JaafarOrders.Plain("@text")} + N'%')
                   GROUP BY line.ItemName, line.ItemNumber
                   """;
            return await TableAsync(central, by == "employee" ? "Employee|Invoices|Sales" : "Item|Invoices|Quantity|Sales",
                $"SELECT TOP (30) Label, SUM(Sales), SUM(Quantity), SUM(Total) FROM ({source}) AS found GROUP BY Label ORDER BY SUM(Total) DESC;",
                reader => $"{AiAssistantService.Cell(reader.GetString(0))}|{reader.GetInt32(1)}|{(by == "item" ? AiAssistantService.Cell(reader.GetValue(2)) + "|" : "")}{AiAssistantService.Cell(reader.GetValue(3))}",
                cancellationToken, scope);
        }

        // تُجمع بالساعة وتُحوَّل هنا إلى اليوم المحلي (التوقيت الصيفي يتغير).
        var days = new SortedDictionary<DateOnly, (int Count, decimal Total)>();
        await using var command = Command(central,
            $"""
             SELECT DATEADD(HOUR, DATEDIFF(HOUR, 0, sale.CompletedAt), 0), CAST(1 AS bit), COUNT(DISTINCT sale.SaleID), SUM(line.LineTotal)
             FROM dbo.Sales AS sale JOIN dbo.SaleItems AS line ON line.SaleID = sale.SaleID WHERE {sales} GROUP BY DATEDIFF(HOUR, 0, sale.CompletedAt)
             UNION ALL
             SELECT CAST(old.SaleDate AS datetime), CAST(0 AS bit), COUNT(*), SUM(old.ItemsTotal) FROM dbo.LegacySalesInvoices AS old WHERE {legacy} GROUP BY old.SaleDate;
             """, scope);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var at = reader.GetDateTime(0);
                var day = DateOnly.FromDateTime(reader.GetBoolean(1) ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), zone) : at);
                var sofar = days.GetValueOrDefault(day);
                days[day] = (sofar.Count + reader.GetInt32(2), sofar.Total + reader.GetDecimal(3));
            }
        }

        var lines = new List<string> { $"الفرع {staff.BranchName}، من {from:yyyy-MM-dd} إلى {to:yyyy-MM-dd}", "Day|Invoices|Sales" };
        if (by == "day") lines.AddRange(days.Select(day => $"{day.Key:yyyy-MM-dd}|{day.Value.Count}|{AiAssistantService.Cell(day.Value.Total)}"));
        lines.Add($"المجموع|{days.Values.Sum(day => day.Count)}|{AiAssistantService.Cell(days.Values.Sum(day => day.Total))}");
        return string.Join('\n', lines);
    }

    // ---------- مشترك ----------

    private static async Task<string> TableAsync(SqlConnection central, string header, string sql, Func<SqlDataReader, string> row, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(central, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var lines = new List<string> { header };
        while (await reader.ReadAsync(cancellationToken)) lines.Add(row(reader));
        if (lines.Count == 1) lines.Add(Nothing);
        return string.Join('\n', lines);
    }

    private static SqlCommand Command(SqlConnection central, string sql, (string Name, object Value)[] parameters)
    {
        var command = new SqlCommand(sql, central) { CommandTimeout = 60 };
        foreach (var (name, value) in parameters)
        {
            var parameter = command.Parameters.AddWithValue(name, value);
            if (value is DateTime) parameter.SqlDbType = SqlDbType.DateTime2;
        }

        return command;
    }

    private static string Arg(IReadOnlyDictionary<string, JsonElement> input, string name) => AiAssistantService.Arg(input, name).Trim();

    private static DateOnly Date(IReadOnlyDictionary<string, JsonElement> input, string name) =>
        DateOnly.TryParseExact(Arg(input, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : throw new AiAssistantException("اكتب التاريخ بصيغة yyyy-MM-dd.");

    internal static (DateOnly From, DateOnly To) Period(IReadOnlyDictionary<string, JsonElement> input)
    {
        var (from, to) = (Date(input, "from"), Date(input, "to"));
        if (from > to) (from, to) = (to, from);
        return to.DayNumber - from.DayNumber >= MaxDays ? throw new AiAssistantException($"الفترة طويلة. الحد {MaxDays} يوماً.") : (from, to);
    }

    private static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), SalesInquiryEndpoints.BusinessZone()).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static Tool Make(string name, string description, Dictionary<string, JsonElement> properties, params string[] required) =>
        new() { Name = name, Description = description, InputSchema = new() { Properties = properties, Required = required } };

    private static JsonElement Text(string description) => JsonSerializer.SerializeToElement(new { type = "string", description });
}
