using XtraPOS.Api.Payroll;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>اختبارات القبول الحسابية من تصميم الرواتب (القسم 28).</summary>
public sealed class PayrollRulesTests
{
    private static readonly Guid Who = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Shop1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Shop2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateOnly April = new(2027, 4, 1);

    private static DateOnly Day(int day) => new(2027, 4, day);

    private static StaffPayRate Rate(string type, decimal amount, DateOnly? from = null, long order = 1) => new(Who, type, amount, from ?? April, order);

    private static WorkedDay Work(int day, decimal hours, Guid? branch = null) => new(Who, "موظف", branch ?? Shop1, Day(day), hours * 60, false);

    private static PayrollInput Input(StaffPayRate rate, int through, params WorkedDay[] worked) => new(Who, April, Day(through), [rate], worked, [], new());

    private static PayrollCovered[] CoveredBy(PayrollDraft draft) => draft.Days.Where(day => day.Kind != PayrollRules.Extra).GroupBy(day => (day.Date, day.Kind)).Select(group => new PayrollCovered(group.Key.Date, group.Key.Kind, group.Sum(day => day.Amount))).ToArray();

    [Fact]
    public void Salary_of_a_full_month_and_of_part_of_it()
    {
        var full = PayrollRules.Build(Input(Rate("Monthly", 3000m), 30));
        Assert.Equal((3000m, 0m, 3000m), (full.Gross, full.Deductions, full.Net));
        var part = PayrollRules.Build(Input(Rate("Monthly", 3000m), 30) with { EmployedFrom = Day(11) });
        Assert.Equal(2000m, part.Net);
    }

    [Theory]
    [InlineData(PayrollSettings.Calendar)]
    [InlineData(PayrollSettings.Thirty)]
    public void A_full_month_is_the_salary_whatever_its_length(string basis)
    {
        for (var month = 1; month <= 12; month++)
        {
            var start = new DateOnly(2027, month, 1);
            var draft = PayrollRules.Build(new PayrollInput(Who, start, start.AddMonths(1).AddDays(-1), [Rate("Monthly", 3100.55m, start)], [], [], new() { MonthBasis = basis }));
            Assert.Equal(3100.55m, draft.Net);
        }
    }

    [Fact]
    public void Hours_and_days_are_paid_as_worked()
    {
        Assert.Equal(153m, PayrollRules.Build(Input(Rate("Hourly", 18m), 1, Work(1, 8.5m))).Net);
        // يوم على فرعين أجره واحد، وتكلفته تتوزع عليهما.
        var days = PayrollRules.Build(Input(Rate("Daily", 150m), 3, Work(1, 6, Shop1), Work(1, 2, Shop2), Work(2, 8), Work(3, 8)));
        Assert.Equal(450m, days.Net);
        Assert.Equal((112.5m, 37.5m), (days.Days.Single(day => day.Date == Day(1) && day.BranchId == Shop1).Amount, days.Days.Single(day => day.Date == Day(1) && day.BranchId == Shop2).Amount));
        Assert.Equal(3m, Assert.Single(days.Lines).Quantity);
    }

    [Fact]
    public void A_new_rate_applies_from_its_date_only()
    {
        var input = Input(Rate("Hourly", 18m), 2, Work(1, 10), Work(2, 12)) with { Rates = [Rate("Hourly", 18m), Rate("Hourly", 20m, Day(2), 2)] };
        Assert.Equal(420m, PayrollRules.Build(input).Net);
    }

    [Fact]
    public void What_was_approved_is_never_paid_again()
    {
        var input = Input(Rate("Daily", 150m), 3, Work(1, 8), Work(2, 8), Work(3, 8));
        var daily = PayrollRules.Build(input with { Through = Day(1) });
        Assert.Equal(150m, daily.Net);
        var rest = PayrollRules.Build(input with { Covered = CoveredBy(daily) });
        Assert.Equal((300m, Day(2)), (rest.Net, rest.From));
        Assert.Empty(PayrollRules.Build(input with { Covered = [.. CoveredBy(daily), .. CoveredBy(rest)] }).Lines);
    }

    [Fact]
    public void A_salary_approved_in_parts_ends_exactly_at_the_salary()
    {
        var input = Input(Rate("Monthly", 1000m), 30);
        var total = 0m;
        PayrollCovered[] covered = [];
        foreach (var through in new[] { 7, 11, 23, 30 })
        {
            var draft = PayrollRules.Build(input with { Through = Day(through), Covered = covered });
            total += draft.Net;
            covered = [.. covered, .. CoveredBy(draft)];
            Assert.Equal(draft.Gross, draft.Days.Sum(day => day.Amount));
        }

        Assert.Equal(1000m, total);
    }

