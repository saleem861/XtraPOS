using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Transfers;

namespace XtraPOS.Api.Ai;

/// <summary>أنواع الأوامر الستة (قرار المالك 27 ديسمبر 2026). لا حذف لأصناف ولا زبائن ولا فواتير.</summary>
public static class JaafarKinds
{
    public const string Quantity = "quantity";
    public const string Price = "price";
    public const string Transfer = "transfer";
    public const string SpecialPrice = "special";
    public const string CreditLimit = "credit";
    public const string Reverse = "reverse";
    public const string Task = "task";

    /// <summary>أوامر المال تحتاج بصمة المدير (أو كلمة مروره على جهاز بلا بصمة)، والباقي «موافق».</summary>
    public static bool NeedsProof(string kind) => kind is Price or SpecialPrice or CreditLimit or Reverse;
}

public sealed record JaafarLine(Guid ItemId, decimal Quantity);

/// <summary>الأمر بعد معرفة أصحابه (الصنف والفرع والزبون): هذا ما يُحفظ ويُنفَّذ، لا نص النموذج.</summary>
public sealed record JaafarOrder(string Kind)
{
    public Guid? ItemId { get; init; }
    public Guid? BranchId { get; init; }
    public Guid? ToBranchId { get; init; }
    public Guid? CustomerId { get; init; }
    public Guid? EmployeeId { get; init; }

    /// <summary>النفقة أو الميزانية المراد عكسها، و Budget يميز بينهما.</summary>
    public Guid? RecordId { get; init; }
    public bool Budget { get; init; }

    /// <summary>الكمية الجديدة أو السعر أو السقف.</summary>
    public decimal? Value { get; init; }
    public decimal? MinQuantity { get; init; }
    public string? PriceCode { get; init; }
    public string? Text { get; init; }
    public string? Details { get; init; }
    public string? Time { get; init; }
    public List<JaafarLine>? Lines { get; init; }

    /// <summary>بطاقة جديدة على الهدف نفسه في المحادثة نفسها تلغي السابقة، فلا تبقى بطاقتان متعارضتان.</summary>
    public string Target => string.Join('|', Kind, ItemId, BranchId, ToBranchId, CustomerId, EmployeeId, RecordId, PriceCode, Kind == JaafarKinds.Task ? Text : null);
}

/// <summary>سطر في البطاقة. Before فارغ: معلومة لا تغيير.</summary>
public sealed record JaafarRow(string Label, string? Before, string After);

/// <summary>Before: القيم وقت الاقتراح. تُقارن بها قبل التنفيذ.</summary>
public sealed record JaafarPlan(JaafarOrder Order, string Title, IReadOnlyList<JaafarRow> Rows, string? Note, string Before);

/// <summary>
/// يبني بطاقة الأمر من بيانات المركز الآن: مرة عند الاقتراح، ومرة قبل التنفيذ مباشرة. لا يكتب شيئاً.
/// </summary>
public static class JaafarOrders
{
    private const int MaxCandidates = 8;

