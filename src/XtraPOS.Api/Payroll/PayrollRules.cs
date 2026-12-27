using System.Globalization;
using System.Text.Json;
using XtraPOS.Api.Sales;

namespace XtraPOS.Api.Payroll;

/// <param name="Unit">انظر <see cref="PayrollAllowance"/>.</param>
public sealed record PayrollAllowanceType(string? Label, decimal Amount, string? Unit);

/// <param name="Days">رصيد السنة. null = بلا حد.</param>
public sealed record PayrollLeaveType(string? Label, bool Paid, int? Days);

/// <summary>
/// إعدادات «الرواتب والمستحقات». الافتراضي (المالك 27 ديسمبر 2026): الغياب والتأخير يُخصمان، والعمل الإضافي والعلاوات والإجازات متوقفة حتى تُفعّل.
/// </summary>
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
    /// <summary>زيادة أقل من هذه الدقائق في اليوم لا تُحسب.</summary>
    public int OvertimeMinMinutes { get; init; } = 15;
    /// <summary>أقصى ساعات إضافية في اليوم. صفر = بلا حد.</summary>
    public decimal OvertimeMaxHours { get; init; }
    public string[] OvertimeTypes { get; init; } = [WageCostRules.Monthly, WageCostRules.Daily, WageCostRules.Hourly];

    /// <summary>خصم غياب صاحب الراتب الشهري. اليومي والساعة لا يُدفع لهما يوم لم يداوماه أصلاً.</summary>
    public bool AbsenceCut { get; init; } = true;
    /// <summary>أيام راحة كل أسبوع (السبت إلى الجمعة) بلا خصم، حين لا تحدد «إعدادات الدوام» يوم عطلة.</summary>
    public int RestDays { get; init; } = 1;
    /// <summary>كم يوماً يُخصم عن يوم الغياب.</summary>
    public decimal AbsenceFactor { get; init; } = 1m;
    /// <summary>خصم التأخير عن بداية الدوام في «إعدادات الدوام»، للشهري واليومي. من أجره بالساعة لا يُدفع له وقت تأخره أصلاً.</summary>
    public bool LateCut { get; init; } = true;
    public int LateGrace { get; init; } = 15;
    /// <summary>بعد السماح: يُخصم التأخير كله، أو ما زاد عن السماح فقط.</summary>
    public bool LateWhole { get; init; } = true;
    public decimal LateFactor { get; init; } = 1m;
    /// <summary>موظفون لا يُخصم عليهم غياب ولا تأخير.</summary>
    public Guid[] Exempt { get; init; } = [];

    public PayrollAllowanceType[] AllowanceTypes { get; init; } = [];
    public PayrollLeaveType[] LeaveTypes { get; init; } = [new("إجازة سنوية", true, 14), new("إجازة مرضية", true, 14), new("إجازة بلا راتب", false, null)];

    /// <summary>أول يوم تسري عليه هذه النسخة: ما اعتُمد قبله يبقى بقواعده. يحدده الخادم عند الحفظ. null = كل الأيام.</summary>
    public DateOnly? EffectiveFrom { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static PayrollSettings Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<PayrollSettings>(json, Json) ?? new();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public string? Problem(DateOnly today) =>
        StartDate is DateOnly start && (start < new DateOnly(2020, 1, 1) || start > today.AddYears(1)) ? "تاريخ البداية غير صحيح."
        : MonthBasis is not (Calendar or Thirty) ? "اختر أساس حساب الشهر."
        : OvertimeAfterHours is < 1 or > 24 ? "ساعات اليوم قبل الإضافي بين 1 و24."
        : OvertimeFactor is < 1 or > 5 ? "معامل العمل الإضافي بين 1 و5."
        : OvertimeMinMinutes is < 0 or > 240 ? "أقل مدة إضافية بين 0 و240 دقيقة."
        : OvertimeMaxHours is < 0 or > 24 ? "أقصى ساعات إضافية بين 0 و24."
        : OvertimeTypes is null || OvertimeTypes.Any(type => type is not (WageCostRules.Monthly or WageCostRules.Daily or WageCostRules.Hourly)) || (Overtime && OvertimeTypes.Length == 0) ? "اختر لمن يُحسب العمل الإضافي."
        : RestDays is < 0 or > 6 ? "أيام الراحة في الأسبوع بين 0 و6."
        : AbsenceFactor is < 0.25m or > 3 ? "خصم يوم الغياب بين ربع يوم و3 أيام."
        : LateGrace is < 0 or > 240 ? "دقائق السماح بين 0 و240."
        : LateFactor is < 0.25m or > 3 ? "معامل خصم التأخير بين 0.25 و3."
        : Exempt is null ? "قائمة المستثنين غير مكتملة."
        : AllowanceTypes is null || AllowanceTypes.Length > 30 || AllowanceTypes.Any(type => !Named(type?.Label, 100) || !PayrollAllowance.Valid(type!.Unit, type.Amount)) ? "أكمل اسم كل علاوة وقيمتها."
        : LeaveTypes is null || LeaveTypes.Length > 20 || LeaveTypes.Any(type => !Named(type?.Label, 60) || type!.Days is < 0 or > 366) ? "أكمل اسم كل إجازة وأيامها."
        : LeaveTypes.GroupBy(type => type.Label!.Trim()).Any(group => group.Count() > 1) ? "اسم الإجازة مكرر."
        : null;

    private static bool Named(string? label, int max) => !string.IsNullOrWhiteSpace(label) && label.Trim().Length <= max;
}

