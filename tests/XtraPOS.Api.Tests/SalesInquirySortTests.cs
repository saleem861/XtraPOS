using System.Text.Json;
using Microsoft.AspNetCore.Http;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public class SalesInquirySortTests
{
    private static readonly string[] AllColumns =
    [
        "saleNumber", "itemNumber", "itemName", "quantity", "originalPrice", "customerPrice", "executedPrice", "total",
        "unitCost", "unitProfit", "cost", "earn", "completedAt", "customerName", "customerNumber", "stationNumber", "modified",
    ];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SaleID; DROP TABLE dbo.Sales")]
    public void Parse_UnknownColumnKeepsTheUsualOrder(string? column) =>
        Assert.Null(SalesInquirySort.Parse(column, true, true));

    [Theory]
    [InlineData("unitCost")]
    [InlineData("unitProfit")]
    [InlineData("cost")]
    [InlineData("earn")]
    public void Parse_CostColumnsNeedTheProfitPermission(string column)
    {
        Assert.Null(SalesInquirySort.Parse(column, false, false));
        Assert.NotNull(SalesInquirySort.Parse(column, false, true));
    }

    [Fact]
    public void OrderBy_KeepsEmptyCellsLastInBothDirections()
    {
        foreach (var descending in new[] { false, true })
        {
            var order = SalesInquirySort.Parse("customerName", descending, false)!.OrderBy("merged");
            Assert.StartsWith("CASE WHEN NULLIF(merged.Name, N'') IS NULL THEN 1 ELSE 0 END, merged.Name " + (descending ? "DESC" : "ASC"), order);
        }
    }

    /// <summary>على SQL Server حقيقي: مبيعات VellPOS والأرشيف القديم مرتَّبة معاً عبر الصفحات. تُتخطى بلا قاعدة.</summary>
    [Fact]
    public async Task Sorting_CoversEveryPageAndTheLegacyArchive()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("SalesSort");
        if (database is null) return;
        await SeedAsync(database);

        Assert.Equal(["9", "10", "200", "3000", "A5"], await ReadAsync(database, "itemNumber", false, "itemNumber"));
        Assert.Equal(["3000", "200", "10", "9", "A5"], await ReadAsync(database, "itemNumber", true, "itemNumber"));
        Assert.Equal(["10", "A5", "3000", "9", "200"], await ReadAsync(database, "total", false, "itemNumber"));
        Assert.Equal(["200", "9", "3000", "A5", "10"], await ReadAsync(database, "total", true, "itemNumber"));
        // الأقدم أولاً: فاتورتا الأرشيف (10:30 و11:30 محلياً) بين بيعتي VellPOS (10:00 و11:00 محلياً) وبعدهما.
        Assert.Equal(["9", "10", "A5", "200", "3000"], await ReadAsync(database, "completedAt", false, "itemNumber"));
        // بلا زبون: آخراً في الاتجاهين.
        Assert.Equal(["أحمد", "أحمد", "سعاد", "", ""], await ReadAsync(database, "customerName", false, "customerName"));
        Assert.Equal(["سعاد", "أحمد", "أحمد", "", ""], await ReadAsync(database, "customerName", true, "customerName"));

        // بلا ترتيب مختار: الأحدث أولاً مع دمج النظامين، وبلا تحديد فرع أيضاً (فرع الجهاز).
        Assert.Equal(["3000", "200", "A5", "9", "10"], await ReadAsync(database, "", false, "itemNumber"));
        Assert.Equal(["3000", "200", "A5", "9", "10"], await ReadAsync(database, "", false, "itemNumber", branchSelected: false));

        foreach (var column in AllColumns)
        {
            foreach (var descending in new[] { false, true })
            {
                var items = await ReadAsync(database, column, descending, "itemNumber");
                Assert.Equal(5, items.Distinct().Count());
                Assert.Equal(5, items.Count);
            }
        }
    }

    private static async Task<List<string>> ReadAsync(FollowerCentralDatabase database, string column, bool descending, string field, bool branchSelected = true)
    {
        var values = new List<string>();
        for (var skip = 0; skip < 6; skip += 2)
        {
            await using var connection = await database.OpenAsync();
            var result = await SalesInquiryEndpoints.InquiryResultAsync(
                connection, FollowerCentralDatabase.Actor, true, Array.Empty<object>(), false, skip, 2,
                SalesInquirySort.Parse(column, descending, true),
                true, "2026-12-01", "2026-12-31", false, null, null, false, null, false, false, null, false, null, false, null,
                false, null, false, null, false, null, false, null, false, branchSelected, branchSelected ? "Shop1" : null, branchSelected ? "01" : null, CancellationToken.None);
            using var body = JsonDocument.Parse(JsonSerializer.Serialize(((IValueHttpResult)result).Value));
            Assert.Equal(5, body.RootElement.GetProperty("total").GetInt32());
            values.AddRange(body.RootElement.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty(field).ToString()));
        }

        return values;
    }

    private static Task SeedAsync(FollowerCentralDatabase database) => database.ExecuteAsync(
        $"""
         DECLARE @business uniqueidentifier = '{FollowerCentralDatabase.Business}', @branch uniqueidentifier = '{FollowerCentralDatabase.Branch}', @user uniqueidentifier = '{FollowerCentralDatabase.User}';
         DECLARE @station uniqueidentifier = (SELECT TOP (1) StationID FROM dbo.POSStations WHERE BranchID = @branch);
         DECLARE @item uniqueidentifier = NEWID(), @customer uniqueidentifier = NEWID(), @first uniqueidentifier = NEWID(), @second uniqueidentifier = NEWID();
         INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsProhibited, IsPublishedOnline, IsActive, CreatedAt, UpdatedAt)
         VALUES (@item, N'9', N'صنف', 0, 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
         INSERT INTO dbo.Customers (CustomerID, BusinessID, CustomerNumber, Name) VALUES (@customer, @business, N'55', N'أحمد');
         INSERT INTO dbo.Sales (SaleID, BusinessID, BranchID, POSStationID, DeviceID, CartID, CustomerID, CashierUserID, SaleNumber, Status, Subtotal, DiscountTotal, Total, CreatedAt, CompletedAt)
         VALUES (@first, @business, @branch, @station, '{FollowerCentralDatabase.Device}', NEWID(), @customer, @user, 1, N'Completed', 45, 0, 45, '2026-12-05T08:00:00', '2026-12-05T08:00:00'),
                (@second, @business, @branch, @station, '{FollowerCentralDatabase.Device}', NEWID(), NULL, @user, 2, N'Completed', 50, 0, 50, '2026-12-05T09:00:00', '2026-12-05T09:00:00');
         INSERT INTO dbo.SaleItems (SaleItemID, SaleID, LineNumber, PricingMode, ItemID, ItemNumberSnapshot, ItemNameSnapshot, Quantity, UnitPrice, ResolvedUnitPrice, LineTotal, PriceSource, ResolvedPriceSource, PricingResolvedAt, StockOwnerItemID, StockOwnerItemNumberSnapshot, StockOwnerConversionFactor, StockOwnerQuantity, UnitCostSnapshot, LineCostSnapshot, CreatedAt)
         VALUES (NEWID(), @first, 1, N'Fixed', @item, N'9', N'تفاح', 1, 40, 40, 40, N'Test', N'Test', SYSUTCDATETIME(), @item, N'9', 1, 1, 30, 30, SYSUTCDATETIME()),
                (NEWID(), @first, 2, N'Fixed', @item, N'10', N'برتقال', 1, 5, 5, 5, N'Test', N'Test', SYSUTCDATETIME(), @item, N'9', 1, 1, NULL, NULL, SYSUTCDATETIME()),
                (NEWID(), @second, 1, N'Fixed', @item, N'200', N'خبز', 2, 25, 25, 50, N'Test', N'Test', SYSUTCDATETIME(), @item, N'9', 1, 2, 20, 40, SYSUTCDATETIME());
         INSERT INTO dbo.LegacySalesInvoices (SourceDb, LegacyOrderID, BusinessID, BranchID, LegacyPOSNumber, SaleDate, SaleTime, SoldAtLocal, CustomerName, HasLegacyHeader, LineCount, ReturnLineCount, ItemsTotal, CostTotal, ProfitTotal)
         VALUES (N'Shop1', 700, @business, @branch, 1, '2026-12-05', '10:30:00', '2026-12-05T10:30:00', N'سعاد', 1, 1, 0, 10, 6, 4),
                (N'Shop1', 701, @business, @branch, 2, '2026-12-05', '11:30:00', '2026-12-05T11:30:00', N'', 1, 1, 0, 20, 12, 8);
         INSERT INTO dbo.LegacySalesLines (LegacyInvoiceID, SourceDb, LegacySalesSerial, BranchID, SaleDate, SaleTime, ItemNumber, ItemName, Quantity, OriginalPrice, CustomerPrice, UnitPrice, LineTotal, UnitCost, LineCost, LineProfit, IsModified)
         SELECT LegacyInvoiceID, N'Shop1', LegacyOrderID, @branch, SaleDate, SaleTime, CASE LegacyOrderID WHEN 700 THEN N'A5' ELSE N'3000' END, N'صنف قديم', 1, ItemsTotal, ItemsTotal, ItemsTotal, ItemsTotal, CostTotal, CostTotal, ProfitTotal, 0
         FROM dbo.LegacySalesInvoices;
         """);
}