    public static async Task<JaafarPlan> PlanAsync(SqlConnection central, AiCaller caller, JaafarOrder order, CancellationToken cancellationToken)
    {
        switch (order.Kind)
        {
            case JaafarKinds.Quantity:
            {
                var item = await ItemAsync(central, order.ItemId!.Value, cancellationToken);
                if (!item.Countable) throw new AiAssistantException($"الصنف {item.Label} وحدة من صنف آخر، فلا تُصحَّح كميته مباشرة. استعمل صنف الوحدة الأساسية.");
                var branch = await BranchAsync(central, caller, order.BranchId!.Value, cancellationToken);
                var wanted = InventoryCountRules.ValidateCountedQuantity(order.Value);
                var stock = await StockAsync(central, order.BranchId.Value, order.ItemId.Value, cancellationToken);
                if (stock == wanted) throw new AiAssistantException($"كمية {item.Label} في {branch} هي {Number(wanted)} أصلاً.");
                var difference = wanted - (stock ?? 0m);
                return new(order, $"تصحيح كمية {item.Label} في {branch}",
                    [new("الكمية", stock is { } known ? Number(known) : "غير معروفة", Number(wanted)), new("الفرق", null, difference > 0 ? $"زيادة {Number(difference)}" : $"نقص {Number(-difference)}")],
                    null, State(stock));
            }

            case JaafarKinds.Price:
            {
                var item = await ItemAsync(central, order.ItemId!.Value, cancellationToken);
                var price = Money(order.Value);
                var current = await PriceAsync(central, order.ItemId.Value, order.PriceCode!, cancellationToken)
                    ?? throw new AiAssistantException($"لا يوجد سعر من هذا النوع للصنف {item.Label}. يُضاف أول مرة من شاشة الصنف.");
                if (current.Price == price) throw new AiAssistantException($"{current.Name} للصنف {item.Label} هو {Number(price)} أصلاً.");
                var change = current.Price > 0 ? Math.Abs(price - current.Price) / current.Price : 0m;
                return new(order, $"تغيير سعر {item.Label} لكل الفروع", [new(current.Name, Shekel(current.Price), Shekel(price))],
                    change >= 0.5m ? "الفرق كبير (50% أو أكثر). تأكد من الرقم." : null, State(current.Price));
            }

            case JaafarKinds.Transfer:
            {
                TransferRules.CheckBranches(order.BranchId!.Value, order.ToBranchId!.Value);
                var from = await BranchAsync(central, caller, order.BranchId.Value, cancellationToken);
                var to = await BranchAsync(central, caller, order.ToBranchId.Value, cancellationToken);
                var lines = TransferRules.CleanLines(order.Lines!.Select(line => new TransferLineInput(line.ItemId, line.Quantity)));
                if (lines.Count == 0) throw new AiAssistantException("حدد الأصناف وكمياتها.");
                var rows = new List<JaafarRow>();
                var shortage = false;
                foreach (var line in lines)
                {
                    var item = await ItemAsync(central, line.ItemId, cancellationToken);
                    var stock = item.Countable ? await StockAsync(central, order.BranchId.Value, line.ItemId, cancellationToken) : null;
                    shortage |= stock < line.Quantity;
                    rows.Add(new(item.Label, null, stock is { } known ? $"{Number(line.Quantity)} (رصيد {from}: {Number(known)})" : Number(line.Quantity)));
                }

                return new(order, $"تحويل من {from} إلى {to}", rows,
                    "تُجهَّز مسودة فقط، والموظف يثبّتها ويستلمها." + (shortage ? " انتبه: رصيد المرسِل أقل من المطلوب في صنف أو أكثر." : ""), "");
            }

            case JaafarKinds.SpecialPrice:
            {
                var customer = await CustomerAsync(central, caller, order.CustomerId!.Value, cancellationToken);
                var item = await ItemAsync(central, order.ItemId!.Value, cancellationToken);
                var price = Money(order.Value);
                var current = await SpecialPriceAsync(central, order.CustomerId.Value, order.ItemId.Value, cancellationToken);
                var quantity = order.MinQuantity ?? (current?.MinQuantity ?? 1m);
                if (quantity <= 0m || quantity > 100_000m) throw new AiAssistantException("الكمية الدنيا غير صحيحة.");
                if (current is { Active: true } same && same.UnitPrice == price && same.MinQuantity == quantity) throw new AiAssistantException($"السعر الخاص لـ{customer} على {item.Label} هو {Number(price)} أصلاً.");
                var regular = await PriceAsync(central, order.ItemId.Value, PricingResolver.DefaultPriceCode, cancellationToken);
                var rows = new List<JaafarRow> { new("السعر الخاص للوحدة", current is { Active: true } ? Shekel(current.UnitPrice) : "لا يوجد", Shekel(price)) };
                if (quantity != 1m || current is { Active: true, MinQuantity: not 1m }) rows.Add(new("يبدأ من كمية", current is { Active: true } ? Number(current.MinQuantity) : null, Number(quantity)));
                if (regular is not null) rows.Add(new(regular.Name, null, Shekel(regular.Price)));
                return new(order with { MinQuantity = quantity }, $"سعر خاص لـ{customer} على {item.Label}", rows,
                    regular is not null && price >= regular.Price ? "السعر الخاص ليس أقل من السعر العادي. تأكد من الرقم." : null,
                    current is null ? "none" : State(current.UnitPrice, current.MinQuantity, current.Active ? 1 : 0));
            }

            case JaafarKinds.CreditLimit:
            {
                var customer = await CustomerAsync(central, caller, order.CustomerId!.Value, cancellationToken);
                if (order.Value is not { } limit || limit is < 0m or > 1_000_000m || decimal.Round(limit, 2) != limit) throw new AiAssistantException("سقف الدين غير صحيح.");
                var current = await CreditAsync(central, order.CustomerId.Value, cancellationToken);
                if (current.Status == "Suspended") throw new AiAssistantException($"الدين موقوف على {customer}. يُفتح أولاً من شاشة الزبون.");
                if (current.Limit == limit && current.Enabled == limit > 0m) throw new AiAssistantException($"سقف دين {customer} هو {Number(limit)} أصلاً.");
                var rows = new List<JaafarRow> { new("سقف الدين", Shekel(current.Limit), Shekel(limit)) };
                if (current.Enabled != limit > 0m) rows.Add(new("البيع بالدين", current.Enabled ? "مسموح" : "ممنوع", limit > 0m ? "مسموح" : "ممنوع"));
                rows.Add(new("الدين الحالي", null, Shekel(current.Outstanding)));
                return new(order, $"سقف دين {customer}", rows, current.Outstanding > limit ? "دين الزبون الآن أعلى من السقف الجديد." : null,
                    State(current.Limit, current.Enabled ? 1 : 0));
            }

            case JaafarKinds.Reverse:
            {
                var entry = await CashEntryAsync(central, caller, order.RecordId!.Value, order.Budget, cancellationToken);
                var what = order.Budget ? "ميزانية" : "نفقة";
                return new(order, $"عكس {what} «{entry.Destination}» في {entry.Branch}",
                    [
                        new("المبلغ", Shekel(entry.Amount), "0 ₪ (يعود للجرار)"),
                        new("سجّلها", null, $"{entry.UserName}، {Local(entry.At)}"),
                        .. string.IsNullOrWhiteSpace(entry.Note) ? Array.Empty<JaafarRow>() : [new JaafarRow("ملاحظتها", null, entry.Note)],
                    ],
                    "لا زر تراجع بعد العكس: إن لزم تُسجَّل من جديد.", State(entry.Amount));
            }

            case JaafarKinds.Task:
            {
                var employee = await ScalarAsync<string>(central, "SELECT DisplayName FROM dbo.Users WHERE UserID = @id AND IsActive = 1;", order.EmployeeId!.Value, cancellationToken)
                    ?? throw new AiAssistantException("الموظف غير موجود أو موقوف.");
                if (order.Text!.Length > 120) throw new AiAssistantException("اسم المهمة طويل. الحد 120 حرف، والباقي في التفاصيل.");
                if (order.Time is not null && !TimeOnly.TryParseExact(order.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw new AiAssistantException("اكتب الساعة بصيغة HH:mm.");
                var rows = new List<JaafarRow> { new("المهمة", null, order.Text) };
                if (order.Details is not null) rows.Add(new("التفاصيل", null, order.Details));
                rows.Add(new("الموعد", null, order.Time is null ? "اليوم" : $"اليوم الساعة {order.Time}"));
                return new(order, $"مهمة مستعجلة لـ{employee}", rows, null, "");
            }

            default:
                throw new AiAssistantException("أمر غير معروف.");
        }
    }

    // ---------- من كلام المدير إلى صاحبه: واحد بالضبط، وإلا يُسأل ----------

    public static Task<Guid> FindItemAsync(SqlConnection central, string text, CancellationToken cancellationToken) =>
        FindAsync(central, "صنف", text,
            $"""
             SELECT TOP ({MaxCandidates + 1}) ItemID, ItemName + N' (رقم ' + ItemNumber + N')', CASE WHEN ItemNumber = @text THEN 0 WHEN {Plain("ItemName")} = {Plain("@text")} THEN 1 ELSE 2 END AS Match
             FROM dbo.Items WHERE IsActive = 1 AND (ItemNumber = @text OR {Plain("ItemName")} LIKE N'%' + {Plain("@text")} + N'%')
             ORDER BY Match, ItemName;
             """, null, cancellationToken);

    public static Task<Guid> FindBranchAsync(SqlConnection central, AiCaller caller, string text, CancellationToken cancellationToken) =>
        FindAsync(central, "فرع", text,
            $"""
             SELECT TOP ({MaxCandidates + 1}) BranchID, BranchName, CASE WHEN {Plain("BranchName")} = {Plain("@text")} THEN 1 ELSE 2 END AS Match
             FROM dbo.Branches WHERE BusinessID = @business AND IsActive = 1 AND {Plain("BranchName")} LIKE N'%' + {Plain("@text")} + N'%'
             ORDER BY Match, BranchName;
             """, caller.BusinessId, cancellationToken);

    public static Task<Guid> FindCustomerAsync(SqlConnection central, AiCaller caller, string text, CancellationToken cancellationToken) =>
        FindAsync(central, "زبون", text,
            $"""
             SELECT TOP ({MaxCandidates + 1}) CustomerID, Name + ISNULL(N' (رقم ' + CustomerNumber + N')', N''), CASE WHEN CustomerNumber = @text THEN 0 WHEN {Plain("Name")} = {Plain("@text")} THEN 1 ELSE 2 END AS Match
             FROM dbo.Customers WHERE BusinessID = @business AND IsActive = 1 AND (CustomerNumber = @text OR {Plain("Name")} LIKE N'%' + {Plain("@text")} + N'%')
             ORDER BY Match, Name;
             """, caller.BusinessId, cancellationToken);

    public static Task<Guid> FindEmployeeAsync(SqlConnection central, AiCaller caller, string text, CancellationToken cancellationToken) =>
        FindAsync(central, "موظف", text,
            $"""
             SELECT TOP ({MaxCandidates + 1}) UserID, DisplayName, CASE WHEN {Plain("DisplayName")} = {Plain("@text")} THEN 1 ELSE 2 END AS Match
             FROM dbo.Users AS staff WHERE IsActive = 1 AND {Plain("DisplayName")} LIKE N'%' + {Plain("@text")} + N'%'
               AND EXISTS (SELECT 1 FROM dbo.UserBranchAccess AS theirs JOIN dbo.Branches AS branch ON branch.BranchID = theirs.BranchID
                           WHERE theirs.UserID = staff.UserID AND theirs.IsActive = 1 AND branch.BusinessID = @business)
             ORDER BY Match, DisplayName;
             """, caller.BusinessId, cancellationToken);

    /// <summary>نوع السعر من اسمه أو رمزه؛ فارغ = السعر العادي.</summary>
    public static async Task<string> FindPriceTypeAsync(SqlConnection central, string text, CancellationToken cancellationToken)
    {
        if (text.Length == 0) return PricingResolver.DefaultPriceCode;
        var types = new List<(string Code, string Name)>();
        await using (var command = new SqlCommand("SELECT PriceCode, PriceName FROM dbo.PriceTypes WHERE IsActive = 1 ORDER BY SortOrder;", central))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) types.Add((reader.GetString(0), reader.GetString(1)));
        }

        var exact = types.Where(type => type.Code.Equals(text, StringComparison.OrdinalIgnoreCase) || type.Name == text).ToList();
        var found = exact.Count > 0 ? exact : types.Where(type => type.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count == 1 ? found[0].Code : throw new AiAssistantException($"نوع السعر «{text}» غير محدد. الأنواع: {string.Join("، ", types.Select(type => type.Name))}.");
    }

    private static async Task<Guid> FindAsync(SqlConnection central, string what, string text, string sql, Guid? business, CancellationToken cancellationToken)
    {
        text = text.Trim();
        if (text.Length is 0 or > 200) throw new AiAssistantException($"حدد ال{what}.");
        await using var command = new SqlCommand(sql, central) { CommandTimeout = 20 };
        command.Parameters.Add("@text", SqlDbType.NVarChar, 200).Value = text;
        if (business is { } id) command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = id;
        var found = new List<(Guid Id, string Label, int Match)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) found.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
        if (found.Count == 0) throw new AiAssistantException($"لا يوجد {what} نشط «{text}».");
        // رقم مطابق يكفي، ثم اسم مطابق؛ وما عدا ذلك يجب أن يكون الوحيد.
        var best = found.Where(entry => entry.Match == found[0].Match && entry.Match < 2).ToList();
        if (best.Count == 1) return best[0].Id;
        if (found.Count == 1) return found[0].Id;
        throw new AiAssistantException($"أكثر من {what} يطابق «{text}»: {string.Join("، ", found.Take(MaxCandidates).Select(entry => entry.Label))}{(found.Count > MaxCandidates ? "، وغيرها" : "")}. اسأل المدير أي واحد يقصد ولا تخمن.");
    }

