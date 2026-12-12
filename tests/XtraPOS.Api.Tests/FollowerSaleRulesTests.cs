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
    [InlineData("/api/pos/checkout", true, false)]
    [InlineData("/api/pos/cash-session/current", true, false)]
    [InlineData("/api/pos/held-sales", true, false)]
    [InlineData("/api/items", true, false)]
    [InlineData("/api/pricing/items/x", true, false)]
    [InlineData("/api/customers", true, false)]
    [InlineData("/api/quick-items/current", true, false)]
    [InlineData("/api/device-settings/current", true, false)]
    [InlineData("/api/pos/credit-sales/enabled", false, true)]
    [InlineData("/api/cash-drawer/context", false, true)]
    [InlineData("/api/central/refresh-prices", false, true)]
    [InlineData("/api/quick-items/manage", false, true)]
    [InlineData("/api/central-host/devices/current", false, false)]
    [InlineData("/api/inventory/sessions", false, false)]
    [InlineData("/api/auth/me", false, false)]
    public void Only_sale_paths_go_to_the_central_database(string path, bool sale, bool unavailable)
    {
        Assert.Equal(sale, CentralFollowerRoute.IsSalePath(new PathString(path)));
        Assert.Equal(unavailable, CentralFollowerRoute.IsUnavailablePath(new PathString(path)));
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
