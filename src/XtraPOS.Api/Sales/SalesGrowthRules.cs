using System.Globalization;

namespace XtraPOS.Api.Sales;

/// <summary>مبيعات يوم واحد للمقارنة: اليوم كله، وحتى نفس الساعة، والوردية كلها، والوردية حتى نفس الساعة.</summary>
public sealed record GrowthDaySales(DateOnly Date, decimal Full, decimal SoFar, decimal ShiftFull, decimal ShiftSoFar);

/// <summary>
/// مؤشر واحد على شاشة البيع. Growth = نسبة النمو (+) أو التراجع (−) مقابل الأساس حتى نفس الساعة؛
/// Progress = نسبة ما تحقق من مبيعات الأساس لليوم (أو الوردية) كاملاً، كشريط التقدم في النظام القديم.
/// </summary>
public sealed record GrowthGauge(
    string Label,
    decimal Actual,
    decimal? Baseline,
    decimal? BaselineFull,
    int? GrowthPercent,
    int? ProgressPercent,
    int Samples);

/// <summary>نافذة الوردية الحالية بالتوقيت المحلي. To = 24:00 للوردية التي تنتهي آخر اليوم.</summary>
public sealed record GrowthShift(string Label, TimeSpan From, TimeSpan To);

/// <summary>
/// «مؤشر نسبة النمو اليومي والوردية» على شاشة البيع (المالك 14 ديسمبر 2026)، منقول من النظام القديم:
/// OrdersFormArabic.SalesLevelBackgroundWorker يقارن مبيعات الفرع اليوم (وفي الوردية الحالية) بمتوسط مبيعات
/// نفس يوم الأسبوع، في نفس الأسبوع من الشهر (1-7، 8-14، 15-21، 22-28)، ونفس الشهر في السنوات السابقة،
/// ولا يُحسب في المتوسط إلا الأيام التي فيها مبيعات. هذه هي المعادلة الافتراضية «legacy».
/// وتُضاف مقاييس دولية مبسطة: نفس اليوم من الأسبوع الماضي، متوسط آخر 4 أسابيع، نفس اليوم من العام الماضي.
/// الشهر ميلادي افتراضياً، أو هجري (كأعمدة SaleMonthHijri في النظام القديم، بتقويم HijriCalendar).
/// </summary>
public static class SalesGrowthRules
{
    public const string Legacy = "legacy";
    public const string LastWeek = "lastWeek";
    public const string FourWeeks = "fourWeeks";
    public const string LastYear = "lastYear";
    public const string Gregorian = "gregorian";
    public const string Hijri = "hijri";
    public const string DefaultShiftStart = "16:00";

    /// <summary>كم سنة سابقة تدخل في متوسط معادلة النظام القديم.</summary>
    public const int LegacyYears = 5;

    public static readonly IReadOnlyList<string> Formulas = [Legacy, LastWeek, FourWeeks, LastYear];

    private static readonly HijriCalendar HijriCalendar = new();

