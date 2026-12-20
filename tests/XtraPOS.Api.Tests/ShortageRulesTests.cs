using XtraPOS.Api.Inventory;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class ShortageRulesTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    [Fact]
    public void Need_and_surplus_are_per_branch_then_balanced_before_buying()
    {
        // A: target ceil(2 × 7) = 14, has 4 → needs 10. B: target ceil(0.5 × 7) = 4, has 10 → surplus 6.
        var result = ShortageRules.Calculate([new(A, 4m, 2m), new(B, 10m, 0.5m)], 7);
        Assert.Equal(10m, result.TotalNeed);
        Assert.Equal(6m, result.TotalSurplus);
        Assert.Equal(4m, result.Required);
        Assert.Equal(6m, result.Balance);
        Assert.True(result.IsShort);
        Assert.Equal(14m, result.Branches[0].Target);
    }

    [Fact]
    public void Target_rounds_up_and_a_full_branch_is_not_short()
    {
        var result = ShortageRules.Calculate([new(A, 3m, 0.3m)], 10);
        Assert.Equal(3m, result.Branches[0].Target);
        Assert.False(result.IsShort);
    }

    [Fact]
    public void Missing_rate_or_quantity_counts_as_zero_and_is_flagged()
    {
        var result = ShortageRules.Calculate([new(A, null, 1m), new(B, 5m, null)], 3);
        Assert.True(result.MissingQuantity);
        Assert.True(result.MissingRate);
        Assert.Equal(3m, result.TotalNeed);
        Assert.Equal(5m, result.TotalSurplus);
        Assert.Equal(0m, result.Required);
        Assert.Equal(3m, result.Balance);
    }

    [Fact]
    public void A_decision_needs_an_action_and_delete_stands_alone()
    {
        Assert.Throws<InventoryException>(() => ShortageRules.ValidateDecision(new(null, null, null, false, false, null)));
        Assert.Throws<InventoryException>(() => ShortageRules.ValidateDecision(new(5m, null, null, true, false, null)));
        Assert.Throws<InventoryException>(() => ShortageRules.ValidateDecision(new(-1m, null, null, false, false, null)));
        var clean = ShortageRules.ValidateDecision(new(5m, 0m, 2m, false, false, "  ملاحظة  "));
        Assert.Equal(5m, clean.Purchase);
        Assert.Null(clean.Warehouse);
        Assert.Equal("ملاحظة", clean.Note);
        Assert.True(ShortageRules.ValidateDecision(new(null, null, null, false, true, null)).AlreadySupplied);
    }

    [Fact]
    public void Finalizing_turns_each_decision_into_follow_up_tasks()
    {
        var tasks = ShortageRules.TasksFor(new(5m, 2m, 3m, false, false, null));
        Assert.Equal(new[] { ShortageTaskTypes.Purchase, ShortageTaskTypes.Warehouse, ShortageTaskTypes.Balance }, tasks.Select(task => task.Type));
        Assert.Equal(ShortageTaskTypes.Delete, Assert.Single(ShortageRules.TasksFor(new(null, null, null, true, false, null))).Type);
        Assert.Empty(ShortageRules.TasksFor(new(null, null, null, false, true, null)));
    }

    [Fact]
    public void Purchase_with_balance_keeps_the_route_note_on_the_balance_task_only()
    {
        var both = new ShortageDecision(4m, null, 2m, false, false, "من الفرع الثاني إلى الفرع الاول");
        Assert.Equal(new[] { ShortageTaskTypes.Purchase, ShortageTaskTypes.Balance }, ShortageRules.TasksFor(both).Select(task => task.Type));
        Assert.Null(ShortageRules.TaskNote(both, ShortageTaskTypes.Purchase));
        Assert.Equal("من الفرع الثاني إلى الفرع الاول", ShortageRules.TaskNote(both, ShortageTaskTypes.Balance));
        Assert.Equal("ملاحظة", ShortageRules.TaskNote(new(4m, null, null, false, false, "ملاحظة"), ShortageTaskTypes.Purchase));
    }

    [Fact]
    public void Moving_purchase_to_the_warehouse_takes_the_oldest_tasks_first()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reduced = ShortageRules.ReducePurchases([(first, 3m), (second, 5m)], 4m);
        Assert.Equal(new[] { (first, 0m), (second, 4m) }, reduced);
        Assert.Throws<InventoryException>(() => ShortageRules.ReducePurchases([(first, 3m)], 4m));
        Assert.Throws<InventoryException>(() => ShortageRules.ReducePurchases([(first, 3m)], 0m));
    }

    [Fact]
    public void Audit_score_is_out_of_ten()
    {
        Assert.Equal(10m, ShortageRules.AuditScore([(5m, 5m), (2m, 2m)]));
        Assert.Equal(6.7m, ShortageRules.AuditScore([(5m, 5m), (2m, 2m), (1m, 0m)]));
        Assert.Equal(0m, ShortageRules.AuditScore([]));
    }

    [Fact]
    public void Supply_days_and_ranges_are_validated()
    {
        Assert.Equal(7, ShortageRules.RequireSupplyDays(7));
        Assert.Throws<InventoryException>(() => ShortageRules.RequireSupplyDays(0));
        Assert.Throws<InventoryException>(() => ShortageRules.RequireSupplyDays(366));
        var today = new DateOnly(2026, 11, 24);
        Assert.Equal((new DateOnly(2026, 11, 10), today), ShortageRules.Range(null, null, today, 15));
    }

    [Fact]
    public void Custom_is_a_count_type()
    {
        Assert.Equal(InventoryTypes.Custom, InventoryTypes.Normalize("custom"));
        Assert.Equal("جرد مخصص", InventoryTypes.Label(InventoryTypes.Custom));
        Assert.Empty(InventoryCountRules.NormalizePages(InventoryTypes.Custom, [1, 2]));
    }

    [Fact]
    public void A_substitute_goes_only_with_a_delete_request()
    {
        var delete = ShortageRules.ValidateDecision(new ShortageDecision(null, null, null, true, false, null, " 650 "));
        Assert.Equal("650", delete.Substitute);
        Assert.Throws<InventoryException>(() => ShortageRules.ValidateDecision(new ShortageDecision(5m, null, null, false, false, null, "650")));
        Assert.Null(ShortageRules.ValidateDecision(new ShortageDecision(null, null, null, true, false, null, "  ")).Substitute);
    }

    [Fact]
    public void Yes_no_audit_scores_the_share_received_and_needs_one_item_of_each_available_type()
    {
        Assert.Equal(10m, ShortageRules.AuditYesNoScore(3, 3));
        Assert.Equal(6.7m, ShortageRules.AuditYesNoScore(2, 3));
        Assert.Equal(0m, ShortageRules.AuditYesNoScore(0, 0));

        ShortageRules.RequireAuditSelection(["Purchase", "Warehouse"], ["Purchase", "Warehouse"]);
        Assert.Throws<InventoryException>(() => ShortageRules.RequireAuditSelection(["Purchase", "Purchase"], ["Purchase", "Balance"]));
        Assert.Throws<InventoryException>(() => ShortageRules.RequireAuditSelection([], ["Purchase"]));
        Assert.Throws<InventoryException>(() => ShortageRules.RequireAuditSelection(Enumerable.Repeat("Purchase", 11).ToList(), ["Purchase"]));
    }

    [Fact]
    public void Item_search_text_is_matched_literally_inside_like()
    {
        Assert.Equal("فحم", ShortageRules.EscapeLike("فحم"));
        Assert.Equal("50!%", ShortageRules.EscapeLike("50%"));
        Assert.Equal("a!_b![c!!", ShortageRules.EscapeLike("a_b[c!"));
    }

    [Fact]
    public void Summary_explains_an_empty_run_items_without_sales_are_not_short()
    {
        // Labtop (27 نوفمبر): أصناف جُردت لكنها بلا مبيعات، فهدفها صفر ولا تظهر في النواقص.
        var results = new[]
        {
            ShortageRules.Calculate([new(A, 0m, null)], 7),
            ShortageRules.Calculate([new(A, 5m, 0m)], 7),
            ShortageRules.Calculate([new(A, 20m, 1m)], 7),
            ShortageRules.Calculate([new(A, 2m, 1m)], 7),
        };
        var summary = ShortageScopeSummary.From(results);
        Assert.Equal(4, summary.ScopeItems);
        Assert.Equal(1, summary.ShortItems);
        Assert.Equal(2, summary.NoSalesItems);
        Assert.Equal(1, summary.CoveredItems);
    }

    [Fact]
    public void Custom_inventories_expire_twenty_days_after_creation()
    {
        var created = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        Assert.Equal(20, CustomInventoryExpiry.DaysLeft(created, created));
        Assert.Equal(20, CustomInventoryExpiry.DaysLeft(created, created.AddHours(5)));
        Assert.Equal(1, CustomInventoryExpiry.DaysLeft(created, created.AddDays(19).AddHours(1)));
        Assert.False(CustomInventoryExpiry.IsExpired(created, created.AddDays(20).AddSeconds(-1)));
        Assert.True(CustomInventoryExpiry.IsExpired(created, created.AddDays(20)));
        Assert.Equal(0, CustomInventoryExpiry.DaysLeft(created, created.AddDays(25)));
    }
    [Fact]
    public void ImportantQuantity_UsesBalanceWhenItChangedAfterTheCount()
    {
        // لورد ليمون 17 ديسمبر: جرد 0 مساء أمس، ثم ترحيل 8 اليوم، فالمعتمد 8 لا 0.
        var countedAt = new DateTime(2026, 12, 16, 21, 11, 47);
        var transferAt = new DateTime(2026, 12, 17, 9, 18, 21);
        Assert.Equal(8m, ShortageRules.ImportantQuantity(0m, countedAt, 8m, transferAt));

        // لا حركة بعد الجرد: كمية الجرد.
        Assert.Equal(2m, ShortageRules.ImportantQuantity(2m, countedAt, 5m, countedAt.AddHours(-3)));
        Assert.Equal(2m, ShortageRules.ImportantQuantity(2m, countedAt, 5m, countedAt));

        // رصيد غير معروف: كمية الجرد.
        Assert.Equal(2m, ShortageRules.ImportantQuantity(2m, countedAt, null, null));
        Assert.Equal(2m, ShortageRules.ImportantQuantity(2m, countedAt, 5m, null));

        // جرد بلا وقت ورصيد معروف: الرصيد.
        Assert.Equal(5m, ShortageRules.ImportantQuantity(2m, null, 5m, transferAt));
    }

    [Fact]
    public void Calculate_LordLemonCase_GivesBalanceNotPurchase()
    {
        var first = ShortageRules.ImportantQuantity(0m, new DateTime(2026, 12, 16, 21, 11, 47), 8m, new DateTime(2026, 12, 17, 9, 18, 21));
        var second = ShortageRules.ImportantQuantity(0m, new DateTime(2026, 12, 16, 17, 40, 45), 4m, new DateTime(2026, 12, 17, 9, 39, 59));
        var result = ShortageRules.Calculate([new(A, first, 0.619477m), new(B, second, 0.770161m)], 7);
        Assert.Equal(2m, result.TotalNeed);
        Assert.Equal(3m, result.TotalSurplus);
        Assert.Equal(0m, result.Required);
        Assert.Equal(2m, result.Balance);
    }
}
