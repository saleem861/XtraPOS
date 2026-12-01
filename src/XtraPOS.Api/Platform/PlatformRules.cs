using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace XtraPOS.Api.Platform;

/// <summary>قواعد المنصّة بلا قاعدة بيانات، فتُختبر وحدها.</summary>
public static partial class PlatformRules
{
    public const string KindCentral = "Central";
    public const string KindStandalone = "Standalone";

    public const string StatusUnused = "Unused";
    public const string StatusActive = "Active";
    public const string StatusSuspended = "Suspended";
    public const string StatusExpired = "Expired";

    public const int MaxLimit = 10000;

    // بلا أحرف تلتبس عند القراءة (0/O، 1/I/L).
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,127}$")]
    private static partial Regex SafeName();

    public static bool IsSafeDatabaseName(string? name) => !string.IsNullOrWhiteSpace(name) && SafeName().IsMatch(name);

    /// <summary>رمز ترخيص للاستعمال مرة واحدة: XL-XXXX-XXXX-XX (10 أحرف عشوائية ≈ 50 بت).</summary>
    public static string NewLicenseCode()
    {
        Span<char> chars = stackalloc char[10];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        var text = new string(chars);
        return $"XL-{text[..4]}-{text[4..8]}-{text[8..]}";
    }

    /// <summary>يقبل الرمز بأي حالة أحرف ومع مسافات أو بدون شرطات.</summary>
    public static string? NormalizeLicenseCode(string? value)
    {
        var compact = new string((value ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (compact.StartsWith("XL", StringComparison.Ordinal)) compact = compact[2..];
        if (compact.Length != 10 || compact.Any(ch => !Alphabet.Contains(ch))) return null;
        return $"XL-{compact[..4]}-{compact[4..8]}-{compact[8..]}";
    }

    public static byte[] HashCode(string normalizedCode) => SHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode));

    /// <summary>آخر حرفين للتعرّف على الترخيص في القائمة دون كشف الرمز.</summary>
    public static string Hint(string normalizedCode) => "…" + normalizedCode[^2..];

    public static string StatusOf(DateTime? activatedAt, DateTime? suspendedAt, DateOnly? expiresAt, DateOnly today) =>
        suspendedAt is not null ? StatusSuspended
        : expiresAt is DateOnly expires && expires < today ? StatusExpired
        : activatedAt is null ? StatusUnused
        : StatusActive;

    public static string? NormalizeKind(string? value) => (value ?? "").Trim() switch
    {
        var kind when kind.Equals(KindCentral, StringComparison.OrdinalIgnoreCase) => KindCentral,
        var kind when kind.Equals(KindStandalone, StringComparison.OrdinalIgnoreCase) => KindStandalone,
        _ => null,
    };

    public static bool IsValidLimit(int value) => value is > 0 and <= MaxLimit;

    public static string WhatsAppText(string companyName, string code) =>
        $"رمز ترخيص XtraPOS لشركة {companyName}: {code}\nللبدء افتح https://app.xtrapos.uk من حاسوب الشركة وأدخل الرمز.";
}