    [Fact]
    public void Correcting_an_approved_day_is_a_separate_line()
    {
        var input = Input(Rate("Hourly", 10m), 2, Work(1, 8));
        var covered = CoveredBy(PayrollRules.Build(input with { Through = Day(1) }));
        var more = PayrollRules.Build(input with { Worked = [Work(1, 9), Work(2, 5)], Covered = covered });
        Assert.Equal(60m, more.Net);
        Assert.Equal(10m, more.Lines.Single(line => line.Kind == PayrollRules.Correction).Amount);

        // نقص الدوام بعد الاعتماد ولا مستحق جديد يغطيه: يُذكر ولا يصير الصافي سالباً على الموظف بصمت.
        var less = PayrollRules.Build(input with { Worked = [Work(1, 6)], Covered = covered });
        Assert.Equal(-20m, less.Gross);
        Assert.Single(less.Problems);
        // ويوم دوامه لم يُحسم بعد لا يُسترد منه شيء.
        Assert.Empty(PayrollRules.Build(input with { Worked = [], Covered = covered, Unsettled = new HashSet<DateOnly> { Day(1) } }).Lines);
    }

    [Fact]
    public void Deductions_and_advances_never_push_the_net_below_zero()
    {
        Guid shortage = Guid.NewGuid(), advance = Guid.NewGuid();
        var input = Input(Rate("Daily", 100m), 1, Work(1, 8)) with
        {
            Items = [new(Guid.NewGuid(), "Bonus", "مكافأة", 20m, Day(1)), new(shortage, PayrollRules.Shortage, "نقص جرار", 90m, Day(1))],
            Advances = [new(advance, PayrollRules.AdvanceRepay, "سلفة", 500m, Day(1), 200m)],
        };
        var draft = PayrollRules.Build(input);
        Assert.Equal((120m, 120m, 0m), (draft.Gross, draft.Deductions, draft.Net));
        Assert.Equal(-30m, draft.Lines.Single(line => line.SourceId == advance).Amount);
        // للمسؤول أن يؤجل القسط أو يغيّره.
        var chosen = PayrollRules.Build(input with { Chosen = new Dictionary<Guid, decimal> { [advance] = 0m, [shortage] = 50m } });
        Assert.Equal(70m, chosen.Net);
    }

    [Fact]
    public void Options_change_nothing_until_enabled()
    {
        var input = Input(Rate("Hourly", 10m), 2, Work(1, 10)) with
        {
            Allowances = [new("مواصلات", 300m, April, null)],
            Leaves = [new(true, Day(2), Day(2), 8m)],
        };
        Assert.Equal(100m, PayrollRules.Build(input).Net);
        // عشر ساعات: ساعتان إضافيتان بزيادة النصف. وإجازة مدفوعة 8 ساعات. وعلاوة يومين من ثلاثين.
        var all = PayrollRules.Build(input with { Settings = new() { Overtime = true, Leaves = true, Allowances = true } });
        Assert.Equal(100m + 10m + 80m + 20m, all.Net);
    }

    private static PayrollInput Month(params int[] missed) =>
        Input(Rate("Monthly", 3000m), 30, Enumerable.Range(1, 30).Except(missed).Select(day => Work(day, 8)).ToArray());

