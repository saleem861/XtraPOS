using System.Text.Json;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public class CashShiftReportTests
{
    [Theory]
    [InlineData(null, "Periodic")]
    [InlineData("", "Periodic")]
    [InlineData("periodic", "Periodic")]
    [InlineData("ShiftReceive", "ShiftReceive")]
    [InlineData("shiftend", "ShiftEnd")]
    public void Count_type_defaults_to_periodic(string? value, string expected)
    {
        Assert.Equal(expected, CashDrawerRules.CountType(value));
    }

    [Fact]
    public void Unknown_count_type_is_refused()
    {
        var error = Assert.Throws<CashDrawerException>(() => CashDrawerRules.CountType("Weekly"));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void Only_shift_counts_have_a_report()
    {
        Assert.True(CashDrawerRules.IsShift(CashDrawerRules.ShiftReceive));
        Assert.True(CashDrawerRules.IsShift(CashDrawerRules.ShiftEnd));
        Assert.False(CashDrawerRules.IsShift(CashDrawerRules.Periodic));
        Assert.Equal("استلام شيفت", CashDrawerRules.CountTypeLabel(CashDrawerRules.ShiftReceive));
        Assert.Equal("إنهاء شيفت", CashDrawerRules.CountTypeLabel(CashDrawerRules.ShiftEnd));
        Assert.Equal("جرد طبيعي دوري", CashDrawerRules.CountTypeLabel(CashDrawerRules.Periodic));
    }

    [Fact]
    public void Count_type_migration_is_additive_on_both_databases()
    {
        using var stream = typeof(CashDrawerService).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashDrawerCountType.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("ADD CountType nvarchar(20) NOT NULL", sql);
        Assert.Contains("DEFAULT (N'Periodic') WITH VALUES", sql);
        Assert.Contains("CK_CashDrawerCounts_CountType", sql);
        Assert.Equal("080_CashDrawerCountType", MigrationRunner.CashDrawerCountTypeMigrationId);
        Assert.Equal("075_CentralCashDrawerCountType", CentralMigrationRunner.CashDrawerCountTypeMigrationId);
    }

    [Fact]
    public void Report_totals_sales_and_hides_the_employee_id()
    {
        var report = new CashShiftReport { CountedByUserId = Guid.NewGuid(), CashSales = 100m, CardSales = 20m, CreditSales = 5m, OtherSales = 1m };
        Assert.Equal(126m, report.TotalSales);
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"totalSales\":126", json);
        Assert.DoesNotContain("countedByUserId", json);
    }
}
