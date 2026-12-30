using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Purchases;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«تكلفة صنف»: قراءة البحث، والتحويل بين وحدات الصنف، ومطابقة نسخة المركز من فواتير الأجهزة المستقلة.</summary>
public sealed class PurchaseItemCostTests
{
    [Fact]
    public void Exact_number_never_searches_similar_numbers_or_names()
    {
        var search = PurchaseItemCostRules.Parse(" ١٣٠٠ ", exact: true);
        Assert.Equal("1300", search.Number);
        Assert.True(search.NumberOnly);
        Assert.Null(search.NumberLike);
    }

    [Fact]
    public void Without_exact_a_number_also_finds_similar_numbers()
    {
        var search = PurchaseItemCostRules.Parse("1300", exact: false);
        Assert.False(search.NumberOnly);
        Assert.Equal("%1300%", search.NumberLike);
    }

    [Fact]
    public void A_name_is_searched_by_all_its_words_even_with_exact()
    {
        var search = PurchaseItemCostRules.Parse("دخان  أزرق", exact: true);
        Assert.False(search.NumberOnly);
        Assert.Null(search.NumberLike);
        Assert.Equal(["دخان", "ازرق"], search.Words);
        Assert.True(PurchaseItemCostRules.Parse("  ", exact: true).IsEmpty);
    }

    [Fact]
    public void Search_text_is_not_a_pattern() => Assert.Equal(@"50\%\_\[a", PurchaseItemCostRules.Escape("50%_[a"));

    [Theory]
    [InlineData(3, 50, 10, 1, 30, 5)]     // 3 علب فيها 10 حبات = 30 حبة بتكلفة 5
    [InlineData(20, 5, 1, 10, 2, 50)]     // 20 حبة = علبتان بتكلفة 50
    [InlineData(7, 21.4286, 1, 1, 7, 21.4286)]
    [InlineData(-3, 50, 10, 1, -30, 5)]   // المرتجع يبقى سالباً
    public void Another_unit_is_converted_to_the_item_unit(double quantity, double cost, double line, double item, double expectedQuantity, double expectedCost)
    {
        var (converted, unitCost) = PurchaseItemCostRules.InItemUnit((decimal)quantity, (decimal)cost, (decimal)line, (decimal)item);
        Assert.Equal((decimal)expectedQuantity, converted);
        Assert.Equal((decimal)expectedCost, unitCost);
    }

    [Fact]
    public void Mirror_sends_new_and_changed_and_removes_unapproved()
    {
        Guid same = Guid.NewGuid(), changed = Guid.NewGuid(), added = Guid.NewGuid(), gone = Guid.NewGuid();
        var at = new DateTime(2026, 12, 30, 8, 0, 0);
        var (send, remove) = PurchaseMirror.Plan(
            new Dictionary<Guid, DateTime> { [same] = at, [changed] = at.AddMinutes(1), [added] = at },
            new Dictionary<Guid, DateTime> { [same] = at, [changed] = at, [gone] = at });
        Assert.Equal(new[] { changed, added }.Order(), send.Order());
        Assert.Equal([gone], remove);
    }

    [Fact]
    public void Mirror_migration_is_embedded_and_only_adds_tables()
    {
        using var stream = typeof(CentralMigrationRunner).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.109_CentralPurchaseMirror.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream).ReadToEnd();
        Assert.Contains(PurchaseMirror.InvoicesTable, sql);
        Assert.Contains(PurchaseMirror.LinesTable, sql);
        Assert.DoesNotContain("DROP", sql);
        Assert.DoesNotContain("ALTER TABLE", sql);
    }
}
