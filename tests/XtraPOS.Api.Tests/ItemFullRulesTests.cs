using Xunit;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Tests;

public sealed class ItemFullRulesTests
{
    private static ItemAttributeKindView Kind(bool required, params string[] values) =>
        new("Type", "النوع", 1, required, 10, values.Select((value, index) => new ItemAttributeValueView(Guid.NewGuid(), value, null, false, index)).ToList());

    [Fact]
    public void Listed_values_resolve_to_the_list_spelling()
    {
        Assert.Equal("الضحى", ItemFullRules.Resolve(Kind(false, "الضحى"), "الضحي", null, 100));
    }

    [Fact]
    public void An_unchanged_stored_value_is_kept_even_when_it_left_the_list()
    {
        Assert.Equal("قديم", ItemFullRules.Resolve(Kind(false, "جديد"), "قديم", "قديم", 100));
        Assert.Throws<ItemEditException>(() => ItemFullRules.Resolve(Kind(false, "جديد"), "آخر", "قديم", 100));
    }

    [Fact]
    public void Required_kinds_reject_blank_values()
    {
        Assert.Throws<ItemEditException>(() => ItemFullRules.Resolve(Kind(true, "معسل"), " ", "معسل", 100));
        Assert.Null(ItemFullRules.Resolve(Kind(false, "معسل"), null, "معسل", 100));
    }

    [Theory]
    [InlineData("4521", null, null)]
    [InlineData("4521", "", null)]
    [InlineData("4521", "4521", null)]
    [InlineData("4521", " ٤٠٠ ", "400")]
    public void The_internal_unit_is_another_item_only_when_its_number_differs(string item, string? unit, string? expected)
    {
        Assert.Equal(expected, ItemFullRules.OtherUnitNumber(item, unit));
    }
}
