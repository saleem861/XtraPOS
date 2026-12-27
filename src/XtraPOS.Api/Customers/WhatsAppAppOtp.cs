using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace XtraPOS.Api.Customers;

/// <summary>
/// رمز OTP من تطبيق VELLPOS بلا إنترنت (المالك 25 ديسمبر 2026: «ما فيه انترنت بعطيه رمز OTP بدخلو البائع»).
/// هاتف الزبون استلم مفتاحاً خاصاً برقمه عند هذه الشركة مع أول رسالة واتساب أرسلها من التطبيق، ويحسب به رمزاً من ست خانات
/// يتجدد كل دقيقة. جهاز البيع يشتق المفتاح نفسه من مفتاح الشركة المحفوظ عنده فيعرف الرقم، ولو كان المحل بلا إنترنت أيضاً.
/// المطابق في الهاتف: src/XtraPOS.Web/src/membership/memberOtp.ts.
/// </summary>
public static class WhatsAppAppOtp
{
    public const int StepSeconds = 60;
    /// <summary>فرق مقبول بين ساعة الهاتف وساعة جهاز البيع، بالدقائق، في الاتجاهين.</summary>
    public const int DriftSteps = 2;

    public static byte[]? PhoneKey(byte[]? companySecret, string phoneLocal) =>
        companySecret is { Length: >= 16 } && phoneLocal.Length > 0
            ? HMACSHA256.HashData(companySecret, Encoding.ASCII.GetBytes("wa-otp:" + phoneLocal))
            : null;

    public static long Step(DateTime utcNow) => new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds() / StepSeconds;

    public static string Code(byte[] phoneKey, long step)
    {
        var hash = HMACSHA256.HashData(phoneKey, Encoding.ASCII.GetBytes($"otp:{step}"));
        var number = ((uint)hash[0] << 24) | ((uint)hash[1] << 16) | ((uint)hash[2] << 8) | hash[3];
        // لا يبدأ بصفر: لوحة الأرقام في شاشة البيع تحذف الأصفار الأولى.
        return (100_000 + number % 900_000).ToString();
    }

    /// <summary>ما كتبه البائع: ست خانات بأرقام عادية أو عربية، وإلا null.</summary>
    public static string? Normalize(string? typed)
    {
        if (typed is null || typed.Length > 20) return null;
        var digits = new StringBuilder(6);
        foreach (var item in typed)
        {
            if (char.IsWhiteSpace(item)) continue;
            if (!char.IsDigit(item)) return null;
            digits.Append((char)('0' + (int)char.GetNumericValue(item)));
        }

        return digits.Length == 6 ? digits.ToString() : null;
    }

    /// <summary>صورة واحدة للرقم مهما كان شكله المحفوظ: 0592… للأرقام الفلسطينية بأي مقدمة، والأرقام وحدها لغيرها.</summary>
    public static string? LocalPhone(string? stored)
    {
        var digits = new string((stored ?? "").Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        if (digits.Length == 9 && digits[0] == '5') digits = "0" + digits;
        if (digits.Length is < 8 or > 15) return null;
        return digits[0] == '0' ? digits : WhatsAppPhoneForms.For(digits).Local;
    }

    public static string E164(string phoneLocal) => phoneLocal[0] == '0' ? "+970" + phoneLocal[1..] : "+" + phoneLocal;

    /// <summary>الأرقام التي يطابقها الرمز الآن، مع الدقيقة التي صدر فيها.</summary>
    public static IReadOnlyList<(string Phone, long Step)> Match(byte[] companySecret, string code, IEnumerable<string> phoneLocals, DateTime utcNow)
    {
        var now = Step(utcNow);
        var found = new List<(string, long)>();
        foreach (var phone in phoneLocals)
        {
            if (PhoneKey(companySecret, phone) is not { } key) continue;
            for (var step = now - DriftSteps; step <= now + DriftSteps; step++)
            {
                if (Code(key, step) != code) continue;
                found.Add((phone, step));
                break;
            }
        }

        return found;
    }
}

/// <summary>جهاز البيع: كل رمز يُقبل مرة واحدة، ومن أدخل رموزاً خاطئة كثيرة ينتظر.</summary>
public sealed class WhatsAppOtpGuard
{
    public const int MaxWrong = 10;
    public static readonly TimeSpan WrongWindow = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, DateTime> _used = new();
    private readonly Dictionary<Guid, List<DateTime>> _wrong = [];

