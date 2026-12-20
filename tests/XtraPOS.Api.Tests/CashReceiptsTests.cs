using Xunit;
using XtraPOS.Api.Sales;

namespace XtraPOS.Api.Tests;

/// <summary>«نقد ووصولات» (المالك 20 ديسمبر 2026): خانتا النقد والوصولات في التحويل والميزانية.</summary>
public sealed class CashReceiptsTests
{
    [Theory]
    [InlineData("100", "100", null, null, null)]
    [InlineData("100", "100", "50", "50", null)]
    [InlineData(null, null, "50", "50", null)]
    [InlineData("0", "0", "50", "50", null)]
    [InlineData(null, null, null, null, "أدخل مبلغ النقد أو الوصولات.")]
    [InlineData("100", "10", null, null, "مبلغ النقد الأول لا يطابق الثاني. تحقق وأعد الإدخال.")]
    [InlineData("100", "100", "50", "5", "مبلغ الوصولات الأول لا يطابق الثاني. تحقق وأعد الإدخال.")]
    [InlineData("-5", "-5", "50", "50", "المبلغ لا يكون أقل من صفر.")]
    [InlineData("10.555", "10.555", null, null, "المبلغ بخانتين عشريتين على الأكثر.")]
    [InlineData("900000", "900000", "200000", "200000", "المبلغ أكبر من المسموح في حركة واحدة.")]
    public void CheckSplit(string? cash, string? confirmCash, string? receipts, string? confirmReceipts, string? expected)
    {
        static decimal? Value(string? text) => text is null ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, CashReceipts.CheckSplit(Value(cash), Value(confirmCash), Value(receipts), Value(confirmReceipts), CashTransferRules.MaxAmount));
    }

    [Fact]
    public void CashIsTheTotalWithoutTheReceipts()
    {
        Assert.Equal(1400m, CashReceipts.Cash(2000m, 600m));
        Assert.Equal(-1400m, CashReceipts.Cash(-2000m, -600m));
    }

    [Fact]
    public void MigrationIsOneSharedFileForBranchAndCentral()
    {
        Assert.Equal("086_CashReceiptsSplit", XtraPOS.Api.Data.Migrations.MigrationRunner.CashReceiptsSplitMigrationId);
        Assert.Equal("089_CentralCashReceiptsSplit", XtraPOS.Api.Data.Central.CentralMigrationRunner.CashReceiptsSplitMigrationId);
        using var stream = typeof(CashReceipts).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashReceiptsSplit.sql");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var sql = reader.ReadToEnd();
        Assert.Contains("CashTransfers", sql);
        Assert.Contains("CashBudgets", sql);
        Assert.Contains("DEFAULT (0) WITH VALUES", sql);
    }
}
