using XtraPOS.Api.Catalog;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Setup;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«فرع تابع» بقاعدة بيانات خاصة (كاونتر جديد لفرع موجود)، المالك 14 ديسمبر 2026.</summary>
public sealed class CounterDatabaseTests
{
    [Fact]
    public void Counter_sale_numbers_live_in_the_points_own_block()
    {
        var (first, last) = CentralFollowerRoute.SaleNumberRange(23);
        Assert.Equal(2_300_000_017, XtraPOS.Api.Sales.CounterSaleNumbers.Moved(23, 17));
        Assert.Equal(first, XtraPOS.Api.Sales.CounterSaleNumbers.Moved(23, 1));
        Assert.InRange(XtraPOS.Api.Sales.CounterSaleNumbers.Moved(23, 17), first, last);
        Assert.NotInRange(XtraPOS.Api.Sales.CounterSaleNumbers.Moved(24, 1), first, last);
    }

    [Fact]
    public void Counter_marker_is_a_positive_point_number()
    {
        Assert.Equal(12, CounterDatabase.Parse("12"));
        Assert.Equal(7, CounterDatabase.Parse(" 7 "));
        Assert.Null(CounterDatabase.Parse(null));
        Assert.Null(CounterDatabase.Parse(""));
        Assert.Null(CounterDatabase.Parse("0"));
        Assert.Null(CounterDatabase.Parse("-3"));
        Assert.Null(CounterDatabase.Parse("abc"));
    }

    [Fact]
    public void Counter_posts_only_real_deltas_to_central()
    {
        Assert.True(StockCentralRelay.CounterMovementPosts(false, StockPostingModes.Delta, -2m));
        Assert.True(StockCentralRelay.CounterMovementPosts(false, StockPostingModes.Delta, 5m));
        Assert.False(StockCentralRelay.CounterMovementPosts(true, StockPostingModes.Delta, -2m));
        Assert.False(StockCentralRelay.CounterMovementPosts(false, StockPostingModes.Delta, 0m));
        Assert.False(StockCentralRelay.CounterMovementPosts(false, StockPostingModes.Absolute, 4m));
    }

    [Fact]
    public void Counter_branch_type_falls_back_to_retail()
    {
        Assert.Equal("Retail", CentralHostRules.CounterBranchType("Retail"));
        Assert.Equal("RetailAndWarehouse", CentralHostRules.CounterBranchType(" RetailAndWarehouse "));
        Assert.Equal("Retail", CentralHostRules.CounterBranchType("Main"));
        Assert.Equal("Retail", CentralHostRules.CounterBranchType(null));
    }

    [Fact]
    public void Topology_carries_adopted_branch_and_counter_flag()
    {
        var branchId = Guid.NewGuid();
        var counter = SetupTopologyBuilder.Build(new CreateBranchRequest
        {
            OperatingMode = "CentralManagement",
            LinkToCentral = "yes",
            AdoptBranchId = branchId.ToString("D"),
            CounterDatabase = true,
        });
        Assert.Equal(branchId, counter.AdoptBranchId);
        Assert.True(counter.CounterDatabase);

        var main = SetupTopologyBuilder.Build(new CreateBranchRequest { OperatingMode = "Standalone" });
        Assert.Null(main.AdoptBranchId);
        Assert.False(main.CounterDatabase);
    }
}