    /// <summary>الاسم بلا فروق الهمزات والتاء المربوطة والمسافات.</summary>
    internal static string Plain(string value) =>
        $"REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE({value}, N'أ', N'ا'), N'إ', N'ا'), N'آ', N'ا'), N'ة', N'ه'), N'ى', N'ي'), N' ', N'')";

    // ---------- القيم الآن على المركز ----------

    public sealed record ItemInfo(string Label, bool Countable);
    public sealed record PriceInfo(string Name, decimal Price, byte[] Version);
    public sealed record SpecialInfo(Guid Id, decimal UnitPrice, decimal MinQuantity, decimal BundlePrice, bool Active, DateTime? From, DateTime? To, string? Notes, byte[] Version);
    public sealed record CreditInfo(bool Enabled, decimal Limit, int Terms, string Status, decimal Outstanding);
    private sealed record CashEntry(decimal Amount, string Destination, string Branch, string UserName, DateTime At, string? Note);

    private static async Task<ItemInfo> ItemAsync(SqlConnection central, Guid id, CancellationToken cancellationToken) =>
        await RowAsync(central,
            """
            SELECT item.ItemName + N' (' + item.ItemNumber + N')',
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.Items WHERE ParentItemID = item.ItemID)
                               OR EXISTS (SELECT 1 FROM dbo.ItemUnits WHERE ItemID = item.ItemID AND IsActive = 1 AND InternalUnitItemID IS NOT NULL AND InternalUnitItemID <> item.ItemID)
                             THEN 0 ELSE 1 END AS bit)
            FROM dbo.Items AS item WHERE item.ItemID = @id AND item.IsActive = 1;
            """, reader => new ItemInfo(reader.GetString(0), reader.GetBoolean(1)), cancellationToken, ("@id", id))
        ?? throw new AiAssistantException("الصنف غير موجود أو موقوف.");

