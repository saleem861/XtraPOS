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
        // غياب بلا دوام لا يُخصم تلقائياً.
        Assert.Empty(full.Problems);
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
