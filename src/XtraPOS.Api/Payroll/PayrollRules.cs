using System.Globalization;
using System.Text.Json;
using XtraPOS.Api.Sales;

namespace XtraPOS.Api.Payroll;

/// <summary>إعدادات «الرواتب والمستحقات». الافتراضي هو السياسة البسيطة: لا خصم ولا عمل إضافي ولا علاوات تلقائية.</summary>
public sealed record PayrollSettings
{
    public const string Calendar = "Calendar";
    public const string Thirty = "Thirty";

    /// <summary>أول يوم تُحسب مستحقاته هنا. ما قبله خارج النظام. بدونه لا يُعتمد ولا يُدفع شيء.</summary>
    public DateOnly? StartDate { get; init; }
    public bool Bank { get; init; } = true;
    public bool PartialPay { get; init; } = true;
    /// <summary>توقيع الاستلام ببصمة هاتف الموظف.</summary>
    public bool Passkey { get; init; } = true;
    /// <summary>شاشة «مستحقاتي» للموظف.</summary>
    public bool EmployeeAccount { get; init; } = true;
    public bool Advances { get; init; } = true;
    /// <summary>الشهر الناقص: على أيام الشهر الفعلية، أو على 30 يوماً.</summary>
    public string MonthBasis { get; init; } = Calendar;
    public bool Allowances { get; init; }
    public bool Leaves { get; init; }
    public bool Overtime { get; init; }
    public decimal OvertimeAfterHours { get; init; } = 8m;
    public decimal OvertimeFactor { get; init; } = 1.5m;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static PayrollSettings Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<PayrollSettings>(json, Json) ?? new();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public string? Problem(DateOnly today) =>
        StartDate is DateOnly start && (start < new DateOnly(2020, 1, 1) || start > today.AddYears(1)) ? "تاريخ البداية غير صحيح."
        : MonthBasis is not (Calendar or Thirty) ? "اختر أساس حساب الشهر."
        : OvertimeAfterHours is < 1 or > 24 ? "ساعات اليوم قبل الإضافي بين 1 و24."
        : OvertimeFactor is < 1 or > 5 ? "معامل العمل الإضافي بين 1 و5."
        : null;
}

public sealed record PayrollAllowance(string Label, decimal MonthlyAmount, DateOnly From, DateOnly? To);

public sealed record PayrollLeave(bool Paid, DateOnly From, DateOnly To, decimal? HoursPerDay);

/// <summary>ما اعتُمد عن يوم في قسائم سابقة. Kind: Wage أو Allowance أو Overtime.</summary>
public sealed record PayrollCovered(DateOnly Date, string Kind, decimal Amount);

/// <summary>إضافة أو خصم معتمد، أو سلفة. Remaining: ما لم يدخل قسيمة بعد. Suggested: القسط المقترح للسلفة.</summary>
public sealed record PayrollOpenItem(Guid Id, string Kind, string Label, decimal Remaining, DateOnly Date, decimal? Suggested = null);

public sealed record PayrollInput(
    Guid EmployeeId, DateOnly Start, DateOnly Through, IReadOnlyCollection<StaffPayRate> Rates, IReadOnlyCollection<WorkedDay> Worked, IReadOnlyCollection<PayrollCovered> Covered,
    PayrollSettings Settings)
{
    public DateOnly? EmployedFrom { get; init; }
    public DateOnly? EmployedTo { get; init; }
    public IReadOnlyCollection<PayrollAllowance> Allowances { get; init; } = [];
    public IReadOnlyCollection<PayrollLeave> Leaves { get; init; } = [];
    public IReadOnlyCollection<PayrollOpenItem> Items { get; init; } = [];
    public IReadOnlyCollection<PayrollOpenItem> Advances { get; init; } = [];
    /// <summary>أيام فيها دوام لم يُحسم: لا يُسترد عنها شيء سبق اعتماده حتى تُحسم.</summary>
    public IReadOnlySet<DateOnly> Unsettled { get; init; } = new HashSet<DateOnly>();
    /// <summary>ما اختار المسؤول خصمه من بند أو سلفة بدل المقترح. صفر = ليس في هذه القسيمة.</summary>
    public IReadOnlyDictionary<Guid, decimal> Chosen { get; init; } = new Dictionary<Guid, decimal>();
}

