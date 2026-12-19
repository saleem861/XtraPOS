namespace XtraPOS.Api.Inventory;

/// <summary>
/// يوم واحد من سلسلة بيع صنف في فرع (بوحدة الصنف الداخلي مالك المخزون).
/// InStock: معروف من أرصدة VellPOS (true/false)، أو null في أيام أرشيف النظام القديم حيث لا رصيد موثوق.
/// </summary>
public readonly record struct ReorderDay(DateOnly Date, decimal Sold, bool? InStock);

/// <summary>أرقام الطلب لصنف في فرع واحد، من آخر 60 يوماً.</summary>
public sealed record ReorderBranchFigures(
    int WindowDays,
    int InStockDays,
    decimal SoldQuantity,
    decimal DailyDemand,
    decimal SalesStdDev,
    decimal MaxDailySold,
    int CappedDays,
    decimal SafetyStock,
    decimal ReorderPoint);

/// <summary>مجموع الفروع لصنف واحد مع مدة التوريد من التاجر.</summary>
public sealed record ReorderTotals(decimal DailyDemand, decimal SalesStdDev, decimal LeadTimeDays, decimal SafetyStock, decimal ReorderPoint);

/// <summary>مدة التوريد التلقائية: من أين أُخذت (الصنف، أو تاجره، أو الافتراضي) وعدد التوريدات التي حُسبت منها.</summary>
public sealed record ReorderLeadTime(decimal Days, string Source, int Deliveries);

public static class ReorderLeadSources
{
    public const string Item = "Item";
    public const string Supplier = "Supplier";
    public const string Default = "Default";
    public const string Manual = "Manual";
}

/// <summary>
/// معادلات الطلب المعتمدة (المالك 19 ديسمبر 2026، ملف «معاينة معادلات الطلب»):
/// متوسط الطلب اليومي = المباع في أيام التوفر ÷ أيام التوفر (آخر 60 يوماً).
/// مخزون الأمان = 1.65 × الانحراف المعياري للبيع اليومي × √مدة التوريد (تغطية 95%).
/// نقطة إعادة الطلب = متوسط الطلب × مدة التوريد + مخزون الأمان.
/// يوم بيع يزيد عن 3 أضعاف الوسيط (بيع جملة لزبون واحد مثلاً) يُحسب بثلاثة أضعاف الوسيط فقط.
/// الفرع يتزوّد من المخزن خلال يوم، فمدة توريده يوم واحد؛ المجموع يأخذ مدة توريد التاجر.
/// </summary>
public static class ReorderRules
{
    public const int WindowDays = 60;
    public const decimal ServiceFactor = 1.65m;
    public const decimal BranchLeadTimeDays = 1m;
    public const decimal SpikeFactor = 3m;
    public const int MinPositiveDaysForCap = 5;
    public const int MinDemandDays = 3;
    public const int MinGapStreakDays = 3;
    public const decimal DefaultLeadTimeDays = 7m;
    public const decimal MinLeadTimeDays = 1m;
    public const decimal MaxLeadTimeDays = 90m;

    /// <summary>
    /// أيام النظام القديم بلا رصيد: سلسلة أيام متتالية بلا بيع تُعدّ انقطاعاً إذا طالت عن 3 أيام وعن 3 أضعاف
    /// متوسط الفترة بين أيام البيع فيها؛ وغير ذلك يُعدّ الصنف متوفراً لكن لم يُطلب.
    /// صنف بلا أي بيع في أيام الأرشيف (لم يُربط رقمه بالأرشيف، أو كان مقطوعاً) لا تُحسب له تلك الأيام أصلاً،
    /// حتى لا تُقسم مبيعات VellPOS القليلة على شهرين كاملين.
    /// </summary>
    public static bool[] ResolveInStock(IReadOnlyList<ReorderDay> days)
    {
        var result = new bool[days.Count];
        var unknownDays = days.Count(day => day.InStock is null);
        var saleDays = days.Count(day => day.InStock is null && day.Sold > 0);
        var averageGap = saleDays > 0 ? (decimal)unknownDays / saleDays : decimal.MaxValue;
        var streakLimit = saleDays > 0 ? Math.Max(MinGapStreakDays, (int)Math.Ceiling(SpikeFactor * averageGap)) : 0;
        var index = 0;
        while (index < days.Count)
        {
            var day = days[index];
            if (day.Sold > 0)
            {
                result[index++] = true;
                continue;
            }

            if (day.InStock is bool known)
            {
                result[index++] = known;
                continue;
            }

            var end = index;
            while (end < days.Count && days[end].Sold <= 0 && days[end].InStock is null) end++;
            var outOfStock = end - index >= streakLimit;
            for (var position = index; position < end; position++) result[position] = !outOfStock;
            index = end;
        }

        return result;
    }

