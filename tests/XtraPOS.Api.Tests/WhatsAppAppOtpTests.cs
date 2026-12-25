using XtraPOS.Api.Customers;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>عضوية الزبون في تطبيق VELLPOS: ربط الهاتف برسالة واتساب، ثم رمز OTP بلا إنترنت (25 ديسمبر 2026).</summary>
public class WhatsAppAppOtpTests
{
    private static readonly byte[] Secret = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
    private static readonly DateTime Now = DateTimeOffset.FromUnixTimeSeconds(30_000_000L * 60 + 5).UtcDateTime;
    private static readonly string AppSecret = string.Concat(Enumerable.Repeat("ab", 32));

    [Fact]
    public void Phone_and_server_agree_on_the_same_values()
    {
        // القيم نفسها في memberOtp.test.ts.
        var key = WhatsAppAppOtp.PhoneKey(Secret, "0591111111")!;
        Assert.Equal("dCgT0msMIBfSX16WXPbOPxlalLTVWxNiqj7pInSg4PM=", Convert.ToBase64String(key));
        Assert.Equal("931454", WhatsAppAppOtp.Code(key, 30_000_000));
        Assert.Equal("VA-H4B5V3FS96LN", WhatsAppAppLinks.CodeOf(AppSecret));
    }

    [Fact]
    public void Code_finds_its_phone_within_two_minutes_of_clock_difference()
    {
        string[] phones = ["0592222222", "0591111111", "962791111111"];
        Assert.Equal(("0591111111", 30_000_000L), Assert.Single(WhatsAppAppOtp.Match(Secret, "931454", phones, Now)));
        Assert.Single(WhatsAppAppOtp.Match(Secret, "931454", phones, Now.AddMinutes(2)));
        Assert.Single(WhatsAppAppOtp.Match(Secret, "931454", phones, Now.AddMinutes(-2)));
        Assert.Empty(WhatsAppAppOtp.Match(Secret, "931454", phones, Now.AddMinutes(3)));
        Assert.Empty(WhatsAppAppOtp.Match(new byte[32], "931454", phones, Now));
    }

    [Theory]
    [InlineData("+970591111111", "0591111111")]
    [InlineData("00972591111111", "0591111111")]
    [InlineData("591111111", "0591111111")]
    [InlineData("0591111111", "0591111111")]
    [InlineData("+962791111111", "962791111111")]
    [InlineData("12", null)]
    [InlineData(null, null)]
    public void Stored_phones_have_one_shape(string? stored, string? expected)
    {
        Assert.Equal(expected, WhatsAppAppOtp.LocalPhone(stored));
        if (expected is not null) Assert.Equal(expected, WhatsAppPhoneForms.For(WhatsAppAppOtp.E164(expected)).Local);
    }

    [Fact]
    public void Typed_code_is_six_digits_in_any_script()
    {
        Assert.Equal("931454", WhatsAppAppOtp.Normalize("931 454"));
        Assert.Equal("931454", WhatsAppAppOtp.Normalize("٩٣١٤٥٤"));
        Assert.Null(WhatsAppAppOtp.Normalize("93145"));
        Assert.Null(WhatsAppAppOtp.Normalize("93145x"));
    }

    [Fact]
    public void Guard_takes_a_code_once_and_stops_guessing()
    {
        var guard = new WhatsAppOtpGuard();
        var business = Guid.NewGuid();
        Assert.True(guard.Use(business, "0591111111", 5, Now));
        Assert.False(guard.Use(business, "0591111111", 5, Now));
        Assert.True(guard.Use(business, "0591111111", 6, Now));
        var user = Guid.NewGuid();
        for (var i = 0; i < WhatsAppOtpGuard.MaxWrong; i++)
        {
            Assert.False(guard.Blocked(user, Now));
            guard.Wrong(user, Now);
        }

        Assert.True(guard.Blocked(user, Now));
        Assert.False(guard.Blocked(user, Now.AddMinutes(6)));
    }

    [Fact]
    public void Only_the_phone_holding_the_secret_receives_the_sender_number()
    {
        var codes = new WhatsAppCodeStore();
        var links = new WhatsAppAppLinks();
        var business = Guid.NewGuid();
        var started = codes.Start(business, "972500000000", Now)!;
        var message = new WhatsAppInboundMessage("+970591111111", $"كود التحقق {started.Code}\n{WhatsAppAppLinks.CodeOf(AppSecret)}");
        Assert.Null(codes.ConfirmedBusiness(message));
        Assert.True(codes.Receive(message, Now));
        Assert.Equal(business, codes.ConfirmedBusiness(message));
        Assert.Null(codes.ConfirmedBusiness(message with { From = "+970592222222" }));

        links.Remember(WhatsAppAppLinks.CodeIn(message.Text)!, new WhatsAppAppLink(business, message.From!), Now);
        Assert.Equal(new WhatsAppAppLink(business, "+970591111111"), links.Find(AppSecret, Now));
        Assert.Null(links.Find(new string('a', 64), Now));
        Assert.Null(links.Find(WhatsAppAppLinks.CodeOf(AppSecret), Now));
        Assert.Null(links.Find(AppSecret, Now.AddHours(25)));
    }
}