    private static async Task<string> BranchAsync(SqlConnection central, AiCaller caller, Guid id, CancellationToken cancellationToken) =>
        await RowAsync(central, "SELECT BranchName FROM dbo.Branches WHERE BranchID = @id AND BusinessID = @business AND IsActive = 1;",
            reader => reader.GetString(0), cancellationToken, ("@id", id), ("@business", caller.BusinessId))
        ?? throw new AiAssistantException("الفرع غير موجود أو غير نشط.");

    private static async Task<string> CustomerAsync(SqlConnection central, AiCaller caller, Guid id, CancellationToken cancellationToken) =>
        await RowAsync(central, "SELECT Name FROM dbo.Customers WHERE CustomerID = @id AND BusinessID = @business AND IsActive = 1;",
            reader => reader.GetString(0), cancellationToken, ("@id", id), ("@business", caller.BusinessId))
        ?? throw new AiAssistantException("الزبون غير موجود أو موقوف.");

    public static Task<decimal?> StockAsync(SqlConnection central, Guid branch, Guid item, CancellationToken cancellationToken) =>
        RowAsync(central, "SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = @branch AND ItemID = @item AND IsQuantityInitialized = 1;",
            reader => reader.IsDBNull(0) ? null : (decimal?)reader.GetDecimal(0), cancellationToken, ("@branch", branch), ("@item", item));

