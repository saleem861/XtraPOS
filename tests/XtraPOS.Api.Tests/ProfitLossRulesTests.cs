using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class ProfitLossRulesTests
{
    private static readonly Guid Shop1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Shop2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateOnly Day1 = new(2026, 12, 1);

    [Theory]
    [InlineData(70, "Daily", 70)]
    [InlineData(700, "Weekly", 100)]
    [InlineData(3650, "Yearly", 10)]
    public void PerDay_ConvertsEachPeriod(decimal amount, string period, decimal expected) =>
        Assert.Equal(expected, ProfitLossRules.PerDay(amount, period));

    [Fact]
    public void PerDay_MonthlyIsTwelveMonthsOverAYear() =>
        Assert.Equal(1000m * 12m / 365m, ProfitLossRules.PerDay(1000m, "Monthly"));

    [Fact]
    public void BasisWindow_IsTheLastSixtyDaysWithDataBeforeTheReport()
    {
        var window = ProfitLossRules.BasisWindow(new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 12));
        Assert.Equal((new DateOnly(2026, 10, 2), new DateOnly(2026, 11, 30)), window);
        Assert.Equal(new DateOnly(2026, 12, 12), ProfitLossRules.BasisWindow(null, new DateOnly(2026, 12, 12))!.Value.To);
        Assert.Null(ProfitLossRules.BasisWindow(null, null));
    }

    [Fact]
    public void ClampTo_NeverPassesToday() =>
        Assert.Equal(new DateOnly(2026, 12, 13), ProfitLossRules.ClampTo(new DateOnly(2026, 12, 31), new DateOnly(2026, 12, 13)));

    [Fact]
    public void Loss_GivesBreakEvenAndAClearRecommendation()
    {
        // 10 أيام، مبيعات 10,000 بهامش 20% = 2,000 مجمل ربح. رواتب 6,000 في 60 يوماً = 100 يومياً، إيجار 6,000 شهرياً.
        var report = ProfitLossRules.Build(new ProfitLossInput(
            Day1, Day1.AddDays(9), null,
            [new BranchSales(Shop1, "Shop1", 50, 10_000m, 10_000m, 2_000m)],
            [new FixedCostItem("إيجار", 6_000m, "Monthly", null)],
            [new VariableCostTotal("رواتب ويوميات", 6_000m, null)],
            new DateOnly(2026, 10, 2), new DateOnly(2026, 11, 30), "القديم"));

        Assert.Equal(10, report.Days);
        Assert.Equal(2_000m, report.GrossProfit);
        Assert.Equal(20m, report.GrossMarginPercent);
        Assert.Equal(1_000m, report.VariableExpenses);
        Assert.Equal(Math.Round(6_000m * 12m / 365m * 10m, 2), report.FixedExpenses);
        Assert.Equal("خسارة", report.Result);
        Assert.True(report.NetProfit < 0);
        Assert.NotNull(report.BreakEvenSalesPerDay);
        Assert.True(report.BreakEvenSalesPerDay > report.SalesPerDay);
        Assert.StartsWith("خسارة", report.Recommendation);
        Assert.Contains(report.Reasons, reason => reason.Contains("أقل من نقطة التعادل"));
        Assert.Contains(report.Actions, action => action.Contains("«إيجار»"));
    }

    [Fact]
    public void Profit_RecommendsKeepingTheMargin()
    {
        var report = ProfitLossRules.Build(new ProfitLossInput(
            Day1, Day1, null,
            [new BranchSales(Shop1, "Shop1", 10, 5_000m, 5_000m, 1_500m)],
            [new FixedCostItem("ضريبة", 365m, "Yearly", null)],
            [],
            null, null, "القديم"));

        Assert.Equal("ربح", report.Result);
        Assert.Equal(1_499m, report.NetProfit);
        Assert.StartsWith("ربح", report.Recommendation);
        Assert.Contains(report.Notes, note => note.Contains("والرواتب والكهرباء"));
    }

    [Fact]
    public void OneBranch_TakesItsShareOfCompanyCostsAndAllOfItsOwn()
    {
        var input = new ProfitLossInput(
            Day1, Day1, Shop2,
            [
                new BranchSales(Shop1, "Shop1", 10, 3_000m, 3_000m, 600m),
                new BranchSales(Shop2, "Shop2", 10, 1_000m, 1_000m, 200m),
            ],
            [
                new FixedCostItem("كهرباء الشركة", 400m, "Daily", null),
                new FixedCostItem("إيجار Shop2", 50m, "Daily", Shop2),
                new FixedCostItem("إيجار Shop1", 80m, "Daily", Shop1),
            ],
            [],
            null, null, "القديم");
        var report = ProfitLossRules.Build(input);
        Assert.Equal("Shop2", report.BranchLabel);
        Assert.Equal(1_000m, report.Sales);
        Assert.Equal(150m, report.FixedExpenses); // 400 × 25% + 50
        Assert.Empty(report.BranchRows);
    }

    [Fact]
    public void AllBranches_ListsEachBranchAndFlagsTheLosingOne()
    {
        var report = ProfitLossRules.Build(new ProfitLossInput(
            Day1, Day1, null,
            [
                new BranchSales(Shop1, "Shop1", 10, 3_000m, 3_000m, 900m),
                new BranchSales(Shop2, "Shop2", 10, 1_000m, 1_000m, 100m),
            ],
            [new FixedCostItem("إيجار Shop2", 300m, "Daily", Shop2)],
            [],
            null, null, "القديم"));
        Assert.Equal(2, report.BranchRows.Count);
        var shop2 = report.BranchRows.Single(row => row.BranchId == Shop2);
        Assert.Equal(-200m, shop2.Net);
        Assert.Contains(report.Reasons, reason => reason.Contains("«Shop2» خاسر"));
    }

    [Fact]
    public void UncostedSales_AreEstimatedWithTheSameMarginAndNoted()
    {
        var report = ProfitLossRules.Build(new ProfitLossInput(
            Day1, Day1, null,
            [new BranchSales(Shop1, "Shop1", 10, 1_000m, 800m, 160m)],
            [], [], null, null, "القديم"));
        Assert.Equal(200m, report.GrossProfit);
        Assert.Equal(200m, report.UncostedSales);
        Assert.Contains(report.Notes, note => note.Contains("بلا تكلفة مسجلة"));
        Assert.Contains(report.Notes, note => note.Contains("التكاليف الثابتة"));
    }

    [Fact]
    public void NoSales_SaysSo()
    {
        var report = ProfitLossRules.Build(new ProfitLossInput(Day1, Day1, null, [], [], [], null, null, "القديم"));
        Assert.Equal("لا بيانات", report.Result);
        Assert.Contains(report.Reasons, reason => reason.Contains("لا توجد مبيعات"));
    }

    [Theory]
    [InlineData(null, 10, "Monthly", "اكتب اسم البند.")]
    [InlineData("إيجار", 0, "Monthly", "أدخل مبلغ البند.")]
    [InlineData("إيجار", 10.555, "Monthly", "المبلغ لا يتجاوز منزلتين عشريتين.")]
    [InlineData("إيجار", 10, "Hourly", "اختر كل كم يُدفع البند.")]
    [InlineData("إيجار", 1750, "Monthly", null)]
    public void CheckFixedCost(string? name, double amount, string period, string? expected) =>
        Assert.Equal(expected, ProfitLossEndpoints.CheckFixedCost(new ProfitLossEndpoints.FixedCostRequest(name, (decimal)amount, period, null, null, true)));

    [Fact]
    public void CentralMigration_062_IsAdditive()
    {
        var assembly = typeof(CentralMigrationRunner).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.062_CentralFinanceCosts.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("dbo.FinanceFixedCosts", sql);
        Assert.Contains("dbo.FinanceCostHistory", sql);
        Assert.DoesNotContain("DROP ", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE ", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("062_CentralFinanceCosts", CentralMigrationRunner.FinanceCostsMigrationId);
    }
}
