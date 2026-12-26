using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using XtraPOS.Api.Data;
using XtraPOS.Api.Devices;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// الملاحظة 21 (30 نوفمبر 2026): خادم XtraPOS المركزي الذي يتصل به الموبايل «الجهاز التابع» مباشرة.
/// القواعد هنا بلا قاعدة بيانات، فتُختبر وحدها.
/// </summary>
public static class CentralHostRules
{
    public const int MaxDeviceName = 150;
    public const int PairingMinutes = 10;
    public const int FailuresBeforeBlock = 5;
    public static readonly TimeSpan BlockFor = TimeSpan.FromMinutes(5);

    /// <summary>عنوان المركز كما يُدخله المستخدم: https://host[:port] بلا مسار. يُقبل http لـ localhost فقط.</summary>
    public static string? NormalizeOrigin(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return null;
        if (string.IsNullOrWhiteSpace(uri.Host)) return null;
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return null;
        if (uri.AbsolutePath is not ("/" or "")) return null;
        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    /// <summary>اسم قاعدة المركز متغير يحدده المستخدم، لكنه معرّف SQL آمن، وليس قاعدة فرع.</summary>
    public static bool IsAcceptableDatabaseName(string? name) =>
        BranchDatabase.IsSafeIdentifier(name)
        && !string.Equals(name, BranchDatabase.Name, StringComparison.OrdinalIgnoreCase)
        && !name!.StartsWith(BranchDatabase.Name + "_", StringComparison.OrdinalIgnoreCase);

    public static bool TokenMatches(string? expected, string? supplied)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(supplied)) return false;
        var left = SHA256.HashData(Encoding.UTF8.GetBytes(expected.Trim()));
        var right = SHA256.HashData(Encoding.UTF8.GetBytes(supplied.Trim()));
        return CryptographicOperations.FixedTimeEquals(left, right);
    }

    public static string NewToken(int bytes = 24) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>اسم افتراضي للموبايل: «موبايل 7».</summary>
    public static string DefaultDeviceName(int posNumber) => $"موبايل {posNumber}";

    /// <summary>نوع فرع قاعدة الكاونتر كما في المركز، وما لا يعرفه معالج الإعداد يُعدّ «Retail».</summary>
    public static string CounterBranchType(string? centralType) =>
        (centralType ?? "").Trim() switch
        {
            "Retail" or "Warehouse" or "RetailAndWarehouse" => centralType!.Trim(),
            _ => "Retail",
        };

    public static string? NormalizeDeviceName(string? value, int posNumber)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return DefaultDeviceName(posNumber);
        return text.Length > MaxDeviceName ? null : text;
    }

    public static string NormalizePlatform(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "android" => "Android",
        "ios" => "iOS",
        "windows" => "Windows",
        _ => "Other",
    };

    /// <summary>حاسوب «فرع تابع» (لا موبايل): يُسجَّل في المنصّة حاسوباً ضمن حد الأجهزة.</summary>
    public static bool IsComputer(string platform) => platform == "Windows";

    /// <summary>
    /// مدة دخول الموظف على الموبايل (المالك 26 ديسمبر 2026: «ما بده يطلع... إلا كل أسبوع»). كانت جلسة تنتهي بإغلاق المتصفح أو بعد 12 ساعة.
    /// الحاسوب المشترك في المحل يبقى كما كان.
    /// </summary>
    public static readonly TimeSpan PhoneSignInLifetime = TimeSpan.FromDays(7);

    public static AuthenticationProperties SignInProperties(string platform, DateTimeOffset now) =>
        platform is "Android" or "iOS"
            ? new AuthenticationProperties { IsPersistent = true, IssuedUtc = now, ExpiresUtc = now + PhoneSignInLifetime, AllowRefresh = false }
            : new AuthenticationProperties();

    /// <summary>
    /// «فرع تابع»: رقم النقطة الذي اختاره المدير. null = يُعطى أول رقم متاح.
    /// الرقم لا يتكرر مع أي نقطة في سجل النقاط المركزي.
    /// </summary>
    public static string? PointNumberProblem(int? requested, IReadOnlyCollection<int> used)
    {
        if (requested is null) return null;
        if (requested <= 0) return "رقم النقطة يجب أن يكون عدداً صحيحاً موجباً.";
        return PosNumberAllocator.IsAvailable(used, requested.Value)
            ? null
            : $"رقم النقطة {requested} مستخدم. الرقم المتاح هو {PosNumberAllocator.SuggestNext(used)}.";
    }

    /// <summary>
    /// قاعدة المالك: لا يتكرر اسم في أي قائمة. الفروع المكررة على المركز (3 × Labtop) تظهر مرة واحدة،
    /// ويُختار الصف الذي أرسل آخر نسخة (الفرع الحي)، ثم الأقدم رقماً لثبات الاختيار.
    /// </summary>
    public static IReadOnlyList<HostBranch> DistinctBranches(IEnumerable<HostBranch> rows) =>
        rows
            .GroupBy(row => row.BranchName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(row => row.LastPushAt ?? DateTime.MinValue)
                .ThenBy(row => row.BranchId)
                .First())
            .OrderBy(row => row.BranchName, StringComparer.CurrentCulture)
            .ToList();
}

public sealed record HostBranch(
    Guid BranchId,
    string BranchName,
    string BranchType,
    Guid BusinessId,
    string BusinessName,
    string? BusinessDisplayName,
    DateTime? LastPushAt);

/// <summary>منع التخمين: 5 محاولات خاطئة لنفس الاسم من نفس العنوان توقفه 5 دقائق.</summary>
public sealed class CentralHostThrottle
{
    private readonly Dictionary<string, (int Failures, DateTime Since, DateTime? BlockedUntil)> entries = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public bool IsBlocked(string key, DateTime now)
    {
        lock (gate)
        {
            return entries.TryGetValue(key, out var entry) && entry.BlockedUntil is DateTime until && until > now;
        }
    }

    public void Fail(string key, DateTime now)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var entry) || now - entry.Since > CentralHostRules.BlockFor)
            {
                entry = (0, now, null);
            }

            var failures = entry.Failures + 1;
            entries[key] = failures >= CentralHostRules.FailuresBeforeBlock
                ? (0, now, now + CentralHostRules.BlockFor)
                : (failures, entry.Since, entry.BlockedUntil);
            if (entries.Count > 5000)
            {
                foreach (var stale in entries.Where(item => now - item.Value.Since > TimeSpan.FromHours(1)).Select(item => item.Key).ToList())
                {
                    entries.Remove(stale);
                }
            }
        }
    }

    public void Succeed(string key)
    {
        lock (gate)
        {
            entries.Remove(key);
        }
    }

    public static string Key(string? username, string? address) =>
        $"{(username ?? "").Trim().ToUpperInvariant()}|{address ?? ""}";
}
