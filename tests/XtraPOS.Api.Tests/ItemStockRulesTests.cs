using Xunit;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Tests;

public sealed class ItemStockRulesTests
{
    [Theory]
    [InlineData("Sale", "بيع")]
    [InlineData("Purchase", "شراء")]
    [InlineData("InventoryCount", "جرد")]
    [InlineData("InventoryReconciliation", "مطابقة مخزون")]
    [InlineData("Unknown", "Unknown")]
    public void Central_movement_codes_have_arabic_names(string code, string expected)
    {
        Assert.Equal(expected, ItemStockRules.MovementName(code));
    }

    [Fact]
    public void Own_branch_reads_the_device_database_on_a_normal_branch_device()
    {
        var own = Guid.NewGuid();
        Assert.Null(ItemStockRules.CentralStockBranch(own, null, isFollower: false));
        Assert.Null(ItemStockRules.CentralStockBranch(own, own, isFollower: false));
        Assert.Null(ItemStockRules.CentralStockBranch(own, Guid.Empty, isFollower: false));
    }

    [Fact]
    public void Other_branch_always_reads_the_central_reference()
    {
        var own = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.Equal(other, ItemStockRules.CentralStockBranch(own, other, isFollower: false));
        Assert.Equal(other, ItemStockRules.CentralStockBranch(own, other, isFollower: true));
    }

    [Fact]
    public void Follower_device_reads_its_own_branch_from_the_central_reference()
    {
        // الموبايل التابع للمخزن: قاعدته هي المركز، فكمية المخزن نفسه تُقرأ من رصيد المركز لا من BranchStockBalances الفارغ.
        var store = Guid.NewGuid();
        Assert.Equal(store, ItemStockRules.CentralStockBranch(store, null, isFollower: true));
        Assert.Equal(store, ItemStockRules.CentralStockBranch(store, store, isFollower: true));
    }
}
