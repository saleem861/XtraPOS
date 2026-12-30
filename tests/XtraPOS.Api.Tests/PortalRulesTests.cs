using XtraPOS.Api.Data;
using XtraPOS.Api.Subscriptions;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>قواعد بوابة الاشتراك بلا قاعدة بيانات: السعر، قرار الدفع، الهاتف، التجديد والتذكير.</summary>
public sealed class PortalRulesTests
{
    internal static Plan Plan(string kind = "Standalone", int maxBranches = 1) => new(
        Guid.NewGuid(), "أساسية", "Basic", kind, 12, "ILS", 120_000, 1, 2, maxBranches, 10, 60_000, 12_000, 30_000, null, null, true, 1);

    [Fact]
    public void Price_is_computed_from_the_plan_in_minor_units()
    {
        var quote = PricingRules.Full(Plan(), PricingRules.New, 1, 5, withSetup: true, null);
        Assert.Equal(120_000 + 3 * 12_000 + 30_000, quote.TotalMinor);
        Assert.Equal(0, PricingRules.Full(Plan(), PricingRules.Renewal, 1, 2, withSetup: true, null).SetupMinor);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 11)]
    [InlineData(-5, 2)]
    public void Limits_outside_the_plan_are_refused(int branches, int devices) =>
        Assert.Equal("PLAN_LIMITS", Assert.Throws<PortalException>(() => PricingRules.Full(Plan(), PricingRules.New, branches, devices, false, null)).Code);

    [Fact]
    public void Offers_respect_dates_codes_and_kind_and_never_discount_setup()
    {
        var now = DateTime.UtcNow;
        var plan = Plan();
        Offer Make(string? code, int discount, string applies = "Any", int startDays = -1, int endDays = 1, bool active = true) =>
            new(Guid.NewGuid(), "عرض", code, null, applies, discount, now.AddDays(startDays), now.AddDays(endDays), active);
        var offers = new[] { Make(null, 1000), Make("VIP", 2500), Make(null, 9000, active: false), Make(null, 8000, startDays: -5, endDays: -1), Make(null, 7000, "Renewal") };
        Assert.Equal(1000, PricingRules.BestOffer(offers, null, plan.PlanId, "New", now)!.DiscountBasisPoints);
        var vip = PricingRules.BestOffer(offers, " vip ", plan.PlanId, "New", now)!;
        Assert.Equal(2500, vip.DiscountBasisPoints);
        Assert.Equal("OFFER_INVALID", Assert.Throws<PortalException>(() => PricingRules.BestOffer(offers, "NOPE", plan.PlanId, "New", now)).Code);
        Assert.Equal(90_000 + 30_000, PricingRules.Full(plan, "New", 1, 2, true, vip).TotalMinor);
    }

    [Fact]
    public void Upgrade_costs_only_the_remaining_days()
    {
        var quote = PricingRules.ForUpgrade(Plan(), 1, 2, 1, 4, daysLeft: 180);
        Assert.Equal(12_000, quote.TotalMinor);
        Assert.Equal(2, PricingRules.ForUpgrade(Plan() with { ExtraDeviceMinor = 361 }, 1, 2, 1, 3, 1).TotalMinor);
        Assert.Throws<PortalException>(() => PricingRules.ForUpgrade(Plan(), 1, 4, 1, 3, 100));
    }

    [Fact]
    public void Renewal_extends_from_the_end_or_from_today_when_already_ended()
    {
        var today = new DateOnly(2026, 12, 24);
        Assert.Equal(new DateOnly(2027, 12, 31), PricingRules.Extend(new DateOnly(2026, 12, 31), 12, today));
        Assert.Equal(new DateOnly(2027, 12, 24), PricingRules.Extend(new DateOnly(2026, 11, 1), 12, today));
    }

    [Theory]
    [InlineData(31, 12, null)]
    [InlineData(30, 12, 30)]
    [InlineData(8, 12, 30)]
    [InlineData(7, 12, 7)]
    [InlineData(1, 12, 1)]
    [InlineData(0, 12, 1)]
    [InlineData(-1, 12, null)]
    [InlineData(28, 1, null)]
    [InlineData(7, 1, 7)]
    public void Reminder_days(int daysLeft, int months, int? expected) =>
        Assert.Equal(expected, PricingRules.NoticeDay(daysLeft, [30, 7, 1], months));

    private static readonly ExpectedPayment Expected = new("VP-1001-AB", 120_000, "ILS", Guid.Parse("11111111-1111-4111-8111-111111111111"));
    private static readonly ProviderTransaction Good = new("77", "VP-1001-AB", "success", 120_000, "ILS", "live", "11111111-1111-4111-8111-111111111111");

    [Fact]
    public void Payment_is_accepted_only_when_everything_matches()
    {
        Assert.Equal(PaymentVerdict.Paid, PaymentRules.Decide(Expected, Good, "live").Verdict);
        Assert.Equal(PaymentVerdict.Paid, PaymentRules.Decide(Expected, Good with { Domain = null }, "live").Verdict);
        foreach (var bad in new[]
        {
            Good with { AmountMinor = 1_200 }, Good with { AmountMinor = 119_999 }, Good with { AmountMinor = null }, Good with { Currency = "USD" }, Good with { Currency = null },
            Good with { Reference = "VP-1002-AB" }, Good with { Reference = "vp-1001-ab" }, Good with { Domain = "test" }, Good with { TransactionId = null },
            Good with { OrderId = Guid.NewGuid().ToString() },
        })
        {
            Assert.Equal(PaymentVerdict.Review, PaymentRules.Decide(Expected, bad, "live").Verdict);
        }

        foreach (var status in new[] { "pending", "processing", "ongoing", "abandoned", "", null, "SUCCESSFUL?" }) Assert.Equal(PaymentVerdict.Pending, PaymentRules.Decide(Expected, Good with { Status = status }, "live").Verdict);
        foreach (var status in new[] { "failed", "expired", "reversed" }) Assert.Equal(PaymentVerdict.Failed, PaymentRules.Decide(Expected, Good with { Status = status }, "live").Verdict);
    }

    /// <summary>شكل الجواب كما أعادته api.lahza.io فعلاً بمفتاح التجربة (27 ديسمبر 2026).</summary>
    [Fact]
    public void Real_lahza_answer_is_read_correctly()
    {
        using var answer = System.Text.Json.JsonDocument.Parse("""
            {"amount":"100","channel":"card","currency":"ILS","id":"783596923270492026863889","metadata":["{\"order_id\":\"11111111-1111-4111-8111-111111111111\",\"order_number\":1001}"],"reference":"VP-1001-AB","status":"abandoned"}
            """);
        var read = LahzaPaymentProvider.Read(answer.RootElement);
        Assert.Equal(new ProviderTransaction("783596923270492026863889", "VP-1001-AB", "abandoned", 100, "ILS", null, "11111111-1111-4111-8111-111111111111"), read);
        Assert.Equal(PaymentVerdict.Pending, PaymentRules.Decide(Expected, read, "live").Verdict);
    }

    [Fact]
    public void Real_site_refuses_test_keys_and_other_provider_addresses()
    {
        var real = new SubscriptionEnvironment(true);
        Assert.False(real.AcceptsPaymentKey("sk_test_123"));
        Assert.True(real.AcceptsPaymentKey("sk_live_123"));
        Assert.False(real.AcceptsPaymentKey(" "));
        Assert.Equal("https://api.lahza.io", real.BaseUrl("http://127.0.0.1:9", "https://api.lahza.io"));
        var test = new SubscriptionEnvironment(false);
        Assert.False(test.AcceptsPaymentKey("sk_live_123"));
        Assert.Equal("http://127.0.0.1:9", test.BaseUrl("http://127.0.0.1:9/", "https://api.lahza.io"));
    }

    [Theory]
    [InlineData("0599123456", null, "+970599123456")]
    [InlineData("٠٥٩٩١٢٣٤٥٦", null, "+970599123456")]
    [InlineData("0569123456", "972", "+970569123456")]
    [InlineData("+972599123456", null, "+970599123456")]
    [InlineData("0521234567", null, "+972521234567")]
    [InlineData("00970 599-123-456", null, "+970599123456")]
    public void One_phone_has_one_identity(string input, string? country, string expected) =>
        Assert.Equal(expected, PortalPhone.Normalize(input, country, "970,972,962"));

    [Theory]
    [InlineData("123")]
    [InlineData("")]
    [InlineData("0299123456")]
    [InlineData("05991234567890")]
    public void Bad_phones_are_refused(string input) => Assert.Throws<PortalException>(() => PortalPhone.Normalize(input, null, "970,972,962"));

    [Fact]
    public void Phone_is_shown_locally() => Assert.Equal("0599 123 456", PortalPhone.Local("+970599123456"));

    [Theory]
    [InlineData("XtraPOS_Central_C0123456789AB", true)]
    [InlineData("XtraPOS_Central", true)]
    [InlineData("XtraPOS_Central_C0123456789AB]", false)]
    [InlineData("XtraPOS_Central_C0123456789ab", false)]
    [InlineData("XtraPOS_Central_C0123", false)]
    [InlineData("XtraPOS_Central_Copy", false)]
    [InlineData("master", false)]
    public void Central_database_names_stay_strict(string name, bool allowed) => Assert.Equal(allowed, CentralDatabase.IsAllowedName(name));

    [Fact]
    public void Generated_central_names_are_allowed() => Assert.True(CentralDatabase.IsAllowedName(CentralHosting.DatabaseFor(Guid.NewGuid())));

    [Fact]
    public void Every_message_exists_in_both_languages()
    {
        foreach (var code in PortalTexts.Codes)
        {
            Assert.NotEqual(PortalTexts.Of(code, "ar"), PortalTexts.Of(code, "en"));
        }

        foreach (var kind in new[] { PortalNotifier.Subscribed, PortalNotifier.Renewed, PortalNotifier.Upgraded, PortalNotifier.Expiring, PortalNotifier.PaymentFailed })
        {
            Assert.NotEqual(PortalNotifier.Text(kind, "ar", "س", "2027-01-01"), PortalNotifier.Text(kind, "en", "س", "2027-01-01"));
        }
    }
}
