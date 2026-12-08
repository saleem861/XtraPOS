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
}
