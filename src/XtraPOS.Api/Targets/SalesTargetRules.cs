namespace XtraPOS.Api.Targets;

/// <summary>
/// «أهداف البائعين» (المالك 19 ديسمبر 2026) بلا قاعدة بيانات، لتُختبر وحدها.
/// الهدف حسب الشيفت (صباحي/مسائي/الكل = كل شيفت على حدة) في كل فرع، أو حسب الموظف (واحد/الكل = كل موظف على حدة).
/// قيمة الهدف لكل شيفت في اليوم، أو لكل موظف في اليوم، بين تاريخ البداية والنهاية.
/// </summary>
public static class SalesTargetRules
{
    public const string ScopeShift = "Shift";
    public const string ScopeEmployee = "Employee";
    public const string ShiftMorning = "Morning";
    public const string ShiftEvening = "Evening";
    public const string ShiftAll = "All";
    public const string DefaultEveningStart = "16:00";
    public const int MaxTargets = 300;
    public const int MaxReportDays = 62;

    public static readonly IReadOnlyList<string> Metrics = ["ItemQty", "SalesTotal", "MemberLink", "MemberRegister", "CustomerNotes", "DrawerMatch", "OfferCount"];

    public static string MetricLabel(string metric) => metric switch
    {
        "ItemQty" => "كمية مبيعات صنف",
        "SalesTotal" => "مجموع المبيعات",
        "MemberLink" => "ربط عضوية زبائن",
        "MemberRegister" => "تسجيل عضوية زبائن",
        "CustomerNotes" => "ملاحظات الزبائن",
        "DrawerMatch" => "صحة عد الجرار",
        "OfferCount" => "عدد العروض المبيوعة",
        _ => metric,
    };

    public static string ShiftLabel(string shift) => shift == ShiftEvening ? "الشيفت المسائي" : "الشيفت الصباحي";

    public static bool IsMetric(string? metric) => metric is not null && Metrics.Contains(metric);

