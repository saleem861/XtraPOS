using XtraPOS.Api.Attendance;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>تكلفة الرواتب واليوميات من الدوام و«طبيعة العمل» في «تقرير الربح والخسارة».</summary>
public sealed class WageCostRulesTests
{
    private static readonly Guid Shop1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Shop2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Tariq = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Ali = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly DateOnly Day1 = new(2026, 12, 23);
    private static readonly Dictionary<Guid, string> Names = new() { [Tariq] = "طارق", [Ali] = "علي" };

    private static StaffPayRate Rate(Guid who, string type, decimal amount, int from = 0, long order = 1) => new(who, type, amount, Day1.AddDays(from), order);

    private static WorkedDay Work(Guid who, int day, decimal hours, Guid? branch, bool incomplete = false) => new(who, Names[who], branch, Day1.AddDays(day), hours * 60, incomplete);

    private static WageCost Compute(int days, StaffPayRate[] rates, WorkedDay[] worked, DateOnly? started = null, Dictionary<Guid, DateOnly>? stopped = null, SoldDay[]? sold = null) =>
        WageCostRules.Compute(Day1, Day1.AddDays(days - 1), started ?? Day1, rates, worked, sold ?? [], Names, stopped ?? []);

    private static decimal Cost(WageRow row) => Math.Round(row.Shares.Sum(share => share.Cost), 2);

    private static ProfitLossReport Report(int days, WageCost wages, bool details = true, Guid? branch = null) => ProfitLossRules.Build(new ProfitLossInput(
        Day1, Day1.AddDays(days - 1), branch,
        [new BranchSales(Shop1, "الأول", 5, 3_000m, 3_000m, 900m), new BranchSales(Shop2, "الثاني", 5, 1_000m, 1_000m, 300m)],
        [], [new VariableCostTotal(VariableCostRules.Wages, 700m, null), new VariableCostTotal(VariableCostRules.Transport, 70m, null)],
        Day1.AddDays(-7), Day1.AddDays(-1), "المدفوع", wages, details));

    [Fact]
    public void Salary_counts_every_day_and_hours_only_when_worked()
    {
        var wages = Compute(2, [Rate(Tariq, "Monthly", 3650m), Rate(Ali, "Hourly", 15m)], [Work(Tariq, 0, 9, Shop1), Work(Ali, 0, 8.5m, Shop2)]);
        Assert.Equal(2, wages.CoveredDays);
        Assert.Equal(240m, Cost(wages.Rows.Single(row => row.EmployeeId == Tariq)));
        Assert.Equal(127.5m, Cost(wages.Rows.Single(row => row.EmployeeId == Ali)));

        var report = Report(2, wages);
        // 367.5 رواتب من الدوام + مواصلات 10 يومياً. المدفوع للرواتب (100 يومياً) لا يُضاف فوقها.
        Assert.Equal(387.5m, report.TotalExpenses);
        Assert.Equal(["رواتب شهرية", "أجور بالساعة", VariableCostRules.Transport], report.Expenses.Select(expense => expense.Name));
        Assert.Equal(report.TotalExpenses, report.BranchRows.Sum(row => row.Expenses));
        Assert.Equal(127.5m + 5m, report.BranchRows.Single(row => row.BranchId == Shop2).Expenses);
        Assert.Equal(132.5m, Report(2, wages, branch: Shop2).TotalExpenses);
        Assert.Equal([240m, 127.5m], report.Wages!.Select(wage => wage.Amount));
        Assert.Contains(report.Notes, note => note.Contains("184 ₪ في اليوم") && note.Contains("المدفوع فعلياً 100 ₪"));
    }

