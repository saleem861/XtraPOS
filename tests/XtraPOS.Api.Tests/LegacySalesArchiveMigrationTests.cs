using XtraPOS.Api.Data.Central;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>أرشيف مبيعات النظام القديم: جداول منفصلة، إضافة فقط، ولا يلمس المبيعات أو المخزون.</summary>
public sealed class LegacySalesArchiveMigrationTests
{
    private static string ReadMigration()
    {
        var assembly = typeof(CentralMigrationRunner).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.065_CentralLegacySalesArchive.sql");
        Assert.NotNull(stream);
        return new StreamReader(stream!).ReadToEnd();
    }

    [Fact]
    public void Migration_CreatesArchiveTablesAndGrowthView()
    {
        var sql = ReadMigration();
        Assert.Contains("CREATE TABLE dbo.LegacySalesInvoices", sql);
        Assert.Contains("CREATE TABLE dbo.LegacySalesLines", sql);
        Assert.Contains("UQ_LegacySalesInvoices_Source UNIQUE (SourceDb, LegacyOrderID)", sql);
        Assert.Contains("UQ_LegacySalesLines_Source UNIQUE (SourceDb, LegacySalesSerial)", sql);
        Assert.Contains("CREATE OR ALTER VIEW dbo.LegacySalesForGrowth", sql);
        Assert.Equal("065_CentralLegacySalesArchive", CentralMigrationRunner.LegacySalesArchiveMigrationId);
    }

    [Fact]
    public void Migration_IsAdditiveAndLeavesSalesAndStockAlone()
    {
        var sql = ReadMigration();
        Assert.DoesNotContain("DROP ", sql, StringComparison.OrdinalIgnoreCase);
        foreach (var table in new[] { "dbo.Sales ", "dbo.SaleItems", "dbo.SalePayments", "StockMovements", "BranchStockSnapshots", "BranchStockBalances", "DailySalesRate" })
        {
            Assert.DoesNotContain(table, sql, StringComparison.OrdinalIgnoreCase);
        }
    }
}