    /// <summary>«HH:mm» صالح بين 01:00 و23:00، وإلا 16:00.</summary>
    public static TimeSpan NormalizeEveningStart(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)
            && TimeSpan.TryParseExact(text.Trim(), @"hh\:mm", null, out var value)
            && value >= TimeSpan.FromHours(1) && value <= TimeSpan.FromHours(23))
        {
            return value;
        }

        return TimeSpan.FromHours(16);
    }

    public static string FormatTime(TimeSpan value) => $"{(int)value.TotalHours:00}:{value.Minutes:00}";

    public static string ShiftAt(TimeSpan localTime, TimeSpan eveningStart) => localTime < eveningStart ? ShiftMorning : ShiftEvening;

    /// <summary>هل ينطبق هدف الشيفت على هذا الشيفت؟ (الكل = كل شيفت على حدة).</summary>
    public static bool AppliesToShift(string? targetShift, string shift) =>
        string.IsNullOrEmpty(targetShift) || targetShift == ShiftAll || targetShift == shift;

    /// <summary>القيمة المطلوبة: أكبر من صفر حتى مليار، بخانتين عشريتين.</summary>
    public static decimal? NormalizeValue(decimal? value)
    {
        if (value is not decimal number || number <= 0 || number > 1_000_000_000m) return null;
        return Math.Round(number, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>نسبة الإنجاز (0 فأكثر، بلا سقف)، منزلة واحدة.</summary>
    public static decimal Percent(decimal actual, decimal target) =>
        target <= 0 ? 0 : Math.Round(Math.Max(0, actual) / target * 100m, 1, MidpointRounding.AwayFromZero);

    /// <summary>
    /// حدث محسوب نحو هدف: بيع (القيمة = مجموع الفاتورة)، سطر صنف (القيمة = الكمية)، عضوية، ملاحظة، عد جرار مطابق.
    /// عرض مبيع (القيمة = العدد، والمرتجع سالب، ومعه مبيعاته وربحه؛ الربح null إن جُهلت التكلفة).
    /// Local = الوقت بتوقيت المحل.
    /// </summary>
    public sealed record TargetEvent(string Metric, Guid BranchId, Guid? UserId, DateTime Local, decimal Value, string? ItemNumber = null,
        Guid? OfferId = null, decimal Sales = 0m, decimal? Profit = null);

    public sealed record Target(
        Guid TargetId,
        string ScopeType,
        string? ShiftKind,
        Guid? UserId,
        string? UserName,
        string Metric,
        Guid? ItemId,
        string? ItemNumber,
        string? ItemName,
        decimal TargetValue,
        DateOnly StartDate,
        DateOnly EndDate);

    /// <summary>سطر نتيجة: هدف واحد لشيفت في فرع في يوم، أو لموظف في يوم.</summary>
    public sealed record ResultRow(
        Guid TargetId,
        DateOnly Date,
        string Metric,
        string ScopeType,
        string? Shift,
        Guid? BranchId,
        Guid? UserId,
        decimal Target,
        decimal Actual,
        decimal? Sales = null,
        decimal? Profit = null)
    {
        public decimal Percent => SalesTargetRules.Percent(Actual, Target);
        public bool Achieved => Actual >= Target;
    }

    public static bool Matches(Target target, TargetEvent entry) =>
        entry.Metric == target.Metric && target.Metric switch
        {
            "ItemQty" => string.Equals(entry.ItemNumber?.Trim(), target.ItemNumber?.Trim(), StringComparison.OrdinalIgnoreCase),
            // ItemId في هدف العروض = العرض، وفارغ = كل العروض.
            "OfferCount" => target.ItemId is null || target.ItemId == entry.OfferId,
            _ => true,
        };

    private static ResultRow Row(Target target, DateOnly day, string? shift, Guid? branch, Guid? user, List<TargetEvent> entries) =>
        target.Metric == "OfferCount"
            ? new ResultRow(target.TargetId, day, target.Metric, target.ScopeType, shift, branch, user, target.TargetValue, entries.Sum(entry => entry.Value),
                entries.Sum(entry => entry.Sales), entries.All(entry => entry.Profit is not null) ? entries.Sum(entry => entry.Profit) : null)
            : new ResultRow(target.TargetId, day, target.Metric, target.ScopeType, shift, branch, user, target.TargetValue, entries.Sum(entry => entry.Value));

    /// <summary>
    /// نتائج الأهداف لكل يوم من الفترة. شيفت: سطر لكل فرع × شيفت ينطبق (فروع الأحداث، ومعها كل فرع مُمرَّر).
    /// موظف: سطر للموظف المحدد كل يوم، أو لكل موظف له حدث في ذلك اليوم عند «الكل».
    /// الأيام المستقبلية لا تُحسب، ولا الشيفت المسائي لليوم قبل بدايته.
    /// </summary>
    public static List<ResultRow> Evaluate(
        IEnumerable<Target> targets,
        IReadOnlyList<TargetEvent> events,
        DateOnly from,
        DateOnly to,
        DateTime nowLocal,
        TimeSpan eveningStart,
        IReadOnlyCollection<Guid> branches)
    {
        var today = DateOnly.FromDateTime(nowLocal);
        var rows = new List<ResultRow>();
        var byDay = events.GroupBy(entry => DateOnly.FromDateTime(entry.Local)).ToDictionary(group => group.Key, group => group.ToList());
        foreach (var target in targets)
        {
            var start = target.StartDate > from ? target.StartDate : from;
            var end = target.EndDate < to ? target.EndDate : to;
            if (end > today) end = today;
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                var list = byDay.TryGetValue(day, out var found) ? found : null;
                var dayEvents = list is null ? [] : list.Where(entry => Matches(target, entry)).ToList();
                if (target.ScopeType == ScopeShift)
                {
                    var branchSet = new HashSet<Guid>(branches);
                    foreach (var entry in dayEvents) branchSet.Add(entry.BranchId);
                    foreach (var shift in new[] { ShiftMorning, ShiftEvening })
                    {
                        if (!AppliesToShift(target.ShiftKind, shift)) continue;
                        if (day == today && shift == ShiftEvening && nowLocal.TimeOfDay < eveningStart) continue;
                        foreach (var branch in branchSet)
                        {
                            rows.Add(Row(target, day, shift, branch, null, dayEvents
                                .Where(entry => entry.BranchId == branch && ShiftAt(entry.Local.TimeOfDay, eveningStart) == shift).ToList()));
                        }
                    }
                }
                else
                {
                    // «الكل»: كل موظف عمل ذلك اليوم (له أي حدث)، حتى من لم يحقق شيئاً من هذا الهدف.
                    var users = target.UserId is Guid one
                        ? [one]
                        : (list ?? []).Where(entry => entry.UserId is not null).Select(entry => entry.UserId!.Value).Distinct().ToList();
                    foreach (var user in users)
                    {
                        rows.Add(Row(target, day, null, null, user, dayEvents.Where(entry => entry.UserId == user).ToList()));
                    }
                }
            }
        }

        return rows;
    }
}