/// <summary>سطر في القسيمة. الخصم وقسط السلفة سالبان. Open: الباقي على البند أو السلفة قبل هذه القسيمة.</summary>
public sealed record PayrollLine(string Kind, string Label, decimal? Quantity, decimal? Rate, decimal Amount, Guid? SourceId = null, decimal? Open = null);

public sealed record PayrollDay(DateOnly Date, string Kind, Guid? BranchId, decimal Minutes, decimal Amount);

/// <param name="Gross">الأجر والإضافات.</param>
/// <param name="Deductions">الخصميات وأقساط السلف، موجبة.</param>
public sealed record PayrollDraft(
    DateOnly From, DateOnly To, IReadOnlyList<PayrollLine> Lines, IReadOnlyList<PayrollDay> Days, decimal Gross, decimal Deductions, IReadOnlyList<string> Problems)
{
    public decimal Net => Gross - Deductions;
    public decimal Minutes => Days.Where(day => day.Kind == PayrollRules.Wage).Sum(day => day.Minutes);
}

/// <summary>
/// محرك احتساب المستحقات (تصميم المالك 27 ديسمبر 2026). لكل يوم أجر مستحق، والقسيمة تأخذ ما لم يُعتمد منه بعد:
/// فلا يُدفع يوم مرتين مهما تداخلت القسائم اليومية والأسبوعية والشهرية، وتصحيح يوم معتمد يظهر فرقاً في القسيمة التالية. قواعد بحتة.
/// </summary>
public static class PayrollRules
{
    public const string Wage = "Wage";
    public const string Allowance = "Allowance";
    public const string Overtime = "Overtime";
    public const string Extra = "Extra";
    public const string Correction = "Correction";
    public const string AdvanceRepay = "Advance";

    public const string Opening = "Opening";
    public const string Shortage = "Shortage";

    /// <summary>أنواع البنود اليدوية: الرمز، الاسم، هل يُضاف أم يُخصم.</summary>
    public static readonly IReadOnlyList<(string Kind, string Label, bool Adds)> ItemKinds =
    [
        ("Bonus", "مكافأة", true),
        ("ExtraWork", "عمل إضافي", true),
        ("Incentive", "حافز أو عمولة", true),
        ("EndOfService", "مكافأة نهاية خدمة", true),
        (Opening, "مستحق سابق قبل بدء النظام", true),
        ("Refund", "إرجاع مبلغ", true),
        (Shortage, "نقص جرار", false),
        ("Absence", "غياب أو تأخير", false),
        ("Deduction", "خصم آخر", false),
    ];

    /// <summary>دفعة لا تعتبر رقماً أقل من قرش واحد فرقاً.</summary>
    private const decimal Cent = 0.01m;

    public static bool Adds(string kind) => ItemKinds.First(item => item.Kind == kind).Adds;

    public static string ItemLabel(string kind) => ItemKinds.FirstOrDefault(item => item.Kind == kind).Label ?? kind;

