using XtraPOS.Api.Ai;
using XtraPOS.Api.Data.Central;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class AiAssistantRulesTests
{
    [Theory]
    [InlineData("SELECT TOP 10 Name FROM dbo.Items")]
    [InlineData("select count(*) from Sales where SaleDate >= '2026-12-01';")]
    [InlineData("WITH t AS (SELECT ItemID FROM Items) SELECT COUNT(*) FROM t")]
    [InlineData("SELECT Name FROM Items WHERE Name = N'delete; drop table x'")]
    public void CheckRead_AcceptsOneSelect(string sql) => Assert.Null(AiSqlGuard.CheckRead(sql));

    [Theory]
    [InlineData("")]
    [InlineData("UPDATE Items SET Name = 'x' WHERE ItemID = 1")]
    [InlineData("SELECT * INTO Copy FROM Items")]
    [InlineData("SELECT 1; DROP TABLE Items")]
    [InlineData("SELECT 1 -- note")]
    [InlineData("EXEC sp_who")]
    [InlineData("SELECT * FROM OPENROWSET('x','y','z')")]
    [InlineData("WITH d AS (SELECT 1 a) DELETE FROM Items")]
    [InlineData("SELECT 1 WAITFOR DELAY '00:00:10'")]
    public void CheckRead_RejectsAnythingElse(string sql) => Assert.NotNull(AiSqlGuard.CheckRead(sql));

    [Theory]
    [InlineData("SELECT Phone FROM Customers")]
    [InlineData("SELECT CustomerPhone AS x FROM Sales")]
    [InlineData("SELECT PasswordHash FROM Users")]
    [InlineData("SELECT ApiKey FROM AiSettings")]
    [InlineData("SELECT Body FROM dbo.AiMessages")]
    [InlineData("SELECT SettingValue FROM SystemSettings")]
    [InlineData("SELECT Net FROM dbo.PayrollSlips")]
    [InlineData("SELECT CustomerName FROM Customers FOR JSON AUTO")]
    [InlineData("SELECT * FROM Customers")]
    [InlineData("SELECT TOP (5) c.* FROM Customers c")]
    [InlineData("WITH t(a, b, c) AS (SELECT TOP 5 * FROM Customers) SELECT b FROM t")]
    [InlineData("SELECT 'a' x, 'b' y UNION ALL SELECT DISTINCT * FROM Customers")]
    public void CheckRead_KeepsPrivateDataAway(string sql) => Assert.NotNull(AiSqlGuard.CheckRead(sql));

    [Theory]
    [InlineData("SELECT COUNT(*) FROM Sales")]
    [InlineData("SELECT SUM(Quantity * UnitPrice) FROM SaleItems")]
    [InlineData("SELECT ItemID FROM SecretItemLimits")]
    [InlineData("SELECT CustomerName FROM Customers WHERE CustomerName LIKE N'%phone%'")]
    public void CheckRead_AllowsOrdinaryColumns(string sql) => Assert.Null(AiSqlGuard.CheckRead(sql));

    [Fact]
    public void Estimate_BroadQuestionIsExpensive_NarrowIsCheap()
    {
        var narrow = AiCostEstimator.For(1, 10);
        var broad = AiCostEstimator.For(4, 20_000);
        Assert.Equal("low", narrow.Level);
        Assert.False(narrow.Expensive);
        Assert.True(broad.Expensive);
        Assert.True(broad.CostUsd > narrow.CostUsd);
    }

    [Fact]
    public void QuickEstimate_WarnsOnlyForBroadQuestions()
    {
        Assert.False(AiCostEstimator.Quick("كم مبيعات اليوم؟").Expensive);
        Assert.True(AiCostEstimator.Quick("اعرض كل المبيعات لكل الأصناف في كل الفروع بالتفصيل خلال السنة").Expensive);
    }

    [Fact]
    public void Cost_UsesHaikuPrices() =>
        Assert.Equal(0.6m, AiCostEstimator.Cost(1_000_000, 1_000_000));

    [Theory]
    [InlineData(null, "اكتب السؤال أولاً.")]
    [InlineData("   ", "اكتب السؤال أولاً.")]
    [InlineData("كم مبيعات اليوم؟", null)]
    public void CheckQuestion(string? question, string? expected) => Assert.Equal(expected, AiAssistantEndpoints.CheckQuestion(question));

    [Fact]
    public void KeyHint_ShowsOnlyLastFour() => Assert.Equal("…wxyz", AiAssistantEndpoints.KeyHint("sk-ant-api03-abcdefwxyz"));

    [Fact]
    public void ItemStock_ReadsCentralBranchSnapshots_AndNeverWrites()
    {
        Assert.Contains("dbo.BranchStockSnapshots", AiAssistantService.ItemStockSql);
        Assert.DoesNotContain("BranchStockBalances", AiAssistantService.ItemStockSql);
        Assert.DoesNotContain("UPDATE ", AiAssistantService.ItemStockSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE ", AiAssistantService.ItemStockSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BranchStockSnapshots", AiAssistantService.TableHint);
    }

    [Fact]
    public void Prompt_KnowsTheLegacySalesArchive()
    {
        Assert.Contains("LegacySalesInvoices", AiAssistantService.TableHint);
        Assert.Contains("LegacySalesLines", AiAssistantService.TableHint);
    }

    [Fact]
    public void SalesTotalsText_ListsBranchesWithSalesAndTheTotal()
    {
        var text = AiAssistantService.SalesTotalsText(new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31),
        [
            new XtraPOS.Api.Sales.BranchSales(Guid.NewGuid(), "الفرع الأول", 10, 1500.5m, 1500.5m, 300m),
            new XtraPOS.Api.Sales.BranchSales(Guid.NewGuid(), "المخزن", 0, 0m, 0m, 0m),
            new XtraPOS.Api.Sales.BranchSales(Guid.NewGuid(), "الفرع الثاني", 5, 499.5m, 499.5m, 100m),
        ]);
        Assert.Contains("الفرع الأول|10|1500.5|300", text);
        Assert.DoesNotContain("المخزن", text);
        Assert.Contains("المجموع|15|2000|400", text);
    }

    [Fact]
    public void CentralMigration_063_IsAdditive()
    {
        var assembly = typeof(CentralMigrationRunner).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.063_CentralAiAssistant.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("dbo.AiSettings", sql);
        Assert.Contains("dbo.AiActivityLog", sql);
        Assert.DoesNotContain("DROP ", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("063_CentralAiAssistant", CentralMigrationRunner.AiAssistantMigrationId);
    }
}
