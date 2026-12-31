using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Sales;

/// <summary>
/// مبيعات النظام القديم (أرشيف المركز LegacySalesInvoices/LegacySalesLines) في شاشة مراجعة المبيعات.
/// قرار المالك 14 ديسمبر 2026: عند تحديد فرع تظهر مبيعاته القديمة مع مبيعات VellPOS، بالفلاتر نفسها، للقراءة فقط.
/// قرار المالك 31 ديسمبر 2026: تظهر كأي مبيعات، وبلا تحديد فرع أيضاً (مبيعات فرع الجهاز المرتبط بالمركز).
/// أوقات الأرشيف محلية (توقيت فلسطين)، بخلاف مبيعات VellPOS المخزّنة UTC.
/// </summary>
public static class LegacySalesInquiry
{
    public static readonly string From =
        """
        FROM dbo.LegacySalesLines AS legacyLine
        INNER JOIN dbo.LegacySalesInvoices AS legacy ON legacy.LegacyInvoiceID = legacyLine.LegacyInvoiceID
        INNER JOIN dbo.Branches AS branch ON branch.BranchID = legacy.BranchID
        LEFT JOIN dbo.Users AS cashier ON cashier.UserID = legacy.CashierUserID
        LEFT JOIN dbo.Customers AS customer ON customer.CustomerID = legacy.CustomerID
        WHERE
        """ + " ";

    /// <summary>
    /// سطور الأرشيف بأعمدة سطور VellPOS نفسها وترتيبها (SalesInquiryEndpoints.LineColumns) لترتيب المصدرين معاً.
    /// CompletedAt هنا وقت محلي.
    /// </summary>
    public const string SortableColumns =
        """
        SELECT CAST('00000000-0000-0000-0000-' + RIGHT('000000000000' + CAST(legacy.LegacyInvoiceID AS varchar(20)), 12) AS uniqueidentifier), CAST(legacy.LegacyOrderID AS bigint),
               COALESCE(legacyLine.ItemNumber, N'') COLLATE DATABASE_DEFAULT, COALESCE(legacyLine.ItemName, N'') COLLATE DATABASE_DEFAULT, legacyLine.Quantity,
               COALESCE(legacyLine.OriginalPrice, legacyLine.UnitPrice, 0), COALESCE(legacyLine.CustomerPrice, legacyLine.UnitPrice, 0), COALESCE(legacyLine.UnitPrice, 0),
               legacyLine.UnitCost, legacyLine.LineTotal, legacyLine.LineCost, legacyLine.LineProfit,
               COALESCE(legacy.SoldAtLocal, DATEADD(second, COALESCE(DATEDIFF(second, CAST('00:00:00' AS time(0)), legacyLine.SaleTime), 0), CAST(legacyLine.SaleDate AS datetime2(0)))),
               COALESCE(customer.Name, legacy.CustomerName) COLLATE DATABASE_DEFAULT, COALESCE(customer.CustomerNumber, legacy.CustomerPhone) COLLATE DATABASE_DEFAULT,
               COALESCE(cashier.DisplayName, legacy.CashierName, N'') COLLATE DATABASE_DEFAULT, COALESCE(legacy.LegacyPOSNumber, 0), CAST(COALESCE(legacyLine.IsModified, 0) AS int),
               COALESCE(legacyLine.UnitPrice, 0) - legacyLine.UnitCost, CAST(1 AS int), CAST(legacyLine.LegacySalesSerial AS bigint)
        """;

    /// <summary>
    /// مجاميع أرشيف النظام القديم لكل فرع بين تاريخين محليين (لتقرير الربح والخسارة).
    /// الأعمدة: BranchID، عدد الفواتير، المبيعات، المبيعات ذات التكلفة، الربح.
    /// </summary>
    public const string BranchTotalsSql =
        """
        SELECT legacy.BranchID, COUNT(*), COALESCE(SUM(legacy.ItemsTotal), 0), COALESCE(SUM(legacy.ItemsTotal), 0), COALESCE(SUM(legacy.ProfitTotal), 0)
        FROM dbo.LegacySalesInvoices AS legacy
        WHERE legacy.BusinessID = @business AND legacy.SaleDate >= @from AND legacy.SaleDate <= @to AND legacy.LineCount > 0
        GROUP BY legacy.BranchID;
        """;

