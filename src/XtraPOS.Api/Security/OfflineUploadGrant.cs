using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using XtraPOS.Api.CentralHost;

namespace XtraPOS.Api.Security;

/// <summary>
/// «رفع المحفوظ في الخلفية» (21 ديسمبر 2026): الجهاز التابع يرسل ما حُفظ دون اتصال (فواتير، زبائن، تخطي عضوية،
/// تأكيد استلام، تحويل مثبّت) حتى وشاشة البرنامج مغلقة، من عامل الخدمة في المتصفح، حيث لا كوكي دخول غالباً
/// (دخل الموظف دون اتصال، أو أُغلق المتصفح فذهب الكوكي).
/// لذلك يأخذ الجهاز، كلما دخل موظف وهو متصل، «إذن رفع» موقّعاً من الخادم لهذا الجهاز وهذا الموظف، صالحاً 7 أيام
/// (مدة الدخول دون اتصال نفسها). الإذن وحده لا يكفي: رأسا الجهاز (رقمه ورمزه) يُفحصان كالمعتاد، والموظف يجب أن يبقى
/// فعالاً وله صلاحية الفرع، ولا يُقبل الإذن إلا لطرق الرفع هذه بالضبط.
/// </summary>
public static partial class OfflineUploadGrant
{
    public const string Header = "X-Offline-Upload-Grant";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private const string Purpose = "XtraPOS.OfflineUploadGrant.v1";

    public sealed record Grant(string Token, DateTimeOffset ExpiresAt);

    public static Grant Issue(IDataProtectionProvider provider, Guid userId, Guid deviceId, DateTimeOffset now)
    {
        var expires = now.Add(Lifetime);
        var token = Protector(provider).Protect($"{userId:N}|{deviceId:N}", expires);
        return new Grant(token, expires);
    }

    /// <summary>الموظف الذي يحمل الإذن، أو null إن كان مزوراً أو منتهياً أو لجهاز آخر.</summary>
    public static Guid? Read(IDataProtectionProvider provider, string? token, Guid deviceId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        string plain;
        DateTimeOffset expires;
        try
        {
            plain = Protector(provider).Unprotect(token, out expires);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }

        if (expires <= now) return null;
        var parts = plain.Split('|');
        if (parts.Length != 2
            || !Guid.TryParseExact(parts[0], "N", out var userId)
            || !Guid.TryParseExact(parts[1], "N", out var grantedDevice)
            || grantedDevice != deviceId)
        {
            return null;
        }

        return userId;
    }

    /// <summary>طرق الرفع التي يقبل فيها الإذن بدل الكوكي: POST فقط، وهذه المسارات بالضبط.</summary>
    public static bool IsUploadPath(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method)) return false;
        var path = request.Path.Value ?? string.Empty;
        return path.Equals("/api/pos/checkout", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/customers", StringComparison.OrdinalIgnoreCase)
            || MembershipExceptionPath().IsMatch(path)
            || TransferReceivePath().IsMatch(path)
            || TransferOfflineSendPath().IsMatch(path);
    }

    /// <summary>
    /// بعد قراءة الكوكي: طلب رفع من جهاز تابع بلا دخول صالح، ومعه إذن صحيح لهذا الجهاز ⇒ يُعامل كأن الموظف داخل.
    /// باقي الفحوص (رمز الجهاز، الموظف فعال، صلاحية الفرع والبيع) تجري كما هي في كل طريقة.
    /// </summary>
    public static void Apply(HttpContext http, IDataProtectionProvider provider, DateTimeOffset now)
    {
        if (http.User.Identity?.IsAuthenticated == true) return;
        var request = http.Request;
        if (!string.Equals(request.Headers[CentralHostIdentity.FollowerHeader], CentralHostIdentity.FollowerValue, StringComparison.Ordinal)) return;
        if (!IsUploadPath(request)) return;
        if (!Guid.TryParse(request.Headers["X-Device-Id"], out var deviceId)) return;
        var userId = Read(provider, request.Headers[Header].ToString(), deviceId, now);
        if (userId is null) return;
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(AuthClaimTypes.UserId, userId.Value.ToString()),
                new Claim(AuthClaimTypes.Username, string.Empty),
                new Claim(AuthClaimTypes.DeviceId, deviceId.ToString()),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme));
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    [GeneratedRegex(@"^/api/customers/[0-9a-fA-F-]{36}/membership/exception$")]
    private static partial Regex MembershipExceptionPath();

    [GeneratedRegex(@"^/api/transfers/[0-9a-fA-F-]{36}/receive$")]
    private static partial Regex TransferReceivePath();

    [GeneratedRegex(@"^/api/transfers/[0-9a-fA-F-]{36}/offline-send$")]
    private static partial Regex TransferOfflineSendPath();
}
