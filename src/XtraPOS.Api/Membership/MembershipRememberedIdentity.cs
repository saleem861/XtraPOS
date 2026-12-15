using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace XtraPOS.Api.Membership;

/// <summary>حساب Google/Apple الذي سجّل به الزبون مرة على موبايله.</summary>
public sealed record MembershipRememberedIdentity(string Provider, string Subject, string? Email, string? Display);

/// <summary>
/// كوكي مشفّر على موبايل الزبون يحفظ حسابه 400 يوم، أقصى ما تقبله المتصفحات، ويتجدد مع كل مسح (قرار المالك 15 ديسمبر 2026)، حتى يصل حسابه لشاشة البيع
/// بمجرد مسح رمز النقطة، دون أن يعيد اختيار حساب Google في كل مرة.
/// </summary>
public static class MembershipRememberCookie
{
    public const string Name = "xtrapos-member-remember";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(400);
    private const string Purpose = "XtraPOS.Membership.RememberedIdentity.v1";

    public static string Protect(IDataProtectionProvider provider, MembershipRememberedIdentity identity) =>
        provider.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(identity));

    public static MembershipRememberedIdentity? Unprotect(IDataProtectionProvider provider, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var identity = JsonSerializer.Deserialize<MembershipRememberedIdentity>(provider.CreateProtector(Purpose).Unprotect(value));
            if (identity is null || string.IsNullOrWhiteSpace(identity.Provider) || string.IsNullOrWhiteSpace(identity.Subject)) return null;
            return identity;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    public static MembershipRememberedIdentity? From(SharedCounterView? view) =>
        view is { Status: "Verified" } && !string.IsNullOrWhiteSpace(view.Subject)
            ? new MembershipRememberedIdentity(string.IsNullOrWhiteSpace(view.Provider) ? "Google" : view.Provider, view.Subject, view.Email, view.Display)
            : null;
}