    public static (int Count, decimal Sales, decimal Costed, decimal Earn) AddTotals(
        (int Count, decimal Sales, decimal Costed, decimal Earn) current,
        (int Count, decimal Sales, decimal Costed, decimal Earn) legacy) =>
        (current.Count + legacy.Count, current.Sales + legacy.Sales, current.Costed + legacy.Costed, current.Earn + legacy.Earn);

    public sealed record Criteria(
        Guid BusinessId,
        string? SelectedBranch,
        string? SelectedCode,
        DateOnly? DateFrom,
        DateOnly? DateTo,
        TimeOnly? TimeFrom,
        TimeOnly? TimeTo,
        int? Station,
        string? ItemNumber,
        bool MatchItem,
        string? ItemName,
        Guid? CashierId,
        string? CustomerNumber,
        string? CustomerName,
        long? SaleNumber,
        IReadOnlyList<string> Classes,
        bool ModifiedOnly,
        Guid? BranchId = null);

    public static (string Where, List<SqlParameter> Parameters) Build(Criteria criteria)
    {
        var clauses = new List<string> { "legacy.BusinessID = @lgBusiness" };
        var parameters = new List<SqlParameter> { new("@lgBusiness", SqlDbType.UniqueIdentifier) { Value = criteria.BusinessId } };

        if (criteria.BranchId is Guid branchId)
        {
            clauses.Add("legacy.BranchID = @lgBranch");
            parameters.Add(new("@lgBranch", SqlDbType.UniqueIdentifier) { Value = branchId });
        }
        else if (!string.IsNullOrWhiteSpace(criteria.SelectedCode))
        {
            clauses.Add("branch.BranchCode = @lgBranchCode");
            parameters.Add(new("@lgBranchCode", SqlDbType.NVarChar, 50) { Value = criteria.SelectedCode.Trim() });
        }
        else
        {
            clauses.Add("branch.BranchName = @lgBranchName");
            parameters.Add(new("@lgBranchName", SqlDbType.NVarChar, 200) { Value = criteria.SelectedBranch?.Trim() ?? "" });
        }

        if (criteria.DateFrom is DateOnly from && criteria.DateTo is DateOnly to)
        {
            clauses.Add("legacyLine.SaleDate >= @lgDateFrom AND legacyLine.SaleDate <= @lgDateTo");
            parameters.Add(new("@lgDateFrom", SqlDbType.Date) { Value = from.ToDateTime(TimeOnly.MinValue) });
            parameters.Add(new("@lgDateTo", SqlDbType.Date) { Value = to.ToDateTime(TimeOnly.MinValue) });
        }

        if (criteria.TimeFrom is TimeOnly startTime && criteria.TimeTo is TimeOnly endTime)
        {
            clauses.Add(startTime <= endTime
                ? "legacyLine.SaleTime >= @lgTimeStart AND legacyLine.SaleTime <= @lgTimeEnd"
                : "(legacyLine.SaleTime >= @lgTimeStart OR legacyLine.SaleTime <= @lgTimeEnd)");
            parameters.Add(new("@lgTimeStart", SqlDbType.Time) { Value = startTime.ToTimeSpan() });
            parameters.Add(new("@lgTimeEnd", SqlDbType.Time) { Value = endTime.ToTimeSpan() });
        }

        if (criteria.Station is int station)
        {
            clauses.Add("legacy.LegacyPOSNumber = @lgStation");
            parameters.Add(new("@lgStation", SqlDbType.Int) { Value = station });
        }

        if (!string.IsNullOrWhiteSpace(criteria.ItemNumber))
        {
            parameters.Add(new("@lgItem", SqlDbType.NVarChar, 200) { Value = criteria.ItemNumber.Trim() });
            clauses.Add(criteria.MatchItem
                ? "legacyLine.ItemNumber = @lgItem"
                : "(legacyLine.ItemNumber = @lgItem OR legacyLine.InternalUnitItemNumber = @lgItem OR legacyLine.ParentItemNumber = @lgItem)");
        }

        if (!string.IsNullOrWhiteSpace(criteria.ItemName))
        {
            clauses.Add("legacyLine.ItemName LIKE @lgName");
            parameters.Add(new("@lgName", SqlDbType.NVarChar, 500) { Value = "%" + EscapeLike(criteria.ItemName.Trim()) + "%" });
        }

        if (criteria.CashierId is Guid cashierId)
        {
            clauses.Add("legacy.CashierUserID = @lgCashier");
            parameters.Add(new("@lgCashier", SqlDbType.UniqueIdentifier) { Value = cashierId });
        }

        if (!string.IsNullOrWhiteSpace(criteria.CustomerNumber))
        {
            clauses.Add("(customer.CustomerNumber = @lgCustomer OR legacy.CustomerPhone = @lgCustomer)");
            parameters.Add(new("@lgCustomer", SqlDbType.NVarChar, 100) { Value = criteria.CustomerNumber.Trim() });
        }

        if (!string.IsNullOrWhiteSpace(criteria.CustomerName))
        {
            clauses.Add("COALESCE(customer.Name, legacy.CustomerName) LIKE @lgCustomerName");
            parameters.Add(new("@lgCustomerName", SqlDbType.NVarChar, 300) { Value = "%" + EscapeLike(criteria.CustomerName.Trim()) + "%" });
        }

        if (criteria.SaleNumber is long saleNumber)
        {
            clauses.Add("legacy.LegacyOrderID = @lgSaleNo");
            parameters.Add(new("@lgSaleNo", SqlDbType.BigInt) { Value = saleNumber });
        }

        if (criteria.Classes.Count > 0)
        {
            var names = new List<string>();
            for (var index = 0; index < criteria.Classes.Count; index++)
            {
                var name = "@lgClass" + index;
                names.Add(name);
                parameters.Add(new(name, SqlDbType.NVarChar, 200) { Value = criteria.Classes[index] });
            }

            clauses.Add("EXISTS (SELECT 1 FROM dbo.Items AS item WHERE item.ItemID = legacyLine.ItemID AND item.Classification IN (" + string.Join(", ", names) + "))");
        }

        if (criteria.ModifiedOnly) clauses.Add("legacyLine.IsModified = 1");
        return (string.Join(" AND ", clauses), parameters);
    }