/// <param name="Unit">Fixed: مبلغ شهري. Percent: نسبة من الراتب الشهري. Yearly: المبلغ شهرياً عن كل سنة خدمة كاملة.</param>
public sealed record PayrollAllowance(string Label, decimal MonthlyAmount, DateOnly From, DateOnly? To, string Unit = PayrollAllowance.Fixed)
{
    public const string Fixed = "Fixed";
    public const string Percent = "Percent";
    public const string Yearly = "Yearly";

    public static bool Valid(string? unit, decimal amount) =>
        unit is null or Fixed or Percent or Yearly && amount > 0 && decimal.Round(amount, 2) == amount && amount <= (unit == Percent ? 100m : 100_000m);

    /// <summary>قيمتها في شهر هذا اليوم، ثابتة طوال الشهر.</summary>
    public decimal Monthly(StaffPayRate rate, DateOnly? employed, DateOnly day)
    {
        if (Unit == Percent) return rate.Type == WageCostRules.Monthly ? rate.Amount * MonthlyAmount / 100m : 0m;
        if (Unit != Yearly) return MonthlyAmount;
        if (employed is not DateOnly start) return 0m;
        var first = new DateOnly(day.Year, day.Month, 1);
        var years = first.Year - start.Year;
        if (start.AddYears(years) > first) years--;
        return MonthlyAmount * Math.Max(0, years);
    }
}

/// <summary>يوم في «إعدادات الدوام». Off: عطلة. FixedRest: أيام الراحة محددة هناك. Late وRequired دقائق، والتأخير قبل السماح.</summary>
public sealed record PayrollDayPlan(bool Off, bool FixedRest, int Late = 0, int Required = 0);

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
    /// <summary>نسخ الإعدادات بترتيب حفظها. فارغ = <see cref="Settings"/> لكل الأيام.</summary>
    public IReadOnlyList<PayrollSettings> History { get; init; } = [];
    public IReadOnlyDictionary<DateOnly, PayrollDayPlan> Plans { get; init; } = new Dictionary<DateOnly, PayrollDayPlan>();
    /// <summary>أيام له فيها أي تسجيل، مكتملاً كان أو لا.</summary>
    public IReadOnlySet<DateOnly> Present { get; init; } = new HashSet<DateOnly>();
    public IReadOnlySet<DateOnly> Excused { get; init; } = new HashSet<DateOnly>();
    /// <summary>اليوم نفسه وما بعده لا يُحكم بغيابه.</summary>
    public DateOnly? Today { get; init; }
    /// <summary>أول يوم تُحسب خصمياته، حين تُقصّ المدة الطويلة: بداية مقصوصة لا يُعرف أسبوعها وشهرها كاملين.</summary>
    public DateOnly? CutsFrom { get; init; }

    public PayrollSettings SettingsOn(DateOnly day) => History.LastOrDefault(version => version.EffectiveFrom is null || version.EffectiveFrom <= day) ?? Settings;
}

