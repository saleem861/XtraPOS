using Xunit;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;

namespace XtraPOS.Api.Tests;

public sealed class ItemCreateRulesTests
{
    [Theory]
    [InlineData(null, "1")]
    [InlineData(0L, "1")]
    [InlineData(4520L, "4521")]
    public void Next_number_is_max_plus_one(long? max, string expected)
    {
        Assert.Equal(expected, ItemCreateRules.NextNumber(max));
    }

    [Fact]
    public void Item_number_converts_arabic_digits_and_rejects_blank()
    {
        Assert.Equal("4521", ItemCreateRules.CleanNumber(" ٤٥٢١ "));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanNumber("  "));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanNumber(new string('1', ItemCreateRules.MaxItemNumberLength + 1)));
    }

    [Fact]
    public void Name_collapses_spaces_and_must_not_be_empty()
    {
        Assert.Equal("معسل الضحى تفاحتين", ItemCreateRules.CleanName("  معسل   الضحى  تفاحتين "));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanName(null));
    }

    [Fact]
    public void Retail_price_is_required_and_prices_are_not_negative_or_duplicated()
    {
        var prices = ItemCreateRules.CleanPrices([new("Price0", 12.5m), new("Dealer", 10m)]);
        Assert.Equal(2, prices.Count);
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanPrices([new("Dealer", 10m)]));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanPrices([new("Price0", 0m)]));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanPrices([new("Price0", 5m), new("Dealer", -1m)]));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanPrices([new("Price0", 5m), new("Price0", 6m)]));
    }

    [Theory]
    [InlineData(207, true, "قاعدة المركز لم تُحدَّث بعد لإضافة الأصناف. انشر نسخة المركز أولاً ثم أعد المحاولة.")]
    [InlineData(208, false, "قاعدة هذا الجهاز لم تُحدَّث بعد لإضافة الأصناف. حدّث البرنامج ثم أعد المحاولة.")]
    [InlineData(515, true, "تعذر حفظ الصنف في قاعدة البيانات (515).")]
    public void Database_failure_explains_a_missing_migration_and_keeps_the_sql_number(int number, bool central, string expected)
    {
        Assert.Equal(expected, ItemCreateRules.DatabaseFailureMessage(number, central));
    }

    [Fact]
    public void Inventory_class_is_important_or_a_page_from_one_to_twelve()
    {
        Assert.Equal((true, (byte?)null), ItemCreateRules.CleanInventoryClass(true, 5));
        Assert.Equal((false, (byte?)7), ItemCreateRules.CleanInventoryClass(false, 7));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanInventoryClass(false, null));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanInventoryClass(false, 0));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CleanInventoryClass(false, 13));
    }

    [Fact]
    public void Units_and_cost_must_be_sane()
    {
        ItemCreateRules.CheckUnits(1m, null);
        ItemCreateRules.CheckUnits(10m, 3.5m);
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CheckUnits(0m, null));
        Assert.Throws<ItemEditException>(() => ItemCreateRules.CheckUnits(1m, -1m));
    }

    [Fact]
    public void List_values_match_with_arabic_normalization()
    {
        var values = new[]
        {
            new ItemAttributeValueView(Guid.NewGuid(), "الضحى", null, false, 10),
            new ItemAttributeValueView(Guid.NewGuid(), "عام", null, true, 20),
        };

        Assert.Equal("الضحى", ItemCreateRules.Match(values, "الضحي")?.Value);
        Assert.Null(ItemCreateRules.Match(values, "المزايا"));
        Assert.True(ItemCreateRules.ExcludeFromNameByDefault(" عام "));
        Assert.False(ItemCreateRules.ExcludeFromNameByDefault("الضحى"));
    }

    [Fact]
    public void Shared_catalog_migration_is_registered_on_central_and_branch_and_never_deletes_data()
    {
        const string resource = "XtraPOS.Api.Data.Shared.ItemCatalogDefinitions.sql";
        Assert.Equal("052_CentralItemCatalogDefinitions", CentralMigrationRunner.ItemCatalogDefinitionsMigrationId);
        Assert.Equal("063_ItemCatalogDefinitions", MigrationRunner.ItemCatalogDefinitionsMigrationId);
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream(resource);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("ItemAttributeKinds", sql);
        Assert.Contains("ItemAttributeValues", sql);
        Assert.Contains("ItemImages", sql);
        Assert.Contains("Items.Create", sql);
        Assert.DoesNotContain("DROP TABLE", sql);
        Assert.DoesNotContain("DELETE FROM", sql);
        Assert.DoesNotContain("TRUNCATE", sql);
    }

    [Theory]
    [InlineData(null, 400L)]
    [InlineData(12L, 400L)]
    [InlineData(400L, 401L)]
    [InlineData(4520L, 4521L)]
    public void Suggest_starts_at_400_then_after_the_shown_number(long? after, long expected)
    {
        Assert.Equal(expected, ItemCreateRules.NumberSearchStart(after));
    }

    [Fact]
    public void Cost_change_on_any_unit_reaches_every_linked_unit()
    {
        Guid piece = Guid.NewGuid(), box = Guid.NewGuid(), carton = Guid.NewGuid(), other = Guid.NewGuid(), otherPack = Guid.NewGuid();
        StockUnitLink[] links = [new(box, piece, 10m), new(carton, box, 5m), new(otherPack, other, 4m)];

        Dictionary<Guid, decimal> From(Guid item, decimal cost) =>
            LinkedUnitCosts.For(item, cost, links).ToDictionary(row => row.ItemId, row => row.UnitCost);

        Assert.Equal(new() { [box] = 120m, [carton] = 600m }, From(piece, 12m));
        Assert.Equal(new() { [piece] = 12m, [carton] = 600m }, From(box, 120m));
        Assert.Equal(new() { [piece] = 12m, [box] = 120m }, From(carton, 600m));
        Assert.Empty(From(Guid.NewGuid(), 5m));
    }

    [Fact]
    public void Linked_cost_does_not_carry_the_rounding_of_the_piece()
    {
        Guid piece = Guid.NewGuid(), three = Guid.NewGuid(), six = Guid.NewGuid();
        var costs = LinkedUnitCosts.For(three, 10m, [new(three, piece, 3m), new(six, piece, 6m)])
            .ToDictionary(row => row.ItemId, row => row.UnitCost);
        Assert.Equal(3.3333m, costs[piece]);
        Assert.Equal(20m, costs[six]);
    }

    [Fact]
    public void Broken_unit_links_are_left_out_without_stopping_the_rest()
    {
        Guid piece = Guid.NewGuid(), pack = Guid.NewGuid(), ambiguous = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid();
        StockUnitLink[] links = [new(pack, piece, 10m), new(ambiguous, piece, 2m), new(ambiguous, piece, 3m), new(a, b, 2m), new(b, a, 2m)];
        Assert.Equal([(pack, 50m)], LinkedUnitCosts.For(piece, 5m, links));
        Assert.Empty(LinkedUnitCosts.For(a, 5m, links));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(5, 6)]
    [InlineData(12, 1)]
    [InlineData(0, 1)]
    public void Default_inventory_page_is_the_next_one_with_wrap(int? last, int expected)
    {
        Assert.Equal(expected, ItemCreateRules.NextInventoryPage(last));
    }
}