    public bool Blocked(Guid userId, DateTime utcNow)
    {
        lock (_wrong)
        {
            if (!_wrong.TryGetValue(userId, out var times)) return false;
            times.RemoveAll(at => utcNow - at > WrongWindow);
            return times.Count >= MaxWrong;
        }
    }

    public void Wrong(Guid userId, DateTime utcNow)
    {
        lock (_wrong)
        {
            if (!_wrong.TryGetValue(userId, out var times)) _wrong[userId] = times = [];
            times.Add(utcNow);
        }
    }

    public bool Use(Guid businessId, string phone, long step, DateTime utcNow)
    {
        foreach (var old in _used.Where(item => utcNow - item.Value > TimeSpan.FromMinutes(15)).Select(item => item.Key).ToArray()) _used.TryRemove(old, out _);
        return _used.TryAdd($"{businessId:N}:{phone}:{step}", utcNow);
    }
}

public sealed record WhatsAppAppLink(Guid BusinessId, string PhoneE164);

/// <summary>
/// ربط التطبيق برقم صاحبه على الموقع العام. التطبيق يولّد سراً يبقى في الهاتف، ويضع بصمته (VA-…) في رسالة واتساب بجانب كود المحل.
/// الرسالة من ميتا تثبت الرقم، ومن معه السر وحده يستلم مفتاح ذلك الرقم؛ فمن رأى الرسالة أو رمز الشاشة لا يستلم شيئاً.
/// في الذاكرة يوماً واحداً: إن ضاع بإعادة تشغيل الموقع تعيده الرسالة التالية.
/// </summary>
public sealed partial class WhatsAppAppLinks
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    public const int MaxOpen = 20_000;
    public const string Prefix = "VA-";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 12;

    private readonly object _gate = new();
    private readonly Dictionary<string, (WhatsAppAppLink Link, DateTime At)> _links = new(StringComparer.Ordinal);

    /// <summary>بصمة السر كما تُكتب في الرسالة. null إن لم يكن سراً صالحاً (64 خانة ست عشرية).</summary>
    public static string? CodeOf(string? secret)
    {
        if (secret is not { Length: 64 } || !secret.All(char.IsAsciiHexDigitLower)) return null;
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(secret));
        return Prefix + string.Concat(hash.Take(CodeLength).Select(value => Alphabet[value % Alphabet.Length]));
    }

    public static string? CodeIn(string text)
    {
        var match = CodePattern().Match(text);
        return match.Success ? Prefix + match.Groups[1].Value.ToUpperInvariant() : null;
    }

    public void Remember(string code, WhatsAppAppLink link, DateTime utcNow)
    {
        lock (_gate)
        {
            if (_links.Count >= MaxOpen)
            {
                foreach (var old in _links.Where(item => utcNow - item.Value.At > Lifetime).Select(item => item.Key).ToList()) _links.Remove(old);
                if (_links.Count >= MaxOpen) return;
            }

            _links.TryAdd(code, (link, utcNow));
        }
    }

    public WhatsAppAppLink? Find(string? secret, DateTime utcNow)
    {
        if (CodeOf(secret) is not string code) return null;
        lock (_gate)
        {
            return _links.TryGetValue(code, out var entry) && utcNow - entry.At <= Lifetime ? entry.Link : null;
        }
    }

    [GeneratedRegex(@"\bVA-([A-HJ-NP-Z2-9]{12})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}

public sealed class WhatsAppAppLinkBody
{
    public string? Secret { get; set; }
}

public sealed class WhatsAppOtpBody
{
    public string? Code { get; set; }
}