    public static ReorderBranchFigures Branch(IReadOnlyList<ReorderDay> days)
    {
        var inStock = ResolveInStock(days);
        var values = new List<decimal>();
        decimal sold = 0m;
        for (var index = 0; index < days.Count; index++)
        {
            sold += days[index].Sold;
            if (inStock[index]) values.Add(Math.Max(days[index].Sold, 0m));
        }

        var positives = values.Where(value => value > 0).OrderBy(value => value).ToList();
        var capped = 0;
        if (positives.Count >= MinPositiveDaysForCap)
        {
            var cap = SpikeFactor * Median(positives);
            for (var index = 0; index < values.Count; index++)
            {
                if (values[index] <= cap) continue;
                values[index] = cap;
                capped++;
            }
        }

        var total = values.Sum();
        var demand = values.Count == 0 ? 0m : total / Math.Max(values.Count, MinDemandDays);
        var deviation = StdDev(values);
        var safety = Safety(deviation, BranchLeadTimeDays);
        return new ReorderBranchFigures(
            days.Count,
            values.Count,
            Math.Round(sold, 4),
            Math.Round(demand, 6),
            Math.Round(deviation, 6),
            values.Count == 0 ? 0m : Math.Round(values.Max(), 4),
            capped,
            safety,
            Math.Round(demand * BranchLeadTimeDays + safety, 4));
    }

    /// <summary>مجموع الفروع: السرعات تُجمع، والانحراف = جذر مجموع المربعات (فروع مستقلة)، والأمان بمدة توريد التاجر.</summary>
    public static ReorderTotals Totals(IEnumerable<(decimal DailyDemand, decimal SalesStdDev)> branches, decimal leadTimeDays)
    {
        decimal demand = 0m, variance = 0m;
        foreach (var (rate, deviation) in branches)
        {
            demand += Math.Max(rate, 0m);
            variance += deviation * deviation;
        }

        var lead = ClampLead(leadTimeDays);
        var totalDeviation = Sqrt(variance);
        var safety = Safety(totalDeviation, lead);
        return new ReorderTotals(Math.Round(demand, 6), Math.Round(totalDeviation, 6), lead, safety, Math.Round(demand * lead + safety, 4));
    }

    public static decimal Safety(decimal deviation, decimal leadTimeDays) =>
        Math.Round(ServiceFactor * Math.Max(deviation, 0m) * Sqrt(Math.Max(leadTimeDays, 0m)), 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// مدة التوريد من فواتير الشراء (فيها تاريخ الاستلام فقط): متوسط الأيام بين توريدين متتاليين للصنف،
    /// وإن لم يكن له توريدان في الفترة فمتوسط تاجره، ثم 7 أيام.
    /// </summary>
    public static ReorderLeadTime AutoLeadTime(IEnumerable<DateOnly> itemDeliveries, IEnumerable<DateOnly>? supplierDeliveries)
    {
        var item = itemDeliveries.Distinct().Order().ToList();
        if (item.Count >= 2) return new ReorderLeadTime(AverageGap(item), ReorderLeadSources.Item, item.Count);
        var supplier = (supplierDeliveries ?? []).Distinct().Order().ToList();
        if (supplier.Count >= 2) return new ReorderLeadTime(AverageGap(supplier), ReorderLeadSources.Supplier, supplier.Count);
        return new ReorderLeadTime(DefaultLeadTimeDays, ReorderLeadSources.Default, item.Count);
    }

    public static decimal EffectiveLeadTime(decimal? manual, decimal? auto) => ClampLead(manual ?? auto ?? DefaultLeadTimeDays);

    public static decimal RequireManualLeadTime(decimal? days) =>
        days is decimal value && value >= MinLeadTimeDays && value <= MaxLeadTimeDays
            ? Math.Round(value, 1, MidpointRounding.AwayFromZero)
            : throw new InventoryException($"مدة التوريد من {MinLeadTimeDays:0} إلى {MaxLeadTimeDays:0} يوماً.");

    public static string LeadSourceLabel(string? source) => source switch
    {
        ReorderLeadSources.Manual => "معدّلة يدوياً",
        ReorderLeadSources.Item => "من فواتير الصنف",
        ReorderLeadSources.Supplier => "من فواتير التاجر",
        _ => "افتراضية",
    };

    private static decimal ClampLead(decimal days) => Math.Clamp(Math.Round(days, 1, MidpointRounding.AwayFromZero), MinLeadTimeDays, MaxLeadTimeDays);

    private static decimal AverageGap(IReadOnlyList<DateOnly> dates) =>
        ClampLead((decimal)(dates[^1].DayNumber - dates[0].DayNumber) / (dates.Count - 1));

    private static decimal Median(IReadOnlyList<decimal> sorted) =>
        sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2m;

    private static decimal StdDev(IReadOnlyList<decimal> values)
    {
        if (values.Count < 2) return 0m;
        var mean = values.Sum() / values.Count;
        var squares = values.Sum(value => (value - mean) * (value - mean));
        return Sqrt(squares / (values.Count - 1));
    }

    private static decimal Sqrt(decimal value) => value <= 0m ? 0m : (decimal)Math.Sqrt((double)value);
}