    [Fact]
    public void Someone_lacking_pay_is_named_and_never_hides_the_others()
    {
        var wages = Compute(2, [Rate(Tariq, "Monthly", 3650m)], [Work(Tariq, 0, 9, Shop1), Work(Tariq, 1, 9, Shop1), Work(Ali, 1, 8, Shop2)]);
        Assert.Equal(2, wages.CoveredDays);
        Assert.Equal(["علي"], wages.Missing);
        var report = Report(2, wages);
        Assert.Equal(240m + 20m, report.TotalExpenses);
        Assert.Equal((2, 240m), (report.Wages!.Single().Days, report.Wages!.Single().Amount));
        Assert.Equal(report.TotalExpenses, report.BranchRows.Sum(row => row.Expenses));
        Assert.Contains(report.Notes, note => note.Contains("«طبيعة عمل»") && note.Contains("علي"));
    }

    [Fact]
    public void Selling_without_clocking_in_never_drops_a_wage_silently()
    {
        SoldDay sale = new(Ali, "علي", Day1);
        WorkedDay[] tariq = [Work(Tariq, 0, 9, Shop1)];
        var unknown = Compute(1, [Rate(Tariq, "Monthly", 3650m)], tariq, sold: [sale]);
        Assert.Equal((1, "علي"), (unknown.CoveredDays, unknown.Missing.Single()));
        var hourly = Compute(1, [Rate(Tariq, "Monthly", 3650m), Rate(Ali, "Hourly", 15m)], tariq, sold: [sale]);
        Assert.Equal((1, "علي"), (hourly.CoveredDays, hourly.Unpunched.Single()));
        Assert.Contains(Report(1, hourly).Notes, note => note.Contains("بلا تسجيل دوام"));
        // أجر يبدأ لاحقاً (يزن 29 ديسمبر 2026): فاتورة واحدة منه لا تُخفي رواتب غيره.
        var later = Compute(1, [Rate(Tariq, "Monthly", 3650m), Rate(Ali, "Hourly", 8m, 3)], tariq, sold: [sale]);
        Assert.Equal(120m, Assert.Single(Report(1, later).Wages!).Amount);
        Assert.Equal("علي", Assert.Single(later.Missing));
        Assert.Equal(1, Compute(1, [Rate(Tariq, "Monthly", 3650m), Rate(Ali, "Monthly", 2000m)], tariq, sold: [sale]).CoveredDays);
        Assert.Equal(1, Compute(1, [Rate(Tariq, "Monthly", 3650m), Rate(Ali, "None", 0m)], tariq, sold: [sale]).CoveredDays);
    }

    [Fact]
    public void Before_attendance_or_any_pay_nothing_changes()
    {
        Assert.Equal(1, Compute(3, [Rate(Tariq, "Monthly", 3650m, -30)], [Work(Tariq, 2, 9, Shop1)], Day1.AddDays(2)).CoveredDays);
        var none = Compute(2, [Rate(Tariq, "None", 0m)], [Work(Tariq, 0, 9, Shop1)]);
        Assert.Equal(0, none.CoveredDays);
        Assert.Empty(none.Missing);
        Assert.Equal(220m, Report(2, none).TotalExpenses);
        Assert.Null(Report(2, none).Wages);
    }

    [Fact]
    public void A_raise_applies_from_its_date_and_the_latest_save_wins()
    {
        var wages = Compute(3, [Rate(Ali, "Hourly", 10m), Rate(Ali, "Hourly", 99m, 2, 2), Rate(Ali, "Hourly", 20m, 2, 3)],
            [Work(Ali, 0, 5, Shop1), Work(Ali, 1, 5, Shop1), Work(Ali, 2, 5, Shop1)]);
        Assert.Equal([100m, 100m], wages.Rows.Select(Cost));
    }

    [Fact]
    public void A_stopped_employee_has_no_salary_after_the_last_day()
    {
        var wages = Compute(5, [Rate(Tariq, "Monthly", 3650m), Rate(Ali, "Hourly", 15m)], [Work(Tariq, 1, 9, Shop1)], stopped: new() { [Tariq] = Day1.AddDays(1) });
        Assert.Equal(240m, Cost(Assert.Single(wages.Rows)));
    }

