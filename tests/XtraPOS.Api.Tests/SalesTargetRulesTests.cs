using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Targets;
using Xunit;
using static XtraPOS.Api.Targets.SalesTargetRules;

namespace XtraPOS.Api.Tests;

public sealed class SalesTargetRulesTests
{
    private static readonly Guid BranchA = Guid.NewGuid();
    private static readonly Guid BranchB = Guid.NewGuid();
    private static readonly Guid Ali = Guid.NewGuid();
    private static readonly Guid Sami = Guid.NewGuid();
    private static readonly DateOnly Day = new(2026, 12, 19);
    private static readonly TimeSpan Evening = TimeSpan.FromHours(16);

    private static Target Make(string scope, string metric, decimal value, string? shift = null, Guid? user = null, string? item = null) =>
        new(Guid.NewGuid(), scope, shift, user, null, metric, null, item, null, value, Day, Day.AddDays(7));

    private static DateTime At(int hour, int day = 19) => new(2026, 12, day, hour, 0, 0);

    [Fact]
    public void Shift_target_counts_each_branch_and_shift_separately()
    {
        var target = Make(ScopeShift, "SalesTotal", 1000m, ShiftAll);
        var events = new List<TargetEvent>
        {
            new("SalesTotal", BranchA, Ali, At(10), 600m),
            new("SalesTotal", BranchA, Sami, At(11), 500m),
            new("SalesTotal", BranchA, Ali, At(17), 200m),
            new("SalesTotal", BranchB, Sami, At(9), 50m),
        };
        var rows = Evaluate([target], events, Day, Day, At(20), Evening, []);
        Assert.Equal(4, rows.Count);
        var morningA = rows.Single(row => row.BranchId == BranchA && row.Shift == ShiftMorning);
        Assert.Equal(1100m, morningA.Actual);
        Assert.True(morningA.Achieved);
        Assert.Equal(110m, morningA.Percent);
        Assert.Equal(200m, rows.Single(row => row.BranchId == BranchA && row.Shift == ShiftEvening).Actual);
        Assert.Equal(0m, rows.Single(row => row.BranchId == BranchB && row.Shift == ShiftEvening).Actual);
    }

    [Fact]
    public void Offer_target_counts_one_offer_or_all_and_a_return_comes_off()
    {
        var duo = Guid.NewGuid();
        var three = Guid.NewGuid();
        var one = Make(ScopeEmployee, "OfferCount", 4m, user: Ali) with { ItemId = duo };
        var all = Make(ScopeEmployee, "OfferCount", 4m, user: Ali);
        var events = new List<TargetEvent>
        {
            new("OfferCount", BranchA, Ali, At(10), 3m, OfferId: duo, Sales: 120m, Profit: 45m),
            new("OfferCount", BranchA, Ali, At(11), -1m, OfferId: duo, Sales: -40m, Profit: -15m),
            new("OfferCount", BranchA, Ali, At(12), 2m, OfferId: three, Sales: 20m),
            new("OfferCount", BranchA, Sami, At(12), 5m, OfferId: duo, Sales: 200m, Profit: 75m),
        };
        var rows = Evaluate([one, all], events, Day, Day, At(20), Evening, []);
        var single = rows.Single(row => row.TargetId == one.TargetId);
        Assert.Equal((2m, 80m, 30m), (single.Actual, single.Sales, single.Profit));
        var total = rows.Single(row => row.TargetId == all.TargetId);
        Assert.True(total.Achieved);
        Assert.Equal((4m, 100m), (total.Actual, total.Sales));
        // تكلفة مجهولة في عرض: لا يُعرض ربح ناقص.
        Assert.Null(total.Profit);
        Assert.Equal("عدد العروض المبيوعة", MetricLabel("OfferCount"));
    }

    [Fact]
    public void Evening_row_waits_for_the_evening_today_and_future_days_are_skipped()
    {
        var target = Make(ScopeShift, "SalesTotal", 100m, ShiftAll);
        var rows = Evaluate([target], [], Day, Day.AddDays(3), At(12), Evening, [BranchA]);
        Assert.Single(rows);
        Assert.Equal(ShiftMorning, rows[0].Shift);
    }

