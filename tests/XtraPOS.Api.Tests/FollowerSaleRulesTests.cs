using Microsoft.AspNetCore.Http;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«الفرع التابع» يبيع على قاعدة المركز مباشرة (قرار المالك 12 ديسمبر 2026).</summary>
public sealed class FollowerSaleRulesTests
{
    [Fact]
    public void Follower_point_sale_numbers_live_in_their_own_block()
    {
        Assert.Equal((300_000_001L, 399_999_999L), CentralFollowerRoute.SaleNumberRange(3));
        Assert.Equal((100_000_001L, 199_999_999L), CentralFollowerRoute.SaleNumberRange(1));
        Assert.Equal(100_007, CentralFollowerRoute.StationNumber(7));
    }

    [Theory]
    [InlineData("/api/pos/checkout", "POST", true, false)]
    [InlineData("/api/pos/cash-session/current", "GET", true, false)]
    [InlineData("/api/pos/held-sales", "POST", true, false)]
    [InlineData("/api/items", "GET", true, false)]
    [InlineData("/api/customers", "POST", true, false)]
    [InlineData("/api/device-settings/current", "GET", true, false)]
    [InlineData("/api/pos/credit-sales/enabled", "GET", true, false)]
    [InlineData("/api/cash-drawer/context", "GET", true, false)]
    [InlineData("/api/purchases", "GET", true, false)]
    [InlineData("/api/transfers", "POST", true, false)]
    [InlineData("/api/transfers/00000000-0000-0000-0000-000000000001/receive", "POST", true, false)]
    [InlineData("/api/pos/credit-sales", "POST", true, false)]
    [InlineData("/api/pos/credit-collections", "POST", true, false)]
    [InlineData("/api/pos/credit-debt-reversals", "POST", true, false)]
    [InlineData("/api/pos/credit-reversals", "POST", true, false)]
    [InlineData("/api/purchases", "POST", true, false)]
    [InlineData("/api/purchases/payments", "POST", true, false)]
    [InlineData("/api/cash-drawer/counts", "POST", true, false)]
    [InlineData("/api/cash-transfers", "POST", true, false)]
    [InlineData("/api/cash-expenses", "POST", true, false)]
    [InlineData("/api/cash-budgets", "POST", true, false)]
    [InlineData("/api/central/refresh-prices", "POST", true, false)]
    [InlineData("/api/pos/membership-verifications", "POST", true, false)]
    [InlineData("/api/pos/membership-counter/watch", "POST", true, false)]
    [InlineData("/api/quick-items/manage", "PUT", true, false)]
    [InlineData("/api/device-settings", "PUT", true, false)]
    [InlineData("/api/users", "POST", true, false)]
    [InlineData("/api/finance/fixed-costs", "POST", true, false)]
    [InlineData("/api/pos/wifi", "PUT", true, false)]
    [InlineData("/api/ai/ask", "POST", true, false)]
    [InlineData("/api/cash-errors/actions", "POST", true, false)]
    [InlineData("/api/device/reset", "POST", false, true)]
    [InlineData("/api/local-printer/status", "GET", false, true)]
    [InlineData("/api/central-host/devices/current", "GET", false, false)]
    [InlineData("/api/inventory/sessions", "POST", false, false)]
    [InlineData("/api/auth/login", "POST", false, false)]
    [InlineData("/index.html", "GET", false, false)]
    public void Follower_pc_reads_everything_from_central_and_writes_only_built_paths(string path, string method, bool central, bool unavailable)
    {
        Assert.Equal(central, CentralFollowerRoute.RoutesToCentral(new PathString(path), method));
        Assert.Equal(unavailable, CentralFollowerRoute.IsUnavailablePath(new PathString(path), method));
    }

    [Theory]
    [InlineData("/api/local-printer/print-receipt", true)]
    [InlineData("/api/local-printer/open-drawer", true)]
    [InlineData("/api/local-printer/printers", true)]
    [InlineData("/api/pos/checkout", false)]
    public void Follower_pc_prints_from_the_browser_instead_of_the_branch_agent(string path, bool browser)
    {
        Assert.Equal(browser, CentralFollowerRoute.IsLocalPrinterPath(new PathString(path)));
        var answer = System.Text.Json.JsonSerializer.SerializeToElement(CentralFollowerRoute.BrowserPrintAnswer);
        Assert.True(answer.GetProperty("unsupported").GetBoolean());
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.False(answer.GetProperty("supported").GetBoolean());
    }

    [Fact]
    public void Branch_and_business_come_from_the_follower_link_not_settings()
    {
        Assert.Null(CentralFollowerRoute.Setting("BranchID"));
        var business = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var central = new SqlEndpointSettings("Central", SqlEndpointSettings.Remote, "central.example", null, 1433, "XtraPOS_Central", SqlEndpointSettings.SqlLogin, "u", "p", true, true);
        CentralFollowerRoute.Set(new CentralFollowerRoute(central, Guid.NewGuid(), business, branch, 4));
        try
        {
            Assert.Equal(branch, CentralFollowerRoute.Setting("BranchID"));
            Assert.Equal(business, CentralFollowerRoute.Setting("BusinessID"));
            Assert.Null(CentralFollowerRoute.Setting("ReplicaState"));
            Assert.Equal("@followerSaleNumber", CentralFollowerRoute.SaleNumberSql);
        }
        finally
        {
            CentralFollowerRoute.Set(null);
        }

        Assert.Equal("NEXT VALUE FOR dbo.SaleNumberSequence", CentralFollowerRoute.SaleNumberSql);
    }

    [Fact]
    public void Sale_takes_stock_from_central_and_the_branch_gets_the_difference()
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var changes = FollowerSaleStock.Changes([Line(owner, 3m), Line(owner, 2m), Line(other, -1m), Line(Guid.NewGuid(), 0m)]);
        Assert.Equal(2, changes.Count);
        Assert.Equal(-5m, changes.Single(change => change.ItemId == owner).Delta);
        Assert.Equal(1m, changes.Single(change => change.ItemId == other).Delta);

        // طلب التصحيح لا يقبل كمية سالبة: الفارق = المعدودة − المفترضة.
        Assert.Equal((0m, 5m), FollowerSaleStock.CorrectionFor(-5m));
        Assert.Equal((2m, 0m), FollowerSaleStock.CorrectionFor(2m));

        var sale = Guid.NewGuid();
        Assert.Equal(FollowerSaleStock.RequestId(sale, owner), FollowerSaleStock.RequestId(sale, owner));
        Assert.NotEqual(FollowerSaleStock.RequestId(sale, owner), FollowerSaleStock.RequestId(sale, other));
        Assert.Equal("بيع من النقطة التابعة 3 (فاتورة 300000002)", FollowerSaleStock.Reason(3, 300_000_002));
    }

    private static CheckoutService.PreparedLine Line(Guid owner, decimal quantity) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Fixed", owner, "1", "Item", quantity, 1m, quantity, null, null, null, "Price0",
            owner, "1", 1m, quantity, null, null, null, null, null, null, null, null, null, null, null, null, null,
            null, null, null, 1m, "Price0", "None");
}
