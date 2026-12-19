using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Inventory;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class ReorderRulesTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly DateOnly Start = new(2026, 10, 20);

    private static List<ReorderDay> Days(params (decimal Sold, bool? InStock)[] days) =>
        days.Select((day, index) => new ReorderDay(Start.AddDays(index), day.Sold, day.InStock)).ToList();

    [Fact]
    public void Demand_is_divided_by_in_stock_days_only()
    {
        // 10 أيام: 5 متوفر باع 2 يومياً، و5 مقطوع (رصيد صفر). المتوسط 2 لا 1.
        var days = Days(Enumerable.Range(0, 10).Select(i => i < 5 ? (2m, (bool?)true) : (0m, (bool?)false)).ToArray());
        var figures = ReorderRules.Branch(days);
        Assert.Equal(5, figures.InStockDays);
        Assert.Equal(2m, figures.DailyDemand);
        Assert.Equal(0m, figures.SalesStdDev);
        Assert.Equal(0m, figures.SafetyStock);
        Assert.Equal(2m, figures.ReorderPoint);
    }

    [Fact]
    public void Legacy_long_silent_streak_counts_as_out_of_stock_but_short_gaps_do_not()
    {
        // يبيع يوماً ويغيب يوماً (فجوة قصيرة = متوفر)، ثم 20 يوماً بلا بيع = انقطاع.
        var pattern = new List<(decimal, bool?)>();
        for (var i = 0; i < 20; i++) pattern.Add((i % 2 == 1 ? 4m : 0m, null));
        for (var i = 0; i < 20; i++) pattern.Add((0m, null));
        var inStock = ReorderRules.ResolveInStock(Days(pattern.ToArray()));
        Assert.All(inStock.Take(20), Assert.True);
        Assert.All(inStock.Skip(20), Assert.False);
        var figures = ReorderRules.Branch(Days(pattern.ToArray()));
        Assert.Equal(20, figures.InStockDays);
        Assert.Equal(2m, figures.DailyDemand);
    }

    [Fact]
    public void Archive_days_without_any_sale_are_left_out_instead_of_diluting_new_sales()
    {
        var pattern = new List<(decimal, bool?)>();
        for (var i = 0; i < 52; i++) pattern.Add((0m, null));
        for (var i = 0; i < 8; i++) pattern.Add((3m, true));
        var figures = ReorderRules.Branch(Days(pattern.ToArray()));
        Assert.Equal(8, figures.InStockDays);
        Assert.Equal(3m, figures.DailyDemand);
    }

    [Fact]
    public void Wholesale_spike_is_capped_at_three_times_the_median()
    {
        var days = Days([(10m, true), (10m, true), (12m, true), (8m, true), (10m, true), (200m, true)]);
        var figures = ReorderRules.Branch(days);
        Assert.Equal(1, figures.CappedDays);
        Assert.Equal(30m, figures.MaxDailySold);
        Assert.Equal(250m, figures.SoldQuantity);
        Assert.Equal(Math.Round(80m / 6m, 6), figures.DailyDemand);
    }

    [Fact]
    public void Safety_stock_is_service_factor_times_deviation_times_root_lead_time()
    {
        Assert.Equal(6.6m, ReorderRules.Safety(2m, 4m));
        var totals = ReorderRules.Totals([(2m, 3m), (1m, 4m)], 4m);
        Assert.Equal(3m, totals.DailyDemand);
        Assert.Equal(5m, totals.SalesStdDev);
        Assert.Equal(16.5m, totals.SafetyStock);
        Assert.Equal(28.5m, totals.ReorderPoint);
    }

    [Fact]
    public void Lead_time_comes_from_item_deliveries_then_supplier_then_default()
    {
        var item = ReorderRules.AutoLeadTime([new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 11), new DateOnly(2026, 11, 21)], null);
        Assert.Equal((10m, ReorderLeadSources.Item, 3), (item.Days, item.Source, item.Deliveries));
        var supplier = ReorderRules.AutoLeadTime([new DateOnly(2026, 11, 1)], [new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 4), new DateOnly(2026, 11, 4), new DateOnly(2026, 11, 7)]);
        Assert.Equal((3m, ReorderLeadSources.Supplier), (supplier.Days, supplier.Source));
        var fallback = ReorderRules.AutoLeadTime([], null);
        Assert.Equal((7m, ReorderLeadSources.Default), (fallback.Days, fallback.Source));
        Assert.Equal(5m, ReorderRules.EffectiveLeadTime(5m, 10m));
        Assert.Throws<InventoryException>(() => ReorderRules.RequireManualLeadTime(0m));
    }

    [Fact]
    public void Shortage_with_reorder_adds_branch_safety_and_subtracts_on_order()
    {
        // فرع A: سرعة 2، انحراف 1 → أمان 1.65؛ هدف = سقف(2×7+1.65) = 16، رصيد 4 → احتياج 12.
        // فرع B: سرعة 1، انحراف 0، رصيد 10 → هدف 7، فائض 3.
        // المجموع: سرعة 3، أمان = 1.65 × 1 × √4 = 3.3؛ سقف(21+3.3)=25 − رصيد 14 − في الطريق 5 = 6.
        var result = ShortageRules.Calculate([new(A, 4m, 2m, 1m), new(B, 10m, 1m, 0m)], 7, new ShortageItemReorder(4m, 5m));
        Assert.Equal(16m, result.Branches[0].Target);
        Assert.Equal(1.65m, result.Branches[0].SafetyStock);
        Assert.Equal(12m, result.TotalNeed);
        Assert.Equal(3m, result.TotalSurplus);
        Assert.Equal(3m, result.Balance);
        Assert.Equal(6m, result.Required);
        Assert.Equal(3.3m, result.SafetyStock);
        Assert.Equal(5m, result.OnOrder);
        Assert.Equal(15.3m, result.ReorderPoint);
        Assert.True(result.IsShort);
    }

    [Fact]
    public void On_order_covering_everything_leaves_only_balance()
    {
        var result = ShortageRules.Calculate([new(A, 0m, 1m, 0m), new(B, 20m, 0m, 0m)], 7, new ShortageItemReorder(1m, 100m));
        Assert.Equal(0m, result.Required);
        Assert.Equal(7m, result.Balance);
        Assert.True(result.IsShort);
    }

    [Fact]
    public void Migration_is_registered_as_embedded_central_resource()
    {
        Assert.Equal("084_CentralReorderStats", CentralMigrationRunner.ReorderStatsMigrationId);
        using var stream = typeof(ReorderRules).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.084_CentralReorderStats.sql");
        Assert.NotNull(stream);
    }
}
