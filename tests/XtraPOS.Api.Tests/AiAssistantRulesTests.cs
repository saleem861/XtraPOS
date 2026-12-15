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
    [InlineData("UPDATE dbo.Items SET IsActive = 0 WHERE ItemID = 5", "Items")]
    [InlineData("UPDATE [dbo].[ItemPrices] SET Price = 12.5 WHERE ItemID IN (SELECT ItemID FROM Items WHERE Name LIKE N'%قهوة%')", "ItemPrices")]
    [InlineData("INSERT INTO FinanceFixedCosts (BusinessID, Name, Amount, PeriodType) VALUES (NEWID(), N'إيجار', 100, N'Monthly')", "FinanceFixedCosts")]
    [InlineData("DELETE FROM QuickItemSetLines WHERE LineID = 3", "QuickItemSetLines")]
    public void CheckWrite_AcceptsOneChangeOnAllowedTable(string sql, string table)
    {
        Assert.Null(AiSqlGuard.CheckWrite(sql, out var target));
        Assert.Equal(table, target);
    }

    [Theory]
    [InlineData("UPDATE Users SET PasswordHash = '' WHERE UserID = 1")]
    [InlineData("DELETE FROM Sales WHERE SaleID = 1")]
    [InlineData("UPDATE Items SET IsActive = 0")]
    [InlineData("DELETE FROM Customers")]
    [InlineData("UPDATE i SET Name = 'x' FROM Users i WHERE 1 = 1")]
    [InlineData("UPDATE Items SET Name = 'x' WHERE ItemID = 1; DELETE FROM Items WHERE 1=1")]
    [InlineData("DELETE i FROM Users i WHERE i.UserID = 1")]
    [InlineData("UPDATE Items SET Name = 'x' OUTPUT inserted.* INTO Users WHERE ItemID = 1")]
    [InlineData("DROP TABLE Items")]
    [InlineData("SELECT 1")]
    public void CheckWrite_RejectsDangerousChanges(string sql) => Assert.NotNull(AiSqlGuard.CheckWrite(sql, out _));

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
