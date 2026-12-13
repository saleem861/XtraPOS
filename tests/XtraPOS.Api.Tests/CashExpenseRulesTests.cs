using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CashExpenseRulesTests
{
    [Theory]
    [InlineData(null, "أدخل مبلغ النفقة.")]
    [InlineData("0", "أدخل مبلغ النفقة.")]
    [InlineData("-3", "أدخل مبلغ النفقة.")]
    [InlineData("12.345", "المبلغ لا يتجاوز منزلتين عشريتين.")]
    [InlineData("2000000", "المبلغ كبير جداً. تحقق منه.")]
    [InlineData("12.5", null)]
    public void CheckAmount(string? amount, string? expected)
    {
        decimal? value = amount is null ? null : decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, CashExpenseService.CheckAmount(value));
    }

    [Fact]
    public void CleanName_CollapsesSpacesAndLimitsLength()
    {
        Assert.Equal("ايجار الفرع الاول", CashExpenseService.CleanName("  ايجار   الفرع\tالاول "));
        Assert.Equal("", CashExpenseService.CleanName(null));
        Assert.Equal(CashExpenseService.MaxNameLength, CashExpenseService.CleanName(new string('a', 150)).Length);
    }

    [Fact]
    public void CleanNote_EmptyBecomesNull()
    {
        Assert.Null(CashExpenseService.CleanNote("   "));
        Assert.Equal("فاتورة", CashExpenseService.CleanNote(" فاتورة "));
    }

    [Fact]
    public void Migration_SeedsLegacyDestinations_AndBothRunnersUseIt()
    {
        var assembly = typeof(CashExpenseService).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashExpenses.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("N'منظفات', 1", sql);
        Assert.Contains("N'مسحوبات شاربل'", sql);
        Assert.Contains("CashDrawer.Expense", sql);
        Assert.Contains("CashDrawer.ViewExpected", sql);
    }

    [Fact]
    public void Migration_AllowsNegativeExpectedAmount_ButNotNegativeCount()
    {
        var assembly = typeof(CashExpenseService).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashDrawerExpectedNegative.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("DROP CONSTRAINT CK_CashDrawerCounts_Amounts", sql);
        Assert.Contains("CHECK (CountedAmount >= 0);", sql);
        Assert.DoesNotContain("CHECK (CountedAmount >= 0 AND ExpectedAmount", sql);
    }
}