    public static decimal Round(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    /// <summary>نصيب يوم من مبلغ شهري. الشهر الكامل = المبلغ كاملاً في الحالتين.</summary>
    public static decimal DayShare(decimal monthly, DateOnly day, string basis)
    {
        var length = DateTime.DaysInMonth(day.Year, day.Month);
        if (basis != PayrollSettings.Thirty) return monthly / length;
        if (day.Day == 31) return 0m;
        return monthly / 30m * (day.Day == length && length < 30 ? 30 - length + 1 : 1);
    }

    /// <summary>هل حان موعد القسيمة حسب دورتها؟ قبله يظهر المستحق المتراكم فقط.</summary>
    public static bool IsDue(string? cycle, DateOnly from, DateOnly through) => cycle switch
    {
        "Monthly" => from.Year != through.Year || from.Month != through.Month || through.Day == DateTime.DaysInMonth(through.Year, through.Month),
        "Weekly" => through.DayNumber - from.DayNumber >= 6,
        _ => true,
    };

    public static string DefaultCycle(string? type) => type == WageCostRules.Monthly ? "Monthly" : type == WageCostRules.Daily ? "Daily" : "Weekly";

    private sealed record Earned(DateOnly Date, string Kind, string Type, string Label, decimal Rate, decimal Quantity, decimal Amount, decimal Minutes, IReadOnlyList<(Guid? BranchId, decimal Weight)> Places);

    public static PayrollDraft Build(PayrollInput input)
    {
        var problems = new List<string>();
        var worked = input.Worked.Where(day => day.Date >= input.Start && day.Date <= input.Through).ToLookup(day => day.Date);
        var covered = input.Covered.ToLookup(entry => (entry.Date, entry.Kind));
        var earned = new List<Earned>();
        for (var day = input.Start; day <= input.Through; day = day.AddDays(1)) earned.AddRange(EarnedOn(input, day, worked[day].ToList(), problems));

        var lines = new List<PayrollLine>();
        var days = new List<PayrollDay>();
        void Take(Earned part, decimal amount, decimal minutes)
        {
            // تكلفة اليوم على الفروع التي عمل فيها حسب دقائقه، ومجموعها هو المبلغ نفسه.
            var places = part.Places.Count > 0 ? part.Places : [(null, 1m)];
            var weight = places.Sum(place => place.Weight);
            var left = amount;
            for (var index = 0; index < places.Count; index++)
            {
                var share = index == places.Count - 1 ? left : Math.Round(amount * places[index].Weight / weight, 6);
                left -= share;
                days.Add(new(part.Date, part.Kind, places[index].BranchId, Math.Round(minutes * places[index].Weight / weight, 4), share));
            }
        }

        // أيام جديدة: سطر لكل أجر، والشهري سطر لكل شهر.
        var fresh = earned.Where(part => !covered[(part.Date, part.Kind)].Any() && part.Amount != 0).ToList();
        foreach (var group in fresh.GroupBy(part => (part.Kind, part.Type, part.Label, part.Rate, Month: part.Type == WageCostRules.Monthly ? part.Date.Year * 12 + part.Date.Month : 0)))
        {
            var parts = group.ToList();
            // الشهري المعتمد على دفعات: القسيمة الأخيرة تكمل الراتب بالضبط، بلا فرق قروش من التقريب.
            var before = group.Key.Type == WageCostRules.Monthly
                ? earned.Where(part => part.Kind == group.Key.Kind && part.Label == group.Key.Label && part.Rate == group.Key.Rate && part.Date.Year * 12 + part.Date.Month == group.Key.Month)
                    .Where(part => covered[(part.Date, part.Kind)].Any() && Math.Abs(part.Amount - covered[(part.Date, part.Kind)].Sum(entry => entry.Amount)) < Cent)
                    .Select(part => (Due: part.Amount, Paid: covered[(part.Date, part.Kind)].Sum(entry => entry.Amount))).ToList()
                : [];
            var amount = Round(before.Sum(entry => entry.Due) + parts.Sum(part => part.Amount)) - before.Sum(entry => entry.Paid);
            amount = Round(amount);
            var residue = amount - parts.Sum(part => part.Amount);
            foreach (var part in parts) Take(part, part.Amount + (part == parts[^1] ? residue : 0m), part.Minutes);
            lines.Add(new(group.Key.Kind, group.Key.Label, Math.Round(parts.Sum(part => part.Quantity), 4), group.Key.Rate, amount));
        }

        // أيام معتمدة تغيّر أجرها بعد الاعتماد (تصحيح دوام مثلاً): الفرق وحده، والقسيمة الأصلية كما هي.
        foreach (var entry in input.Covered.Where(entry => entry.Date >= input.Start && entry.Date <= input.Through).GroupBy(entry => (entry.Date, entry.Kind)).OrderBy(entry => entry.Key.Date))
        {
            if (input.Unsettled.Contains(entry.Key.Date)) continue;
            var parts = earned.Where(part => part.Date == entry.Key.Date && part.Kind == entry.Key.Kind).ToList();
            var paid = entry.Sum(part => part.Amount);
            var difference = Round(parts.Sum(part => part.Amount) - paid);
            if (Math.Abs(difference) <= Cent) continue;
            Take(parts.FirstOrDefault() ?? new(entry.Key.Date, entry.Key.Kind, "", "", 0, 0, 0, 0, []), difference, 0);
            lines.Add(new(Correction, $"تصحيح يوم {Text(entry.Key.Date)}: كان {Money(paid)} وصار {Money(parts.Sum(part => part.Amount))}", null, null, difference));
        }

        foreach (var item in input.Items.Where(item => Adds(item.Kind) && item.Remaining > 0 && item.Date <= input.Through).OrderBy(item => item.Date))
        {
            lines.Add(new(item.Kind, item.Label, null, null, item.Remaining, item.Id, item.Remaining));
            // المستحق السابق للنظام ليس تكلفة هذه الفترة.
            if (item.Kind != Opening) days.Add(new(item.Date, Extra, null, 0, item.Remaining));
        }

        var gross = lines.Sum(line => line.Amount);
        var available = Math.Max(0m, gross);
        // الخصم ثم السلف، ولا ينزل الصافي تحت الصفر: ما لم تتسع له القسيمة يبقى للتالية.
        foreach (var (item, kind) in input.Items.Where(item => !Adds(item.Kind) && item.Date <= input.Through).OrderBy(item => item.Date).Select(item => (item, item.Kind))
                     .Concat(input.Advances.Where(advance => advance.Date <= input.Through || input.Chosen.ContainsKey(advance.Id)).OrderBy(advance => advance.Date).Select(advance => (advance, AdvanceRepay))))
        {
            if (item.Remaining <= 0) continue;
            var wanted = input.Chosen.TryGetValue(item.Id, out var chosen) ? chosen : item.Suggested ?? item.Remaining;
            var amount = Round(Math.Clamp(wanted, 0m, Math.Min(item.Remaining, available)));
            available -= amount;
            lines.Add(new(kind, item.Label, null, null, -amount, item.Id, item.Remaining));
        }

        if (gross < 0) problems.Add($"التصحيحات أكبر من المستحق الجديد بـ {Money(-gross)}. تُسوّى من مستحق لاحق.");
        var dates = days.Select(day => day.Date).ToList();
        return new(dates.Count == 0 ? input.Through : dates.Min(), input.Through, lines, Merge(days), gross, -lines.Where(line => line.SourceId is not null && line.Amount < 0).Sum(line => line.Amount), problems);
    }

    /// <summary>صف واحد لكل يوم ونوع وفرع.</summary>
    private static List<PayrollDay> Merge(IEnumerable<PayrollDay> days) =>
        days.GroupBy(day => (day.Date, day.Kind, day.BranchId)).Select(group => new PayrollDay(group.Key.Date, group.Key.Kind, group.Key.BranchId, group.Sum(day => day.Minutes), group.Sum(day => day.Amount))).ToList();

    private static IEnumerable<Earned> EarnedOn(PayrollInput input, DateOnly day, List<WorkedDay> worked, List<string> problems)
    {
        var minutes = worked.Sum(entry => entry.Minutes);
        var places = worked.Where(entry => entry.Minutes > 0).Select(entry => (entry.BranchId, Weight: entry.Minutes)).ToList();
        if (input.EmployedFrom is DateOnly from && day < from || input.EmployedTo is DateOnly to && day > to)
        {
            if (minutes > 0) problems.Add($"دوام يوم {Text(day)} خارج تاريخ العمل المسجل للموظف.");
            yield break;
        }

        var rate = WageCostRules.RateOn(input.Rates, day);
        if (rate is null)
        {
            if (minutes > 0) problems.Add($"يوم {Text(day)} بلا «طبيعة عمل» سارية.");
            yield break;
        }

        if (rate.Type == WageCostRules.None) yield break;
        var leave = input.Settings.Leaves ? input.Leaves.FirstOrDefault(entry => entry.From <= day && day <= entry.To) : null;
        var basis = input.Settings.MonthBasis;
        switch (rate.Type)
        {
            case WageCostRules.Monthly when leave is not { Paid: false }:
                yield return new(day, Wage, rate.Type, $"راتب شهر {day.Month}/{day.Year}", rate.Amount, 1, DayShare(rate.Amount, day, basis), minutes, places);
                break;
            case WageCostRules.Hourly when minutes > 0:
                yield return new(day, Wage, rate.Type, "أجر ساعات", rate.Amount, minutes / 60m, rate.Amount * minutes / 60m, minutes, places);
                break;
            case WageCostRules.Hourly when leave is { Paid: true, HoursPerDay: > 0 }:
                yield return new(day, Wage, rate.Type, "إجازة مدفوعة (ساعات)", rate.Amount, leave.HoursPerDay.Value, rate.Amount * leave.HoursPerDay.Value, 0, []);
                break;
            case WageCostRules.Daily when minutes > 0:
                yield return new(day, Wage, rate.Type, "أجر أيام", rate.Amount, 1, rate.Amount, minutes, places);
                break;
            case WageCostRules.Daily when leave is { Paid: true }:
                yield return new(day, Wage, rate.Type, "إجازة مدفوعة (أيام)", rate.Amount, 1, rate.Amount, 0, []);
                break;
        }

        if (input.Settings.Overtime && minutes > input.Settings.OvertimeAfterHours * 60m)
        {
            var hours = minutes / 60m - input.Settings.OvertimeAfterHours;
            // أجر الساعة دُفع مرة ضمن «أجر ساعات»، فالإضافي هو الزيادة فقط. غيره: الساعة الإضافية كاملة.
            var hourly = rate.Type switch
            {
                WageCostRules.Hourly => rate.Amount * (input.Settings.OvertimeFactor - 1m),
                WageCostRules.Daily => rate.Amount / input.Settings.OvertimeAfterHours * input.Settings.OvertimeFactor,
                _ => rate.Amount / 30m / input.Settings.OvertimeAfterHours * input.Settings.OvertimeFactor,
            };
            hourly = Math.Round(hourly, 4);
            if (hourly > 0) yield return new(day, Overtime, WageCostRules.Hourly, "زيادة العمل الإضافي (ساعات)", hourly, hours, hourly * hours, 0, places);
        }

        if (!input.Settings.Allowances) yield break;
        foreach (var allowance in input.Allowances.Where(entry => entry.From <= day && (entry.To is null || day <= entry.To)))
        {
            yield return new(day, Allowance, WageCostRules.Monthly, $"{allowance.Label} {day.Month}/{day.Year}", allowance.MonthlyAmount, 1, DayShare(allowance.MonthlyAmount, day, basis), 0, places);
        }
    }

    public static string Money(decimal amount) => amount.ToString("#,##0.00", CultureInfo.InvariantCulture);

    public static string Text(DateOnly day) => day.ToString("d/M/yyyy", CultureInfo.InvariantCulture);

    /// <summary>توزيع دفعة على القسائم غير المسددة، الأقدم أولاً. null = الدفعة أكبر من المتبقي.</summary>
    public static IReadOnlyList<(Guid SlipId, decimal Amount)>? Allocate(decimal amount, IEnumerable<(Guid SlipId, decimal Remaining)> slips)
    {
        var parts = new List<(Guid, decimal)>();
        foreach (var (slip, remaining) in slips)
        {
            if (amount <= 0) break;
            if (remaining <= 0) continue;
            var part = Math.Min(amount, remaining);
            parts.Add((slip, part));
            amount -= part;
        }

        return amount > 0 ? null : parts;
    }

    /// <summary>دقائق مشتركة بين فترات اليوم نفسه: وقت واحد لا يُدفع مرتين.</summary>
    public static decimal Overlap(IEnumerable<(DateTime In, DateTime Out)> periods)
    {
        var shared = 0m;
        DateTime? end = null;
        foreach (var (start, finish) in periods.OrderBy(period => period.In))
        {
            if (end is DateTime busy && start < busy) shared += (decimal)((finish < busy ? finish : busy) - start).TotalMinutes;
            if (end is null || finish > end) end = finish;
        }

        return shared;
    }
}