/// <summary>سطر في القسيمة. Date: يوم الغياب أو التأخير، ليُقبل عذره من سطره. الخصم وقسط السلفة سالبان. Open: الباقي على البند أو السلفة قبل هذه القسيمة.</summary>
public sealed record PayrollLine(string Kind, string Label, decimal? Quantity, decimal? Rate, decimal Amount, Guid? SourceId = null, decimal? Open = null, DateOnly? Date = null);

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
    public const string AbsentDay = "AbsentDay";
    public const string LateDay = "LateDay";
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

    /// <summary>خصم محسوب من الدوام، ليوم بعينه.</summary>
    public static bool IsCut(string kind) => kind is AbsentDay or LateDay;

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
        var absent = Absences(input, problems);
        for (var day = input.Start; day <= input.Through; day = day.AddDays(1)) earned.AddRange(EarnedOn(input, day, worked[day].ToList(), absent, problems));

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
            lines.Add(new(group.Key.Kind, group.Key.Label, Math.Round(parts.Sum(part => part.Quantity), 4), group.Key.Rate, amount, Date: IsCut(group.Key.Kind) ? parts[0].Date : null));
        }

        // أيام معتمدة تغيّر أجرها بعد الاعتماد (تصحيح دوام مثلاً): الفرق وحده، والقسيمة الأصلية كما هي.
        foreach (var entry in input.Covered.Where(entry => entry.Date >= input.Start && entry.Date <= input.Through).GroupBy(entry => (entry.Date, entry.Kind)).OrderBy(entry => entry.Key.Date))
        {
            if (input.Unsettled.Contains(entry.Key.Date) || (IsCut(entry.Key.Kind) && entry.Key.Date < input.CutsFrom)) continue;
            var parts = earned.Where(part => part.Date == entry.Key.Date && part.Kind == entry.Key.Kind).ToList();
            var paid = entry.Sum(part => part.Amount);
            var difference = Round(parts.Sum(part => part.Amount) - paid);
            if (Math.Abs(difference) <= Cent) continue;
            Take(parts.FirstOrDefault() ?? new(entry.Key.Date, entry.Key.Kind, "", "", 0, 0, 0, 0, []), difference, 0);
            if (IsCut(entry.Key.Kind)) lines.Add(new(Correction, $"تعديل خصم يوم {Text(entry.Key.Date)}: كان {Money(-paid)} وصار {Money(-parts.Sum(part => part.Amount))}", null, null, difference));
            else lines.Add(new(Correction, $"تصحيح يوم {Text(entry.Key.Date)}: كان {Money(paid)} وصار {Money(parts.Sum(part => part.Amount))}", null, null, difference));
        }

        foreach (var item in input.Items.Where(item => Adds(item.Kind) && item.Remaining > 0 && item.Date <= input.Through).OrderBy(item => item.Date))
        {
            lines.Add(new(item.Kind, item.Label, null, null, item.Remaining, item.Id, item.Remaining));
            // المستحق السابق للنظام ليس تكلفة هذه الفترة.
            if (item.Kind != Opening) days.Add(new(item.Date, Extra, null, 0, item.Remaining));
        }

        var gross = lines.Where(line => !IsCut(line.Kind)).Sum(line => line.Amount);
        var cuts = -lines.Where(line => IsCut(line.Kind)).Sum(line => line.Amount);
        var available = Math.Max(0m, gross - cuts);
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

        if (gross < cuts) problems.Add($"التصحيحات وخصم الدوام أكبر من المستحق الجديد بـ {Money(cuts - gross)}. تُسوّى من مستحق لاحق.");
        var dates = days.Select(day => day.Date).ToList();
        return new(dates.Count == 0 ? input.Through : dates.Min(), input.Through, lines, Merge(days), gross, cuts - lines.Where(line => line.SourceId is not null && line.Amount < 0).Sum(line => line.Amount), problems);
    }

    /// <summary>صف واحد لكل يوم ونوع وفرع.</summary>
    private static List<PayrollDay> Merge(IEnumerable<PayrollDay> days) =>
        days.GroupBy(day => (day.Date, day.Kind, day.BranchId)).Select(group => new PayrollDay(group.Key.Date, group.Key.Kind, group.Key.BranchId, group.Sum(day => day.Minutes), group.Sum(day => day.Amount))).ToList();

    private static bool Employed(PayrollInput input, DateOnly day) => !(input.EmployedFrom is DateOnly from && day < from || input.EmployedTo is DateOnly to && day > to);

    private static PayrollLeave? LeaveOn(PayrollInput input, DateOnly day) => input.SettingsOn(day).Leaves ? input.Leaves.FirstOrDefault(entry => entry.From <= day && day <= entry.To) : null;

    /// <summary>
    /// أيام غياب صاحب الراتب الشهري التي تُخصم. ليست غياباً: عطلة «إعدادات الدوام»، أو راحة الأسبوع المسموحة، أو إجازة، أو عذر مقبول، أو يوم فيه تسجيل لم يُحسم.
    /// وشهر بلا أي تسجيل لا يُخصم منه شيء بل يُنبَّه عليه: الأرجح أنه لا يسجل دوامه، لا أنه غاب الشهر كله.
    /// </summary>
    private static HashSet<DateOnly> Absences(PayrollInput input, List<string> problems)
    {
        var present = input.Present.Concat(input.Unsettled).Concat(input.Worked.Where(day => day.Minutes > 0).Select(day => day.Date)).ToHashSet();
        var last = input.Today is DateOnly today && today <= input.Through ? today.AddDays(-1) : input.Through;
        var missed = new List<DateOnly>();
        for (var day = input.Start; day <= last; day = day.AddDays(1))
        {
            var settings = input.SettingsOn(day);
            if (!settings.AbsenceCut || settings.Exempt.Contains(input.EmployeeId) || present.Contains(day) || input.Excused.Contains(day) || !Employed(input, day)) continue;
            if (WageCostRules.RateOn(input.Rates, day)?.Type != WageCostRules.Monthly || LeaveOn(input, day) is not null || input.Plans.GetValueOrDefault(day) is { Off: true }) continue;
            missed.Add(day);
        }

        var months = present.Where(day => day >= input.Start).Select(day => (day.Year, day.Month)).ToHashSet();
        foreach (var month in missed.Where(day => day >= (input.CutsFrom ?? input.Start)).GroupBy(day => (day.Year, day.Month)).Where(month => !months.Contains(month.Key) && month.Count() >= 7))
        {
            problems.Add($"لا دوام مسجل له في شهر {month.Key.Month}/{month.Key.Year}، فلم يُخصم غياب. راجع دوامه.");
        }

        // الأسبوع من السبت: أول أيامه بلا حضور هي راحته.
        return missed.GroupBy(day => (day.DayNumber + 2) / 7)
            .SelectMany(week => week.OrderBy(day => day).Where((day, index) => input.Plans.GetValueOrDefault(day) is { FixedRest: true } || index >= input.SettingsOn(day).RestDays))
            .Where(day => months.Contains((day.Year, day.Month)) && !(day < input.CutsFrom)).ToHashSet();
    }

    private static IEnumerable<Earned> EarnedOn(PayrollInput input, DateOnly day, List<WorkedDay> worked, HashSet<DateOnly> absent, List<string> problems)
    {
        var settings = input.SettingsOn(day);
        var minutes = worked.Sum(entry => entry.Minutes);
        var places = worked.Where(entry => entry.Minutes > 0).Select(entry => (entry.BranchId, Weight: entry.Minutes)).ToList();
        if (!Employed(input, day))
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
        var leave = LeaveOn(input, day);
        var basis = settings.MonthBasis;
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

        if (absent.Contains(day))
        {
            var cut = Round(DayShare(rate.Amount, day, basis) * settings.AbsenceFactor);
            if (cut > 0) yield return new(day, AbsentDay, "", $"غياب يوم {Text(day)}", cut, 1, -cut, 0, []);
        }

        if (settings.LateCut && rate.Type is WageCostRules.Monthly or WageCostRules.Daily && minutes > 0 && leave is null && !settings.Exempt.Contains(input.EmployeeId) && !(day < input.CutsFrom)
            && !input.Excused.Contains(day) && !input.Unsettled.Contains(day) && input.Plans.GetValueOrDefault(day) is { Off: false } plan && plan.Late > settings.LateGrace)
        {
            var wage = rate.Type == WageCostRules.Daily ? rate.Amount : DayShare(rate.Amount, day, basis);
            var late = settings.LateWhole ? plan.Late : plan.Late - settings.LateGrace;
            var cut = Round(Math.Min(wage, wage * late * settings.LateFactor / (plan.Required > 0 ? plan.Required : settings.OvertimeAfterHours * 60m)));
            if (cut > 0) yield return new(day, LateDay, "", $"تأخير يوم {Text(day)}: {plan.Late} دقيقة", cut, 1, -cut, 0, places);
        }

        if (settings.Overtime && settings.OvertimeTypes.Contains(rate.Type) && minutes > settings.OvertimeAfterHours * 60m && minutes - settings.OvertimeAfterHours * 60m >= settings.OvertimeMinMinutes)
        {
            var hours = minutes / 60m - settings.OvertimeAfterHours;
            if (settings.OvertimeMaxHours > 0) hours = Math.Min(hours, settings.OvertimeMaxHours);
            // أجر الساعة دُفع مرة ضمن «أجر ساعات»، فالإضافي هو الزيادة فقط. غيره: الساعة الإضافية كاملة.
            var hourly = rate.Type switch
            {
                WageCostRules.Hourly => rate.Amount * (settings.OvertimeFactor - 1m),
                WageCostRules.Daily => rate.Amount / settings.OvertimeAfterHours * settings.OvertimeFactor,
                _ => rate.Amount / 30m / settings.OvertimeAfterHours * settings.OvertimeFactor,
            };
            hourly = Math.Round(hourly, 4);
            if (hourly > 0) yield return new(day, Overtime, WageCostRules.Hourly, "زيادة العمل الإضافي (ساعات)", hourly, hours, hourly * hours, 0, places);
        }

        if (!settings.Allowances) yield break;
        foreach (var allowance in input.Allowances.Where(entry => entry.From <= day && (entry.To is null || day <= entry.To)))
        {
            var monthly = Round(allowance.Monthly(rate, input.EmployedFrom, day));
            yield return new(day, Allowance, WageCostRules.Monthly, $"{allowance.Label} {day.Month}/{day.Year}", monthly, 1, DayShare(monthly, day, basis), 0, places);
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
