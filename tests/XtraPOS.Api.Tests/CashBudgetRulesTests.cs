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
        Assert.Equal("063_CentralCashBudgets", CentralMigrationRunner.CashBudgetsMigrationId);
    }
}
