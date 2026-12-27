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

    [Fact]
    public void StepDownLevelsAreOneOrTwo()
    {
        // «متابعة البيع» برقم واتساب غير مسجل تنزل درجتين، ورفض التحقق درجة.
        Assert.Equal([1, 1, 2, 2], new[] { 0, 1, 2, 5 }.Select(PricingStepDown.Levels));
        Assert.Equal("Price2", PricingStepDown.LowerCode(PricingStepDown.LowerCode("MajorCustomer")));
    }

    [Theory]
    [InlineData("/api/customers/membership-routing", "GET")]
    [InlineData("/api/customers/membership-routing", "PUT")]
    [InlineData("/api/customers/membership-routing/preview", "POST")]
    [InlineData("/api/customers/membership-routing/events", "POST")]
    [InlineData("/api/customers/membership-routing/events", "GET")]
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

    [Fact]
    public void CustomerTypeMatchesTheChosenPriceCodes()
    {
        var gold = new MembershipRoutingCondition(MembershipRoutingRules.CustomerType, 0, true, ["Price1", "DealerPrice"]);
        Assert.True(MembershipRoutingRules.Holds(gold, CustomerRoutingFacts.Empty, "Price1"));
        Assert.True(MembershipRoutingRules.Holds(gold, Busy, "Dealer"));
        Assert.False(MembershipRoutingRules.Holds(gold, Busy, "Price2"));
        Assert.False(MembershipRoutingRules.Holds(gold, Busy, null));

        // نوع الزبون ضروري + متوسط الفاتورة غير ضروري.
        var rule = Rule(conditions: [gold, new(MembershipRoutingRules.AverageSale, 100, false)]);
        Assert.True(MembershipRoutingRules.Matches(rule, Busy, "Price1"));
        Assert.False(MembershipRoutingRules.Matches(rule, Busy, "Price3"));
        Assert.False(MembershipRoutingRules.Matches(rule, CustomerRoutingFacts.Empty, "Price1"));

        // نوع الزبون غير ضروري: يكفي هو أو خاصية أخرى.
        var either = Rule(conditions: [gold with { Must = false }, new(MembershipRoutingRules.TotalSales, 99999, false)]);
        Assert.True(MembershipRoutingRules.Matches(either, CustomerRoutingFacts.Empty, "Dealer"));
        Assert.False(MembershipRoutingRules.Matches(either, Busy, "Price0"));
        Assert.Equal(MembershipRoutingRules.ActionVerify, MembershipRoutingRules.Decide([either], true, _ => Busy, "Price1").Action);
    }

    [Fact]
    public void CustomerTypeNeedsAtLeastOneType()
    {
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate([Rule(conditions: [new(MembershipRoutingRules.CustomerType, 0, true, [])])]));
        var clean = MembershipRoutingRules.Validate([Rule(conditions: [new(MembershipRoutingRules.CustomerType, 5, true, [" Price1 ", "price1", "Dealer"]), new(MembershipRoutingRules.AverageSale, 10, true, ["x"])])]);
        Assert.Equal(["Price1", "Dealer"], clean[0].Conditions[0].Types);
        Assert.Equal(0m, clean[0].Conditions[0].Value);
        Assert.Null(clean[0].Conditions[1].Types);
        var json = MembershipRoutingRules.Serialize(clean);
        Assert.Equal(clean[0].Conditions[0].Types, MembershipRoutingRules.Deserialize(json)[0].Conditions[0].Types);
    }

    [Fact]
    public void RuleWorksOnlyInsideItsPeriod()
    {
        var rule = Rule() with { ActiveFrom = new DateOnly(2026, 12, 15), ActiveTo = new DateOnly(2027, 1, 31) };
        Assert.False(MembershipRoutingRules.IsActiveOn(rule, new DateOnly(2026, 12, 14)));
        Assert.True(MembershipRoutingRules.IsActiveOn(rule, new DateOnly(2026, 12, 15)));
        Assert.True(MembershipRoutingRules.IsActiveOn(rule, new DateOnly(2027, 1, 31)));
        Assert.False(MembershipRoutingRules.IsActiveOn(rule, new DateOnly(2027, 2, 1)));
        Assert.True(MembershipRoutingRules.IsActiveOn(Rule() with { ActiveTo = new DateOnly(2027, 1, 31) }, new DateOnly(2020, 1, 1)));
        Assert.False(MembershipRoutingRules.IsActiveOn(rule with { Enabled = false }, new DateOnly(2026, 12, 20)));
        Assert.Equal(MembershipRoutingRules.ActionNone, MembershipRoutingRules.Decide([rule], true, _ => Busy, null, new DateOnly(2027, 2, 1)).Action);
        Assert.Equal(MembershipRoutingRules.ActionVerify, MembershipRoutingRules.Decide([rule], true, _ => Busy, null, new DateOnly(2027, 1, 1)).Action);
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.Validate([rule with { ActiveTo = new DateOnly(2026, 12, 1) }]));
        var round = MembershipRoutingRules.Deserialize(MembershipRoutingRules.Serialize([rule]))[0];
        Assert.Equal(rule.ActiveFrom, round.ActiveFrom);
        Assert.Equal(rule.ActiveTo, round.ActiveTo);
        Assert.Contains("\"activeTo\":\"2027-01-31\"", MembershipRoutingRules.Serialize([rule]));
    }

    [Fact]
    public void DocumentKeepsExclusionsAndReadsTheFirstFormat()
    {
        var id = Guid.NewGuid();
        var json = MembershipRoutingRules.SerializeDocument([Rule()], MembershipRoutingRules.ValidateExcluded([id, id, Guid.Empty]));
        var document = MembershipRoutingRules.DeserializeDocument(json);
        Assert.Single(document.Rules!);
        Assert.Equal([id], document.Excluded);
        var old = MembershipRoutingRules.DeserializeDocument(MembershipRoutingRules.Serialize([Rule(), Rule()]));
        Assert.Equal(2, old.Rules!.Length);
        Assert.Empty(old.Excluded!);
        Assert.Empty(MembershipRoutingRules.DeserializeDocument("not json").Rules!);
        Assert.Throws<MembershipRoutingException>(() => MembershipRoutingRules.ValidateExcluded(Enumerable.Range(0, MembershipRoutingRules.MaxExcluded + 1).Select(_ => Guid.NewGuid())));
    }

    [Fact]
    public void OnlyRulesWithoutPurchaseMustsReachCustomersWithoutInvoices()
    {
        var type = new MembershipRoutingCondition(MembershipRoutingRules.CustomerType, 0, true, ["Price1"]);
        Assert.True(MembershipRoutingRules.CanMatchWithoutInvoices(Rule()));
        Assert.True(MembershipRoutingRules.CanMatchWithoutInvoices(Rule(conditions: [type])));
        Assert.False(MembershipRoutingRules.CanMatchWithoutInvoices(Rule(conditions: [type, new(MembershipRoutingRules.AverageSale, 1, true)])));
        Assert.False(MembershipRoutingRules.CanMatchWithoutInvoices(Rule(conditions: [new(MembershipRoutingRules.AverageSale, 1, false)])));
        Assert.True(MembershipRoutingRules.CanMatchWithoutInvoices(Rule(conditions: [type with { Must = false }, new(MembershipRoutingRules.AverageSale, 1, false)])));
    }

    [Fact]
    public void WhenNoRuleAppliesTheMembershipStateIsStillReported()
    {
        // زر «ربط الحساب» في البيع يعتمد على hasMembership حتى لو لم تنطبق أي قاعدة على الزبون.
        var memberOnly = Rule(membership: MembershipRoutingRules.MembershipMember);
        var unlinked = MembershipRoutingRules.Decide([memberOnly], false, _ => Busy);
        Assert.Equal(MembershipRoutingRules.ActionNone, unlinked.Action);
        Assert.Equal(false, unlinked.HasMembership);
        Assert.Equal(false, MembershipRoutingRules.WithAllMembers(unlinked, false, true).HasMembership);
        Assert.Equal(true, MembershipRoutingRules.Decide([Rule() with { Enabled = false }], true, _ => Busy).HasMembership);
        Assert.Null(MembershipRoutingRules.Decide([memberOnly], null, _ => Busy).HasMembership);
    }

    [Fact]
    public void EveryRegisteredMemberMustScanWhenTheOptionIsOn()
    {
        var none = MembershipRoutingDecision.None;
        var forced = MembershipRoutingRules.WithAllMembers(none, true, true);
        Assert.Equal(MembershipRoutingRules.ActionVerify, forced.Action);
        Assert.True(forced.Required);
        Assert.Equal(MembershipRoutingRules.AllMembersRuleName, forced.RuleName);
        Assert.Equal(none, MembershipRoutingRules.WithAllMembers(none, false, true));
        Assert.Equal(none, MembershipRoutingRules.WithAllMembers(none, null, true));
        Assert.Equal(none, MembershipRoutingRules.WithAllMembers(none, true, false));
        var optional = new MembershipRoutingDecision(MembershipRoutingRules.ActionVerify, false, "قاعدة", true);
        Assert.True(MembershipRoutingRules.WithAllMembers(optional, true, true).Required);
        Assert.Equal("قاعدة", MembershipRoutingRules.WithAllMembers(optional, true, true).RuleName);

        Assert.Null(MembershipRoutingRules.DeserializeDocument(MembershipRoutingRules.Serialize([Rule()])).AllMembers);
        Assert.False(MembershipRoutingRules.DeserializeDocument(MembershipRoutingRules.SerializeDocument([], [], false)).AllMembers);
        Assert.True(MembershipRoutingRules.DeserializeDocument(MembershipRoutingRules.SerializeDocument([], [])).AllMembers);
    }

    [Fact]
    public void RoutingLogMigrationIsRegisteredOnBranchAndCentral()
    {
        Assert.Equal("077_MembershipRoutingEvents", MigrationRunner.MembershipRoutingEventsMigrationId);
        Assert.Equal("071_CentralMembershipRoutingEvents", CentralMigrationRunner.MembershipRoutingEventsMigrationId);
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.MembershipRoutingEvents.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("IF OBJECT_ID(N'dbo.MembershipRoutingEvents', N'U') IS NULL", sql);
        foreach (var outcome in MembershipRoutingEventLog.Outcomes) Assert.Contains($"N'{outcome}'", sql);
    }

    [Fact]
    public void ContinuingTheSaleWithTheDiscountIsOnUnlessTheManagerTurnsItOff()
    {
        // «التقيد بالتحقق» (19 ديسمبر 2026): وثيقة قديمة بلا الحقل = متابعة البيع بالخصم مفعّلة.
        Assert.Null(MembershipRoutingRules.DeserializeDocument(MembershipRoutingRules.Serialize([Rule()])).ContinueWithDiscount);
        Assert.True(MembershipRoutingRules.DeserializeDocument(MembershipRoutingRules.SerializeDocument([], [])).ContinueWithDiscount ?? true);
        var off = MembershipRoutingRules.DeserializeDocument(MembershipRoutingRules.SerializeDocument([Rule()], [], true, false));
        Assert.False(off.ContinueWithDiscount);
        Assert.True(off.AllMembers);
        Assert.Single(off.Rules!);
    }
}