    [Fact]
    public void Two_branches_share_the_cost_by_where_he_worked_and_the_warehouse_goes_to_the_company()
    {
        var wages = Compute(1, [Rate(Ali, "Hourly", 10m), Rate(Tariq, "Monthly", 3650m)], [Work(Ali, 0, 3, Shop1), Work(Ali, 0, 6, Shop2), Work(Tariq, 0, 9, null)]);
        Assert.Equal([30m, 60m], wages.Rows.Single(row => row.EmployeeId == Ali).Shares.Select(share => share.Cost));
        // المخزن على الفروع بنسبة المبيعات: 120 × 3/4.
        Assert.Equal(30m + 90m + 7.5m, Report(1, wages, branch: Shop1).TotalExpenses);
    }

    [Fact]
    public void Only_the_manager_sees_each_salary()
    {
        var report = Report(1, Compute(1, [Rate(Tariq, "Monthly", 3650m)], [Work(Tariq, 0, 9, Shop1)]), details: false);
        Assert.Null(report.Wages);
        Assert.Equal(120m, report.Expenses.Single(expense => expense.Name == VariableCostRules.Wages).Amount);
    }

    [Fact]
    public void A_shift_without_an_exit_is_reported_and_not_guessed()
    {
        var wages = Compute(1, [Rate(Ali, "Hourly", 10m)], [Work(Ali, 0, 0, Shop1, incomplete: true)]);
        Assert.Equal(1, wages.Incomplete);
        Assert.Empty(wages.Rows);
        Assert.Contains(Report(1, wages).Notes, note => note.Contains("بلا انصراف"));
    }

    [Fact]
    public void Worked_hours_include_the_shift_still_running()
    {
        var now = new DateTime(2026, 12, 23, 16, 0, 0, DateTimeKind.Utc);
        AttendancePeriod Period(Guid branch, int from, int? to) => AttendanceRules.Evaluate(
            new() { Id = Guid.NewGuid(), EmployeeId = Ali, EmployeeName = "علي", BranchId = branch, WorkDate = Day1, InAt = now.Date.AddHours(from), OutAt = to is int end ? now.Date.AddHours(end) : null }, now, Day1, true);
        var days = AttendanceService.WorkedDays(new AttendancePolicy([], []), [Period(Shop1, 6, 10), Period(Shop2, 14, null), Period(Shop1, 15, null)], new HashSet<Guid> { Shop1 }, now).ToList();
        Assert.Equal(240m, days.Single(day => day.BranchId == Shop1).Minutes);
        Assert.Equal(120m, days.Single(day => day.BranchId is null).Minutes);
    }

    [Theory]
    [InlineData("Working", "Requested")]
    [InlineData("Unapproved", "Requested")]
    [InlineData("Estimated", "Punch")]
    public void A_shift_waiting_for_the_manager_is_reported_and_not_paid(string state, string source)
    {
        var now = new DateTime(2026, 12, 23, 16, 0, 0, DateTimeKind.Utc);
        AttendancePeriod period = new() { EmployeeId = Ali, EmployeeName = "علي", BranchId = Shop1, WorkDate = Day1, InAt = now.AddHours(-3), InSource = source, State = state, Minutes = 180 };
        var day = Assert.Single(AttendanceService.WorkedDays(new AttendancePolicy([], []), [period], new HashSet<Guid> { Shop1 }, now));
        Assert.Equal((0m, true), (day.Minutes, day.Incomplete));
    }

    [Theory]
    [InlineData("Monthly", 2500.0, true)]
    [InlineData("Hourly", 12.5, true)]
    [InlineData("None", null, true)]
    [InlineData("Monthly", 0.0, false)]
    [InlineData("Hourly", 2500.0, false)]
    [InlineData("Weekly", 100.0, false)]
    public void Pay_is_checked(string type, double? amount, bool valid) => Assert.Equal(valid, WageCostRules.Check(type, (decimal?)amount, Day1, Day1) is null);
}
