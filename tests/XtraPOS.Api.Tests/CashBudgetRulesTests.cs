using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CashBudgetRulesTests
{
    [Theory]
    [InlineData(null, "أدخل مبلغ الميزانية.")]
    [InlineData("0", "أدخل مبلغ الميزانية.")]
    [InlineData("-3", "أدخل مبلغ الميزانية.")]
    [InlineData("12.345", "المبلغ لا يتجاوز منزلتين عشريتين.")]
    [InlineData("2000000", "المبلغ كبير جداً. تحقق منه.")]
    [InlineData("500", null)]
    public void CheckAmount(string? amount, string? expected)
    {
        decimal? value = amount is null ? null : decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, CashBudgetService.CheckAmount(value));
    }

    [Fact]
    public void Migration_SeedsLegacyBudgetDestinations_AndPermissions()
    {
        var assembly = typeof(CashBudgetService).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashBudgets.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("N'البنك', 1", sql);
        Assert.Contains("N'الشقة', 0", sql);
        Assert.Contains("CashDrawer.Budget'", sql);
        Assert.Contains("CashDrawer.BudgetApprove", sql);
        Assert.Contains("CHECK (Amount > 0)", sql);
    }

    [Fact]
    public void BothRunnersUseTheSameSqlFile()
    {
        Assert.Equal("074_CashBudgets", MigrationRunner.CashBudgetsMigrationId);
        Assert.Equal("064_CentralCashBudgets", CentralMigrationRunner.CashBudgetsMigrationId);
    }

    [Fact]
    public void ReversalNote_PrefixesTheReason()
    {
        Assert.Equal("عكس ميزانية", CashBudgetReviewService.ReversalNote("  "));
        Assert.Equal("عكس ميزانية: سُجلت مرتين", CashBudgetReviewService.ReversalNote(" سُجلت مرتين "));
        Assert.Equal(CashBudgetService.MaxNoteLength, CashBudgetReviewService.ReversalNote(new string('x', 400)).Length);
    }

    [Fact]
    public void ReviewSummary_NetsReversalsToZero_AndStatusFilterSeparatesThem()
    {
        var at = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
        CashBudgetReviewItem Item(Guid id, decimal amount, Guid? reversalOf, Guid? reversedBy) =>
            new(id, Guid.Empty, "الفرع", 1, "الصندوق", Guid.Empty, "البنك", amount, null, Guid.Empty, "سليم", at, true, reversalOf, reversedBy, null, null);
        var original = Guid.NewGuid();
        var reversal = Guid.NewGuid();
        var items = new[]
        {
            Item(original, 500m, null, reversal),
            Item(reversal, -500m, original, null),
            Item(Guid.NewGuid(), 300m, null, null),
        };
        var summary = CashBudgetReviewService.Summarize(items);
        Assert.Equal(2, summary.Count);
        Assert.Equal(800m, summary.Total);
        Assert.Equal(1, summary.ReversedCount);
        Assert.Equal(500m, summary.Reversed);
        Assert.Equal(300m, summary.Net);
        Assert.Single(items, item => CashBudgetReviewService.MatchesStatus(item, CashBudgetReviewService.StatusActive));
        Assert.Single(items, item => CashBudgetReviewService.MatchesStatus(item, CashBudgetReviewService.StatusReversed));
        Assert.Single(items, item => CashBudgetReviewService.MatchesStatus(item, CashBudgetReviewService.StatusReversal));
    }

    [Fact]
    public void ReversalMigration_AllowsNegativeOnlyForReversals_OnBothDatabases()
    {
        using var stream = typeof(CashBudgetService).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashBudgetReversals.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("ADD ReversalOfBudgetID uniqueidentifier NULL", sql);
        Assert.Contains("CHECK (Amount <> 0 AND (Amount > 0 OR ReversalOfBudgetID IS NOT NULL))", sql);
        Assert.Contains("UX_CashBudgets_ReversalOf", sql);
        Assert.Equal("079_CashBudgetReversals", MigrationRunner.CashBudgetReversalsMigrationId);
        Assert.Equal("073_CentralCashBudgetReversals", CentralMigrationRunner.CashBudgetReversalsMigrationId);
    }
}