    [Fact]
    public void Employee_all_lists_everyone_who_worked_even_with_zero_for_the_metric()
    {
        var target = Make(ScopeEmployee, "ItemQty", 5m, item: "123");
        var events = new List<TargetEvent>
        {
            new("SalesTotal", BranchA, Ali, At(10), 10m),
            new("SalesTotal", BranchA, Sami, At(10), 10m),
            new("ItemQty", BranchA, Ali, At(10), 3m, "123"),
            new("ItemQty", BranchA, Ali, At(12), 4m, "123"),
            new("ItemQty", BranchA, Sami, At(12), 9m, "999"),
        };
        var rows = Evaluate([target], events, Day, Day, At(20), Evening, []);
        Assert.Equal(7m, rows.Single(row => row.UserId == Ali).Actual);
        Assert.Equal(0m, rows.Single(row => row.UserId == Sami).Actual);
    }

    [Fact]
    public void Employee_target_for_one_person_only_counts_that_person()
    {
        var target = Make(ScopeEmployee, "DrawerMatch", 2m, user: Sami);
        var events = new List<TargetEvent>
        {
            new("DrawerMatch", BranchA, Ali, At(10), 1m),
            new("DrawerMatch", BranchA, Sami, At(11), 1m),
        };
        var row = Assert.Single(Evaluate([target], events, Day, Day, At(20), Evening, []));
        Assert.Equal(Sami, row.UserId);
        Assert.Equal(1m, row.Actual);
        Assert.Equal(50m, row.Percent);
    }

    [Fact]
    public void Morning_target_skips_the_evening_and_dates_outside_the_target()
    {
        var target = Make(ScopeShift, "CustomerNotes", 3m, ShiftMorning) with { StartDate = Day.AddDays(1) };
        var events = new List<TargetEvent> { new("CustomerNotes", BranchA, Ali, At(9, 20), 1m) };
        var rows = Evaluate([target], events, Day, Day.AddDays(1), At(20, 20), Evening, []);
        var row = Assert.Single(rows);
        Assert.Equal(Day.AddDays(1), row.Date);
        Assert.Equal(1m, row.Actual);
    }

    [Theory]
    [InlineData("16:00", 16, 0)]
    [InlineData("15:30", 15, 30)]
    [InlineData("bad", 16, 0)]
    [InlineData("00:30", 16, 0)]
    public void Evening_start_is_normalized(string text, int hours, int minutes)
    {
        Assert.Equal(new TimeSpan(hours, minutes, 0), NormalizeEveningStart(text));
    }

    [Fact]
    public void Values_and_labels()
    {
        Assert.Null(NormalizeValue(0));
        Assert.Equal(12.35m, NormalizeValue(12.345m));
        Assert.Equal("صحة عد الجرار", MetricLabel("DrawerMatch"));
        Assert.True(IsMetric("MemberRegister"));
        Assert.False(IsMetric("Other"));
    }

    [Fact]
    public void Lead_kind_manager_sees_all_supervisor_own_branch_cashier_none()
    {
        Assert.True(SalesTargetEndpoints.LeadKind([], [("Manager", "مدير")]));
        Assert.True(SalesTargetEndpoints.LeadKind(["System.Administer"], []));
        Assert.False(SalesTargetEndpoints.LeadKind([], [("Supervisor", "مشرف")]));
        Assert.Null(SalesTargetEndpoints.LeadKind(["POS.Sell"], [("Cashier", "بائع")]));
    }

    [Fact]
    public void Follower_points_reach_central_for_targets_and_feedback()
    {
        Assert.True(XtraPOS.Api.CentralHost.CentralFollowerRoute.IsSalePath("/api/seller-targets/progress"));
        Assert.True(XtraPOS.Api.CentralHost.CentralFollowerRoute.IsSalePath("/api/customer-feedback"));
        Assert.False(XtraPOS.Api.CentralHost.CentralFollowerRoute.IsUnavailablePath("/api/customer-feedback", "POST"));
    }

    [Fact]
    public void Migration_is_registered_and_embedded()
    {
        Assert.Equal("088_CentralSalesTargets", CentralMigrationRunner.SalesTargetsMigrationId);
        using var stream = typeof(SalesTargetRules).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.088_CentralSalesTargets.sql");
        Assert.NotNull(stream);
    }
}
