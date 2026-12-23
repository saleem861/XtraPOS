using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class VariableCostRulesTests
{
    private static readonly Guid Shop1 = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static DateOnly Dec(int day) => new(2026, 12, day);

    [Theory]
    [InlineData("سلفة", VariableCostRules.Wages)]
    [InlineData("عمل اضافي", VariableCostRules.Wages)]
    [InlineData("مكافأة", VariableCostRules.Wages)]
    [InlineData("شحن كهرباء", VariableCostRules.Electricity)]
    [InlineData("فاتورة كهرباء", VariableCostRules.Electricity)]
    [InlineData("مواصلات", VariableCostRules.Transport)]
    [InlineData("صيانة سيارة كهربا", VariableCostRules.Other)]
    [InlineData("ادوات كهربائية", VariableCostRules.Other)]
    [InlineData("منظفات", VariableCostRules.Other)]
    [InlineData("المحاسب", VariableCostRules.Other)]
    [InlineData("مسحوبات الدكتور", null)]
    [InlineData("نفقات شاربل", null)]
    [InlineData("ديون معدومة", null)]
    [InlineData("إيجار الفرع الاول", null)]
    [InlineData("انترنت حضارة", null)]
    [InlineData("شركة الاتصالات", null)]
    [InlineData("شركة جوال", null)]
    [InlineData("ضريبة", null)]
    public void Expense_IsClassifiedByItsDestination(string destination, string? expected) =>
        Assert.Equal(expected, VariableCostRules.CategoryOfExpense(destination));

    [Theory]
    [InlineData("رواتب", VariableCostRules.Wages)]
    [InlineData("رواتب موظفين", VariableCostRules.Wages)]
    [InlineData("مواصلات فراس", VariableCostRules.Transport)]
    [InlineData("متفرقات", null)]
    [InlineData("سلام جيوسي", null)]
    public void SupplierPayment_IsACostOnlyForWagesAndTransport(string supplier, string? expected) =>
        Assert.Equal(expected, VariableCostRules.CategoryOfSupplier(supplier));

    [Fact]
    public void BasisEnd_LeavesOutTheUnfinishedDay()
    {
        Assert.Equal(Dec(22), VariableCostRules.BasisEnd(Dec(23), Dec(23)));
        Assert.Equal(Dec(22), VariableCostRules.BasisEnd(Dec(22), Dec(23)));
        Assert.Equal(Dec(10), VariableCostRules.BasisEnd(Dec(10), Dec(23)));
    }

    [Fact]
    public void BasisWindow_IsTheLastThirtyFiveDays()
    {
        Assert.Equal((new DateOnly(2026, 11, 18), Dec(22)), VariableCostRules.BasisWindow([new DateOnly(2026, 11, 18), Dec(23)], Dec(22)));
        // لا شيء في الفترة: آخر فترة قبلها فيها مصاريف، وإلا أول فترة بعدها.
        Assert.Equal((new DateOnly(2026, 10, 14), new DateOnly(2026, 11, 17)), VariableCostRules.BasisWindow([new DateOnly(2026, 11, 17)], Dec(22)));
        Assert.Equal((Dec(23), new DateOnly(2027, 1, 26)), VariableCostRules.BasisWindow([Dec(23), Dec(25)], Dec(22)));
        Assert.Null(VariableCostRules.BasisWindow([], Dec(22)));
    }

    [Fact]
    public void MonthlyWages_AreAlwaysInsideTheWindowEvenWhenThePayDayMoves()
    {
        // دُفع يوم 29 نوفمبر ثم 31 ديسمبر: لا يوم بينهما بلا رواتب.
        List<VariableCostEntry> entries =
        [
            new(new DateOnly(2026, 11, 29), VariableCostRules.Wages, 6_000m, null),
            new(Dec(31), VariableCostRules.Wages, 6_000m, null),
        ];
        for (var end = new DateOnly(2026, 11, 29); end <= new DateOnly(2027, 1, 31); end = end.AddDays(1))
        {
            Assert.Equal(end, VariableCostRules.Recent(entries, end).Basis!.Value.To);
        }
    }

    [Fact]
    public void Recent_SumsEachCategoryAndMovesForwardEveryDay()
    {
        List<VariableCostEntry> entries =
        [
            new(new DateOnly(2026, 11, 17), VariableCostRules.Wages, 5_000m, null),
            new(new DateOnly(2026, 11, 18), VariableCostRules.Wages, 700m, null),
            new(Dec(19), VariableCostRules.Wages, 2_800m, null),
            new(Dec(19), VariableCostRules.Electricity, 200m, Shop1),
            new(Dec(23), VariableCostRules.Wages, 9_000m, null),
        ];
        var (basis, totals) = VariableCostRules.Recent(entries, Dec(22));
        Assert.Equal((new DateOnly(2026, 11, 18), Dec(22)), basis);
        Assert.Equal(3_500m, totals.Single(total => total.Category == VariableCostRules.Wages).Total);
        Assert.Equal(Shop1, totals.Single(total => total.Category == VariableCostRules.Electricity).BranchId);

        var report = ProfitLossRules.Build(new ProfitLossInput(
            Dec(22), Dec(22), null, [new BranchSales(Shop1, "Shop1", 10, 5_000m, 5_000m, 1_500m)], [], totals, basis!.Value.From, basis.Value.To, "النفقات"));
        var wages = report.Expenses.Single(expense => expense.Name == VariableCostRules.Wages);
        Assert.Equal(100m, wages.PerDay);
        Assert.Equal("3,500 ÷ 35 يوماً (من 2026-11-18 إلى 2026-12-22)", wages.Basis);
        Assert.Contains("2026-11-18", report.VariableBasis);

        // في اليوم التالي تتقدّم الفترة يوماً: يخرج 18 نوفمبر ويدخل 23 ديسمبر.
        Assert.Equal(11_800m, VariableCostRules.Recent(entries, Dec(23)).Totals.Single(total => total.Category == VariableCostRules.Wages).Total);
    }
}