    [Fact]
    public void Absence_beyond_the_weekly_rest_is_deducted_from_a_salary()
    {
        // 5 و6 نيسان في أسبوع واحد: أولهما راحته، والثاني غياب بيوم. و12 راحة أسبوع آخر.
        var draft = PayrollRules.Build(Month(5, 6, 12));
        Assert.Equal((3000m, 100m, 2900m), (draft.Gross, draft.Deductions, draft.Net));
        var line = draft.Lines.Single(entry => entry.Kind == PayrollRules.AbsentDay);
        Assert.Equal((-100m, Day(6)), (line.Amount, line.Date!.Value));
        Assert.Equal(2900m, draft.Days.Sum(day => day.Amount));

        Assert.Equal(3000m, PayrollRules.Build(Month(5, 6) with { Excused = new HashSet<DateOnly> { Day(6) } }).Net);
        Assert.Equal(3000m, PayrollRules.Build(Month(5, 6) with { Present = new HashSet<DateOnly> { Day(6) } }).Net);
        Assert.Equal(3000m, PayrollRules.Build(Month(5, 6) with { Settings = new() { AbsenceCut = false } }).Net);
        Assert.Equal(2850m, PayrollRules.Build(Month(5, 6) with { Settings = new() { AbsenceFactor = 1.5m } }).Net);
        Assert.Equal(2800m, PayrollRules.Build(Month(5, 6) with { Settings = new() { RestDays = 0 } }).Net);
        Assert.Equal(3000m, PayrollRules.Build(Month(5, 6) with { Settings = new() { Leaves = true }, Leaves = [new(true, Day(6), Day(6), null)] }).Net);
        // إجازة بلا راتب تُسقط أجر يومها مرة واحدة، لا مرتين.
        Assert.Equal(2900m, PayrollRules.Build(Month(5, 6) with { Settings = new() { Leaves = true }, Leaves = [new(false, Day(6), Day(6), null)] }).Net);
        // يوم العطلة محدد في «إعدادات الدوام»: هو الراحة، وما عداه غياب.
        var plans = Enumerable.Range(1, 30).ToDictionary(Day, day => new PayrollDayPlan(day == 5, true));
        Assert.Equal(2900m, PayrollRules.Build(Month(5, 6) with { Plans = plans }).Net);
        Assert.Equal(2900m, PayrollRules.Build(Month(5, 13) with { Plans = plans }).Net);
    }

    [Fact]
    public void Someone_who_never_punches_is_reported_and_not_deducted()
    {
        var draft = PayrollRules.Build(Input(Rate("Monthly", 3000m), 30));
        Assert.Equal(3000m, draft.Net);
        Assert.Contains("لا دوام مسجل", Assert.Single(draft.Problems));
        // «التقيد بتسجيل الدوام» موقوف له: راتبه كامل بلا تنبيه، سجّل بعض أيامه أو لم يسجل.
        var free = Enumerable.Range(1, 30).ToDictionary(Day, _ => new PayrollDayPlan(false, false, Free: true));
        var unbound = PayrollRules.Build(Input(Rate("Monthly", 3000m), 30) with { Plans = free });
        Assert.Equal((3000m, 0), (unbound.Net, unbound.Problems.Count));
        Assert.Equal(3000m, PayrollRules.Build(Month(5, 6, 7, 8) with { Plans = free }).Net);
        // اليوم الجاري لا يُحكم عليه.
        Assert.Equal(3000m, PayrollRules.Build(Month(29, 30) with { Today = Day(30) }).Net);
    }

    [Fact]
    public void Lateness_past_the_grace_is_deducted_by_the_minute()
    {
        PayrollInput Late(int minutes) => Month() with { Plans = new Dictionary<DateOnly, PayrollDayPlan> { [Day(7)] = new(false, false, minutes, 480) } };
        Assert.Equal(3000m, PayrollRules.Build(Late(15)).Net);
        Assert.Equal(2987.5m, PayrollRules.Build(Late(60)).Net);
        Assert.Equal(2990.62m, PayrollRules.Build(Late(60) with { Settings = new() { LateWhole = false } }).Net);
        Assert.Equal(2975m, PayrollRules.Build(Late(60) with { Settings = new() { LateFactor = 2m } }).Net);
        Assert.Equal(3000m, PayrollRules.Build(Late(60) with { Settings = new() { LateCut = false } }).Net);
        Assert.Equal(3000m, PayrollRules.Build(Late(60) with { Excused = new HashSet<DateOnly> { Day(7) } }).Net);
        // لا يتجاوز أجر يومه.
        Assert.Equal(2900m, PayrollRules.Build(Late(400) with { Settings = new() { LateFactor = 3m } }).Net);
        // من أجره بالساعة لم يُدفع له وقت تأخره أصلاً، فلا يُخصم مرة ثانية.
        Assert.Equal(70m, PayrollRules.Build(Input(Rate("Hourly", 10m), 7, Work(7, 7)) with { Plans = new Dictionary<DateOnly, PayrollDayPlan> { [Day(7)] = new(false, false, 60, 480) } }).Net);
    }

    [Fact]
    public void An_excuse_after_approval_returns_the_deduction_and_new_rules_leave_approved_days_alone()
    {
        var input = Month(5, 6);
        var approved = PayrollRules.Build(input with { Through = Day(20) });
        var rest = input with { Covered = CoveredBy(approved) };
        Assert.Equal(1000m, PayrollRules.Build(rest).Net);
        Assert.Equal(1100m, PayrollRules.Build(rest with { Excused = new HashSet<DateOnly> { Day(6) } }).Net);
        PayrollSettings before = new(), after = new() { AbsenceCut = false, Overtime = true, OvertimeAfterHours = 4, EffectiveFrom = Day(21) };
        var changed = PayrollRules.Build(rest with { Settings = after, History = [before, after] });
        Assert.DoesNotContain(changed.Lines, line => line.Kind == PayrollRules.Correction);
        Assert.Equal(40m, changed.Lines.Single(line => line.Kind == PayrollRules.Overtime).Quantity);
    }

