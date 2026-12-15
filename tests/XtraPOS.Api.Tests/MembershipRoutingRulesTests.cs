using System.Reflection;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Membership;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class MembershipRoutingRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    private static MembershipRoutingRule Rule(string mode = MembershipRoutingRules.ModeRequired, string membership = MembershipRoutingRules.MembershipAny, params MembershipRoutingCondition[] conditions) =>
        new("قاعدة", true, membership, mode, 90, conditions);

    // 10 فواتير بمجموع 1500 وربح 300، أولها قبل 45 يوماً وآخرها اليوم: متوسط 150، ربح 30، 5 أيام بين الفواتير.
    private static readonly CustomerRoutingFacts Busy = new(10, 1500m, 300m, Now.AddDays(-45), Now);

    [Fact]
    public void FactsAverageDaysNeedTwoInvoices()
    {
        Assert.Equal(5m, Busy.AverageDaysBetween);
        Assert.Null(new CustomerRoutingFacts(1, 50m, 5m, Now, Now).AverageDaysBetween);
    }

    [Fact]
    public void LegacyArchiveInvoicesJoinTheFacts()
    {
        // 10 فواتير VellPOS + 5 فواتير مؤرشفة بمجموع 600 وربح 90، أقدمها قبل 80 يوماً.
        var archived = new CustomerRoutingFacts(5, 600m, 90m, Now.AddDays(-80), Now.AddDays(-50));
        var all = Busy.Plus(archived);
        Assert.Equal(15, all.Count);
        Assert.Equal(2100m, all.Total);
        Assert.Equal(390m, all.Profit);
        Assert.Equal(Now.AddDays(-80), all.First);
        Assert.Equal(Now, all.Last);
        Assert.Equal(archived, CustomerRoutingFacts.Empty.Plus(archived));
        Assert.Equal(Busy, Busy.Plus(CustomerRoutingFacts.Empty));
        Assert.Equal(620m, new CustomerRoutingFacts(1, 20m, null, Now, Now).Plus(archived).Total);
    }

    [Theory]
    [InlineData(MembershipRoutingRules.AverageSale, 150, true)]
    [InlineData(MembershipRoutingRules.AverageSale, 151, false)]
    [InlineData(MembershipRoutingRules.InvoiceCount, 10, true)]
    [InlineData(MembershipRoutingRules.TotalSales, 1600, false)]
    [InlineData(MembershipRoutingRules.AverageProfit, 30, true)]
    [InlineData(MembershipRoutingRules.AverageDaysBetween, 5, true)]
    [InlineData(MembershipRoutingRules.AverageDaysBetween, 4, false)]
    public void ConditionHolds(string kind, int value, bool expected)
    {
        Assert.Equal(expected, MembershipRoutingRules.Holds(new(kind, value, true), Busy));
    }

    [Fact]
    public void NoInvoicesMatchNothingButAnEmptyRule()
    {
        Assert.False(MembershipRoutingRules.Holds(new(MembershipRoutingRules.AverageDaysBetween, 30, true), CustomerRoutingFacts.Empty));
        Assert.True(MembershipRoutingRules.Matches(Rule(), CustomerRoutingFacts.Empty));
    }

    [Fact]
    public void MustConditionsAllAndOthersAny()
    {
        var mustFail = Rule(conditions: [new(MembershipRoutingRules.AverageSale, 500, true), new(MembershipRoutingRules.InvoiceCount, 1, false)]);
        Assert.False(MembershipRoutingRules.Matches(mustFail, Busy));
        var oneOptional = Rule(conditions: [new(MembershipRoutingRules.AverageSale, 100, true), new(MembershipRoutingRules.TotalSales, 99999, false), new(MembershipRoutingRules.InvoiceCount, 5, false)]);
        Assert.True(MembershipRoutingRules.Matches(oneOptional, Busy));
        var noOptional = Rule(conditions: [new(MembershipRoutingRules.TotalSales, 99999, false), new(MembershipRoutingRules.InvoiceCount, 50, false)]);
        Assert.False(MembershipRoutingRules.Matches(noOptional, Busy));
    }

    [Fact]
    public void DecideVerifyOrEnrollByMembership()
    {
        MembershipRoutingRule[] rules = [Rule()];
        Assert.Equal(MembershipRoutingRules.ActionVerify, MembershipRoutingRules.Decide(rules, true, _ => Busy).Action);
        Assert.Equal(MembershipRoutingRules.ActionEnroll, MembershipRoutingRules.Decide(rules, false, _ => Busy).Action);
        Assert.True(MembershipRoutingRules.Decide(rules, false, _ => Busy).Required);
    }

    [Fact]
    public void MembershipFilterAndRequiredWins()
    {
        MembershipRoutingRule[] rules =
        [
            Rule(MembershipRoutingRules.ModeOptional),
            Rule(MembershipRoutingRules.ModeRequired, MembershipRoutingRules.MembershipNonMember),
        ];
        Assert.False(MembershipRoutingRules.Decide(rules, true, _ => Busy).Required);
        Assert.True(MembershipRoutingRules.Decide(rules, false, _ => Busy).Required);
        Assert.False(MembershipRoutingRules.Decide(rules, null, _ => Busy).Required);
        Assert.Equal(MembershipRoutingRules.ActionNone, MembershipRoutingRules.Decide([rules[1]], true, _ => Busy).Action);
        Assert.Equal(MembershipRoutingRules.ActionNone, MembershipRoutingRules.Decide([Rule() with { Enabled = false }], true, _ => Busy).Action);
    }

    [Fact]
    public void ValidateRejectsBadRules()
    {
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate([Rule() with { WindowDays = 3 }]));
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate([Rule() with { Mode = "x" }]));
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate([Rule(conditions: [new("Other", 1, true)])]));
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate([Rule(conditions: [new(MembershipRoutingRules.InvoiceCount, 2.5m, true)])]));
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate([Rule(conditions: [new(MembershipRoutingRules.InvoiceCount, 2, true), new(MembershipRoutingRules.InvoiceCount, 3, false)])]));
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate(Enumerable.Repeat(Rule(), 6).ToArray()));
        var clean = MembershipRoutingRules.Validate([Rule() with { Name = "  " }]);
        Assert.Equal("القاعدة 1", clean[0].Name);
    }

    [Fact]
    public void JsonRoundTrip()
    {
        MembershipRoutingRule[] rules = [Rule(conditions: [new(MembershipRoutingRules.AverageProfit, 12.5m, false)])];
        var back = MembershipRoutingRules.Deserialize(MembershipRoutingRules.Serialize(rules));
        Assert.Single(back);
        Assert.Equal(12.5m, back[0].Conditions[0].Value);
        Assert.Empty(MembershipRoutingRules.Deserialize("not json"));
    }

    [Theory]
    [InlineData("MajorCustomer", "Price1")]
    [InlineData("MajorCustomerPrice", "Price1")]
    [InlineData("Price1", "Price2")]
    [InlineData("Price2", "Price3")]
    [InlineData("Price3", "Price0")]
    [InlineData("Dealer", "MajorCustomer")]
    [InlineData("SpecialCustomerPrice", "Price0")]
    [InlineData("Price0", "Price0")]
    [InlineData("Unknown", "Price0")]
    public void StepDownLadder(string code, string lower)
    {
        Assert.Equal(lower, PricingStepDown.LowerCode(code));
    }

    [Theory]
    [InlineData("/api/customers/membership-routing", "GET")]
    [InlineData("/api/customers/membership-routing", "PUT")]
    [InlineData("/api/pos/membership-routing/6f1c1d2e-0000-0000-0000-000000000001", "GET")]
    public void PhoneAndFollowerReachCentral(string path, string method)
    {
        // خلل 15 ديسمبر 2026: المسار تحت /api/membership بقي على الموقع نفسه، فظهر «تعذر قراءة قواعد توجيه التحقق» على الهاتف.
        Assert.True(XtraPOS.Api.CentralHost.CentralFollowerRoute.RoutesToCentral(new Microsoft.AspNetCore.Http.PathString(path), method));
    }

    [Fact]
    public void MigrationIdsAndResource()
    {
        Assert.Equal("075_MembershipRoutingRules", MigrationRunner.MembershipRoutingMigrationId);
        Assert.Equal("068_CentralMembershipRoutingRules", CentralMigrationRunner.MembershipRoutingMigrationId);
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.MembershipRoutingRules.sql");
        Assert.NotNull(stream);
    }
}