    public static Task<PriceInfo?> PriceAsync(SqlConnection central, Guid item, string code, CancellationToken cancellationToken) =>
        RowAsync(central,
            """
            SELECT kind.PriceName, price.Price, price.RowVersion
            FROM dbo.ItemPrices AS price JOIN dbo.PriceTypes AS kind ON kind.PriceTypeID = price.PriceTypeID
            WHERE price.ItemID = @item AND kind.PriceCode = @code AND price.IsActive = 1;
            """, reader => (PriceInfo?)new PriceInfo(reader.GetString(0), reader.GetDecimal(1), (byte[])reader[2]), cancellationToken, ("@item", item), ("@code", code));

    public static Task<SpecialInfo?> SpecialPriceAsync(SqlConnection central, Guid customer, Guid item, CancellationToken cancellationToken) =>
        RowAsync(central,
            """
            SELECT TOP (1) CustomerItemSpecialPriceID, SpecialPrice, MinimumQuantity, BundlePrice, IsActive, ValidFrom, ValidTo, Notes, RowVersion
            FROM dbo.CustomerItemSpecialPrices WHERE CustomerID = @customer AND ItemID = @item ORDER BY IsActive DESC, UpdatedAt DESC;
            """,
            reader => (SpecialInfo?)new SpecialInfo(reader.GetGuid(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetDateTime(5), reader.IsDBNull(6) ? null : reader.GetDateTime(6), reader.IsDBNull(7) ? null : reader.GetString(7), (byte[])reader[8]),
            cancellationToken, ("@customer", customer), ("@item", item));

    public static async Task<CreditInfo> CreditAsync(SqlConnection central, Guid customer, CancellationToken cancellationToken)
    {
        var outstanding = await XtraPOS.Api.Credit.CreditPolicyService.OutstandingAsync(central, customer, cancellationToken);
        return await RowAsync(central, "SELECT CreditEnabled, CreditLimit, PaymentTermDays, CreditStatus FROM dbo.CustomerCreditPolicies WHERE CustomerID = @customer;",
            reader => new CreditInfo(reader.GetBoolean(0), reader.GetDecimal(1), reader.GetInt32(2), reader.GetString(3), outstanding), cancellationToken, ("@customer", customer))
            ?? new CreditInfo(false, 0m, 30, "Inactive", outstanding);
    }

    private static async Task<CashEntry> CashEntryAsync(SqlConnection central, AiCaller caller, Guid id, bool budget, CancellationToken cancellationToken)
    {
        var (table, key, time, reversal) = budget ? ("CashBudgets", "BudgetID", "PaidAt", "ReversalOfBudgetID") : ("CashExpenses", "ExpenseID", "SpentAt", "ReversalOfExpenseID");
        var what = budget ? "الميزانية" : "النفقة";
        var found = await RowAsync(central,
            $"""
             SELECT entry.Amount, entry.DestinationName, ISNULL(branch.BranchName, N''), entry.UserName, entry.{time}, entry.Note, entry.DestinationID,
                    CAST(CASE WHEN entry.{reversal} IS NOT NULL THEN 1 ELSE 0 END AS bit),
                    CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.{table} WHERE {reversal} = entry.{key}) THEN 1 ELSE 0 END AS bit)
             FROM dbo.{table} AS entry LEFT JOIN dbo.Branches AS branch ON branch.BranchID = entry.BranchID
             WHERE entry.{key} = @id AND entry.BusinessID = @business;
             """,
            reader => new { Entry = new CashEntry(reader.GetDecimal(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetDateTime(4), reader.IsDBNull(5) ? null : reader.GetString(5)), Destination = reader.GetGuid(6), IsReversal = reader.GetBoolean(7), Reversed = reader.GetBoolean(8) },
            cancellationToken, ("@id", id), ("@business", caller.BusinessId)) ?? throw new AiAssistantException($"{what} غير موجودة على المركز.");
        if (found.IsReversal || found.Entry.Amount <= 0m) throw new AiAssistantException("هذا قيد عكس، ولا يُعكس.");
        if (found.Reversed) throw new AiAssistantException($"{what} معكوسة مسبقاً.");
        if (!budget && found.Destination == XtraPOS.Api.Sales.CashExpenseService.SupplierPaymentDestinationId) throw new AiAssistantException("هذه دفعة لتاجر. تُلغى من شاشة «دفع التجار».");
        return found.Entry;
    }

    // ---------- مشترك ----------

    public static string Number(decimal value) => value.ToString("#,0.####", CultureInfo.InvariantCulture);

    private static string Shekel(decimal value) => $"{Number(value)} ₪";

    private static string Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Endpoints.SalesInquiryEndpoints.BusinessZone()).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    private static string State(params decimal?[] values) => string.Join('|', values.Select(value => value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "null"));

    private static decimal Money(decimal? value) =>
        value is > 0m and <= 1_000_000m && decimal.Round(value.Value, 2) == value ? value.Value : throw new AiAssistantException("السعر غير صحيح: أكبر من صفر وبخانتين عشريتين على الأكثر.");

    private static async Task<T?> ScalarAsync<T>(SqlConnection central, string sql, Guid id, CancellationToken cancellationToken) where T : class =>
        await RowAsync(central, sql, reader => reader[0] as T, cancellationToken, ("@id", id));

    private static async Task<T?> RowAsync<T>(SqlConnection central, string sql, Func<SqlDataReader, T> read, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, central) { CommandTimeout = 20 };
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? read(reader) : default;
    }
}