    [Fact]
    public void Allowance_units_and_overtime_limits()
    {
        var input = Month() with { EmployedFrom = new DateOnly(2024, 4, 1) };
        PayrollInput With(string unit, decimal value) => input with { Settings = new() { Allowances = true }, Allowances = [new("علاوة", value, April, null, unit)] };
        Assert.Equal(3300m, PayrollRules.Build(With(PayrollAllowance.Percent, 10m)).Net);
        Assert.Equal(3510m, PayrollRules.Build(With(PayrollAllowance.Yearly, 170m)).Net);
        Assert.Equal(3340m, PayrollRules.Build(With(PayrollAllowance.Yearly, 170m) with { EmployedFrom = new DateOnly(2024, 4, 2) }).Net);

        var hourly = Input(Rate("Hourly", 10m), 1, Work(1, 12));
        Assert.Equal(140m, PayrollRules.Build(hourly with { Settings = new() { Overtime = true } }).Net);
        Assert.Equal(130m, PayrollRules.Build(hourly with { Settings = new() { Overtime = true, OvertimeMaxHours = 2 } }).Net);
        Assert.Equal(120m, PayrollRules.Build(hourly with { Settings = new() { Overtime = true, OvertimeMinMinutes = 241 } }).Net);
        Assert.Equal(120m, PayrollRules.Build(hourly with { Settings = new() { Overtime = true, OvertimeTypes = ["Monthly"] } }).Net);
    }

    [Fact]
    public void Settings_saved_before_the_new_rules_read_with_the_defaults()
    {
        var old = PayrollSettings.Parse("""{"startDate":"2027-01-01","overtime":false}""");
        Assert.True(old is { AbsenceCut: true, LateCut: true, RestDays: 1, LateGrace: 15, Overtime: false, Leaves: false, Allowances: false });
        Assert.Null(old.Problem(new DateOnly(2027, 1, 1)));
        Assert.NotNull((old with { AllowanceTypes = [new("", 5, null)] }).Problem(new DateOnly(2027, 1, 1)));
    }

    [Fact]
    public void A_payment_covers_the_oldest_slip_first_and_never_more_than_is_owed()
    {
        Guid old = Guid.NewGuid(), late = Guid.NewGuid();
        Assert.Equal([(old, 100m), (late, 50m)], PayrollRules.Allocate(150m, [(old, 100m), (late, 80m)])!);
        Assert.Null(PayrollRules.Allocate(180.01m, [(old, 100m), (late, 80m)]));
    }

    [Fact]
    public void Shared_time_between_periods_is_counted_once()
    {
        var day = new DateTime(2027, 4, 1, 8, 0, 0, DateTimeKind.Utc);
        Assert.Equal(60m, PayrollRules.Overlap([(day, day.AddHours(4)), (day.AddHours(3), day.AddHours(8))]));
        Assert.Equal(120m, PayrollRules.Overlap([(day, day.AddHours(8)), (day.AddHours(2), day.AddHours(3)), (day.AddHours(4), day.AddHours(5))]));
        Assert.Equal(0m, PayrollRules.Overlap([(day, day.AddHours(4)), (day.AddHours(4), day.AddHours(8))]));
    }

    [Fact]
    public void A_document_reads_back_as_written_and_its_hash_follows_every_field()
    {
        var document = new PayrollDocument { Type = "Receipt", Company = "عالم المدخن", EmployeeName = "موظف", Amount = 1000m, Covers = [new(1, April, Day(30), 1000m, 2000m)] };
        var text = document.ToCanonical();
        Assert.Equal(text, PayrollDocument.Read(text).ToCanonical());
        Assert.NotEqual(PayrollDocument.HashOf(text), PayrollDocument.HashOf((document with { Amount = 1000.01m }).ToCanonical()));
        Assert.Equal("أقر باستلام مبلغ 1,000.00 ₪ بتاريخ 30/4/2027 عن دفعة من قسيمة رقم 1 للفترة من 1/4/2027 إلى 30/4/2027، دون أن يشكل ذلك تنازلاً عن أي مستحقات أو حقوق أخرى.",
            PayrollDocument.AckTextOf("Wage", 1000m, Day(30), document.Covers));
    }
}
