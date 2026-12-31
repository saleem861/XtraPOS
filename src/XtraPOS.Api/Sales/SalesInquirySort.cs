namespace XtraPOS.Api.Sales;

/// <summary>
/// ترتيب «مراجعة المبيعات» بعمود يختاره المستخدم. الأعمدة من قائمة ثابتة فقط، فلا يدخل نص المستخدم في SQL.
/// null يعني الترتيب المعتاد: الأحدث أولاً.
/// </summary>
public sealed record SalesInquirySort(string Column, bool Descending)
{
    private enum Kind { Value, Text, NumberText, Time }

    private static readonly Dictionary<string, (string Sql, Kind Kind, bool Earns)> Columns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["saleNumber"] = ("SaleNumber", Kind.Value, false),
        ["itemNumber"] = ("ItemNumberSnapshot", Kind.NumberText, false),
        ["itemName"] = ("ItemNameSnapshot", Kind.Text, false),
        ["quantity"] = ("Quantity", Kind.Value, false),
        ["originalPrice"] = ("OriginalPrice", Kind.Value, false),
        ["customerPrice"] = ("CustomerPrice", Kind.Value, false),
        ["executedPrice"] = ("UnitPrice", Kind.Value, false),
        ["total"] = ("LineTotal", Kind.Value, false),
        ["unitCost"] = ("UnitCost", Kind.Value, true),
        ["unitProfit"] = ("UnitProfit", Kind.Value, true),
        ["cost"] = ("LineCost", Kind.Value, true),
        ["earn"] = ("LineEarn", Kind.Value, true),
        ["completedAt"] = ("CompletedAt", Kind.Time, false),
        ["customerName"] = ("Name", Kind.Text, false),
        ["customerNumber"] = ("CustomerNumber", Kind.NumberText, false),
        ["stationNumber"] = ("StationNumber", Kind.Value, false),
        ["modified"] = ("PriceModified", Kind.Value, false),
    };

    /// <summary>الأحدث أولاً، لدمج مبيعات النظامين حسب الوقت.</summary>
    public static readonly SalesInquirySort Newest = new("completedAt", true);

    /// <summary>من لا يرى التكلفة والربح لا يرتّب بهما أيضاً، لأن الترتيب يكشف قيمتهما.</summary>
    public static SalesInquirySort? Parse(string? column, bool? descending, bool seeEarns)
    {
        if (string.IsNullOrWhiteSpace(column) || !Columns.TryGetValue(column.Trim(), out var known)) return null;
        if (known.Earns && !seeEarns) return null;
        return new SalesInquirySort(column.Trim(), descending == true);
    }

    /// <summary>عبارة ORDER BY: الخانات الفارغة آخراً في الاتجاهين، ثم الأحدث، ثم مفاتيح تثبّت الصفحات.</summary>
    public string OrderBy(string alias)
    {
        var (name, kind, _) = Columns[Column];
        var field = alias + "." + name;
        var direction = Descending ? " DESC" : " ASC";
        // وقت الأرشيف القديم محلي ووقت VellPOS بتوقيت UTC. التداخل بينهما في كانون الأول فقط، حيث الفرق ساعتان.
        var time = $"CASE WHEN {alias}.IsLegacy = 1 THEN DATEADD(hour, -2, {alias}.CompletedAt) ELSE {alias}.CompletedAt END";
        var keys = new List<string>();
        switch (kind)
        {
            case Kind.Time:
                keys.Add(EmptyLast(field));
                keys.Add(time + direction);
                break;
            case Kind.Text:
                keys.Add(EmptyLast($"NULLIF({field}, N'')"));
                keys.Add(field + direction);
                break;
            case Kind.NumberText:
                // الأرقام المخزّنة نصاً تُرتَّب بقيمتها (9 قبل 10)، وما ليس رقماً بعدها.
                var number = $"TRY_CONVERT(decimal(38, 0), NULLIF({field}, N''))";
                keys.Add(EmptyLast($"NULLIF({field}, N'')"));
                keys.Add(EmptyLast(number));
                keys.Add(number + direction);
                keys.Add(field + direction);
                break;
            default:
                keys.Add(EmptyLast(field));
                keys.Add(field + direction);
                break;
        }

        // SQL Server يرفض تكرار العمود نفسه في ORDER BY.
        if (kind != Kind.Time) keys.Add(time + " DESC");
        if (name != "SaleNumber") keys.Add(alias + ".SaleNumber DESC");
        keys.Add(alias + ".SaleID");
        keys.Add(alias + ".LineOrder");
        return string.Join(", ", keys);
    }

    private static string EmptyLast(string expression) => $"CASE WHEN {expression} IS NULL THEN 1 ELSE 0 END";
}