    /// <summary>
    /// معرّف فاتورة الأرشيف على شكل Guid (كما في SortableColumns)، لتُفتح من الشاشة كأي طلبية. null إن لم يكن منها.
    /// </summary>
    public static long? LegacyInvoiceId(Guid saleId)
    {
        var text = saleId.ToString("D");
        return text.StartsWith("00000000-0000-0000-0000-", StringComparison.Ordinal)
            && long.TryParse(text.AsSpan(24), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            && id > 0
                ? id
                : null;
    }

    public static Guid SaleId(long legacyInvoiceId) =>
        Guid.Parse("00000000-0000-0000-0000-" + legacyInvoiceId.ToString("D12", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// هل تتداخل أيام المصدرين؟ عندها تُدمج السطور حسب الوقت، وإلا تأتي المبيعات القديمة كلها بعد الجديدة (أسرع).
    /// </summary>
    public static bool Overlaps(DateOnly? oldestNew, DateOnly? newestLegacy) =>
        oldestNew is DateOnly first && newestLegacy is DateOnly last && last >= first;

    /// <summary>
    /// تقسيم صفحة واحدة بين مبيعات VellPOS (الأحدث، أولاً) والأرشيف القديم بعدها.
    /// </summary>
    public static (int NewSkip, int NewTake, int LegacySkip, int LegacyTake) SplitPage(int newTotal, int skip, int take)
    {
        var newSkip = Math.Min(skip, newTotal);
        var newTake = Math.Max(0, Math.Min(take, newTotal - newSkip));
        var legacySkip = Math.Max(0, skip - newTotal);
        var legacyTake = take - newTake;
        return (newSkip, newTake, legacySkip, legacyTake);
    }

    /// <summary>وقت البيعة القديمة (محلي) بتوقيت UTC، كما تُرسَل أوقات VellPOS للشاشة.</summary>
    public static DateTime? LocalToUtc(DateTime? local, TimeZoneInfo zone)
    {
        if (local is not DateTime value) return null;
        var unspecified = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        try
        {
            return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), DateTimeKind.Utc);
        }
        catch (ArgumentException)
        {
            // ساعة غير موجودة عند تغيير التوقيت الصيفي.
            return DateTime.SpecifyKind(unspecified.AddHours(-2), DateTimeKind.Utc);
        }
    }

    private static string EscapeLike(string value) => value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

}