    public static string NormalizeFormula(string? formula) =>
        Formulas.FirstOrDefault(item => string.Equals(item, formula?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Legacy;

    public static string NormalizeCalendar(string? calendar) =>
        string.Equals(calendar?.Trim(), Hijri, StringComparison.OrdinalIgnoreCase) ? Hijri : Gregorian;

    /// <summary>بداية الوردية المسائية HH:mm بين 06:00 و22:00، وإلا 16:00 (تقسيم النظام القديم صباحي/مسائي).</summary>
    public static TimeSpan NormalizeShiftStart(string? text)
    {
        if (TimeOnly.TryParseExact(text?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            && time >= new TimeOnly(6, 0) && time <= new TimeOnly(22, 0))
        {
            return time.ToTimeSpan();
        }

        return new TimeSpan(16, 0, 0);
    }

    /// <summary>الوردية التي فيها الوقت الحالي: صباحية من أول اليوم حتى بداية المسائية، ثم مسائية حتى آخر اليوم.</summary>
    public static GrowthShift ShiftAt(TimeSpan now, TimeSpan eveningStart) =>
        now < eveningStart
            ? new GrowthShift("الوردية الصباحية", TimeSpan.Zero, eveningStart)
            : new GrowthShift("الوردية المسائية", eveningStart, TimeSpan.FromHours(24));

    /// <summary>الأسبوع من الشهر كما في النظام القديم: 1-7، 8-14، 15-21، ثم 22 وما بعده.</summary>
    public static int WeekOfMonth(int day) => day <= 7 ? 1 : day <= 14 ? 2 : day <= 21 ? 3 : 4;

    /// <summary>أيام الأساس التي يُقارن بها اليوم، حسب المعادلة والتقويم. الأقدم لا يهم ترتيبه.</summary>
    public static IReadOnlyList<DateOnly> BaselineDates(DateOnly today, string? formula, string? calendar)
    {
        var chosen = NormalizeFormula(formula);
        var hijri = NormalizeCalendar(calendar) == Hijri;
        return chosen switch
        {
            LastWeek => [today.AddDays(-7)],
            FourWeeks => [today.AddDays(-7), today.AddDays(-14), today.AddDays(-21), today.AddDays(-28)],
            LastYear => [hijri ? HijriYearAgo(today) : today.AddDays(-364)],
            _ => hijri ? LegacyHijriDates(today) : LegacyGregorianDates(today),
        };
    }

    private static List<DateOnly> LegacyGregorianDates(DateOnly today)
    {
        var (first, last) = WeekRange(today.Day);
        var dates = new List<DateOnly>();
        for (var back = 1; back <= LegacyYears; back++)
        {
            var year = today.Year - back;
            if (year < 1) break;
            var days = DateTime.DaysInMonth(year, today.Month);
            for (var day = first; day <= Math.Min(last, days); day++)
            {
                var date = new DateOnly(year, today.Month, day);
                if (date.DayOfWeek == today.DayOfWeek) dates.Add(date);
            }
        }

        return dates;
    }

    private static List<DateOnly> LegacyHijriDates(DateOnly today)
    {
        var moment = today.ToDateTime(TimeOnly.MinValue);
        var year = HijriCalendar.GetYear(moment);
        var month = HijriCalendar.GetMonth(moment);
        var (first, last) = WeekRange(HijriCalendar.GetDayOfMonth(moment));
        var dates = new List<DateOnly>();
        for (var back = 1; back <= LegacyYears; back++)
        {
            var hijriYear = year - back;
            if (hijriYear < 1) break;
            var days = HijriCalendar.GetDaysInMonth(hijriYear, month);
            for (var day = first; day <= Math.Min(last, days); day++)
            {
                var date = DateOnly.FromDateTime(HijriCalendar.ToDateTime(hijriYear, month, day, 0, 0, 0, 0));
                if (date.DayOfWeek == today.DayOfWeek) dates.Add(date);
            }
        }

        return dates;
    }

    /// <summary>النظام القديم: الأسبوع الرابع يأخذ 22-28 حتى لو كان اليوم 29 أو 30 أو 31.</summary>
    private static (int First, int Last) WeekRange(int day)
    {
        var week = WeekOfMonth(day);
        return ((week - 1) * 7 + 1, week * 7);
    }

    /// <summary>نفس اليوم من العام الهجري الماضي، مُزاحاً إلى أقرب يوم بنفس اسم اليوم (عادة قبل 357 يوماً).</summary>
    public static DateOnly HijriYearAgo(DateOnly today)
    {
        var moment = today.ToDateTime(TimeOnly.MinValue);
        var target = DateOnly.FromDateTime(HijriCalendar.AddYears(moment, -1));
        var shift = ((int)today.DayOfWeek - (int)target.DayOfWeek + 7) % 7;
        if (shift > 3) shift -= 7;
        return target.AddDays(shift);
    }

    /// <summary>
    /// يحسب المؤشر. الأساس = متوسط أيام الأساس التي فيها مبيعات (في اليوم أو الوردية) كما في النظام القديم.
    /// النمو يقارن ما بيع حتى الآن بما بيع في أيام الأساس حتى نفس الساعة، فلا يظهر تراجع وهمي أول النهار.
    /// </summary>
    public static GrowthGauge Gauge(string label, decimal actual, IEnumerable<(decimal SoFar, decimal Full)> baselineDays)
    {
        var days = baselineDays.Where(day => day.Full > 0).ToList();
        if (days.Count == 0) return new GrowthGauge(label, Round(actual), null, null, null, null, 0);
        var soFar = days.Average(day => day.SoFar);
        var full = days.Average(day => day.Full);
        int? growth = soFar > 0 ? Percent((actual - soFar) / soFar) : null;
        int? progress = full > 0 ? Percent(actual / full) : null;
        return new GrowthGauge(label, Round(actual), Round(soFar), Round(full), growth, progress, days.Count);
    }

    public static GrowthGauge DayGauge(decimal actual, IEnumerable<GrowthDaySales> baseline) =>
        Gauge("اليوم", actual, baseline.Select(day => (day.SoFar, day.Full)));

    public static GrowthGauge ShiftGauge(string label, decimal actual, IEnumerable<GrowthDaySales> baseline) =>
        Gauge(label, actual, baseline.Select(day => (day.ShiftSoFar, day.ShiftFull)));

    /// <summary>وصف قصير للأساس يظهر تحت المؤشرين.</summary>
    public static string Describe(string? formula, string? calendar)
    {
        var chosen = NormalizeFormula(formula);
        var hijri = NormalizeCalendar(calendar) == Hijri;
        var month = hijri ? "الشهر الهجري" : "الشهر";
        return chosen switch
        {
            LastWeek => "مقابل نفس اليوم من الأسبوع الماضي",
            FourWeeks => "مقابل متوسط نفس اليوم في آخر 4 أسابيع",
            LastYear => hijri ? "مقابل نفس اليوم من العام الهجري الماضي" : "مقابل نفس اليوم من العام الماضي",
            _ => $"مقابل متوسط نفس اليوم ونفس الأسبوع من {month} في السنوات السابقة",
        };
    }

    private static int Percent(decimal ratio)
    {
        var value = Math.Round(ratio * 100m, 0, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(value, -999m, 9999m);
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
