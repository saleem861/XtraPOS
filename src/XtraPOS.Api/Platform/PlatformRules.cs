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

    /// <summary>رمز صادر من بوابة الاشتراك ينتهي إن لم يُستعمل (CodeExpiresAt). الرموز الأقدم بلا مدة.</summary>
    public const string UsableCodeSql = "(CodeExpiresAt IS NULL OR ActivatedAt IS NOT NULL OR CodeExpiresAt > SYSUTCDATETIME())";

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

    /// <summary>
    /// على الموقع الحقيقي: إعداد بلا رمز ترخيص مسموح فقط لفرع ينضم إلى مركز موجود لشركة قائمة.
    /// شركة جديدة (فرع مستقل، أو إنشاء مركز جديد) تحتاج رمز ترخيص. null = مسموح.
    /// </summary>
    public static string? UnlicensedSetupProblem(string? licenseCode, string? operatingMode, string? centralAction)
    {
        if (!string.IsNullOrWhiteSpace(licenseCode)) return null;
        var joinsExistingCentral = string.Equals(operatingMode?.Trim(), "CentralManagement", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(centralAction?.Trim(), "create", StringComparison.OrdinalIgnoreCase);
        return joinsExistingCentral
            ? null
            : "تسجيل شركة جديدة يحتاج رمز ترخيص VellPOS. أدخل الرمز الذي وصلك من مزوّد الخدمة، أو اختر الانضمام إلى مركز شركتك.";
    }
    /// <summary>بصمة الحاسوب: SHA-256 بصيغة hex (64 حرفاً). غير ذلك ← null.</summary>
    public static string? NormalizeFingerprint(string? value)
    {
        var text = (value ?? "").Trim().ToUpperInvariant();
        return text.Length == 64 && text.All(Uri.IsHexDigit) ? text : null;
    }

    public static string? NormalizeKind(string? value) => (value ?? "").Trim() switch
    {
        var kind when kind.Equals(KindCentral, StringComparison.OrdinalIgnoreCase) => KindCentral,
        var kind when kind.Equals(KindStandalone, StringComparison.OrdinalIgnoreCase) => KindStandalone,
        _ => null,
    };

    public static bool IsValidLimit(int value) => value is > 0 and <= MaxLimit;

    public static string WhatsAppText(string companyName, string code) =>
        $"رمز ترخيص VellPOS لشركة {companyName}: {code}\nللبدء افتح " + XtraPOS.Api.Configuration.HostedSiteOrigins.RealOrigin + " من حاسوب الشركة وأدخل الرمز.";

    // ------------------------------------------------------------------
    // المسار 2: رمز الشركة (للانضمام) ومفتاح الشركة (لحاسوبها)
    // ------------------------------------------------------------------

    /// <summary>رمز انضمام الشركة: XJ-XXXX-XXXX (8 أحرف ≈ 40 بت، مع حد للمحاولات على الموقع). يُجدَّد عند الطلب.</summary>
    public static string NewJoinCode()
    {
        Span<char> chars = stackalloc char[8];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        var text = new string(chars);
        return $"XJ-{text[..4]}-{text[4..]}";
    }

    public static string? NormalizeJoinCode(string? value)
    {
        var compact = new string((value ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (compact.StartsWith("XJ", StringComparison.Ordinal)) compact = compact[2..];
        if (compact.Length != 8 || compact.Any(ch => !Alphabet.Contains(ch))) return null;
        return $"XJ-{compact[..4]}-{compact[4..]}";
    }

    /// <summary>مفتاح سري لحاسوب الشركة (32 بايت، base64url). الموقع يحفظ بصمته فقط.</summary>
    public static string NewCompanyKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] HashSecret(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    /// <summary>
    /// هل قاعدة المركز التي يعمل عليها حاسوب الشركة هي نفسها المسجلة في الترخيص؟
    /// الخادم بلا حالة أحرف، والمنفذ قد يكون ضمن العنوان («host,port»)، وغيابه = 1433.
    /// </summary>
    public static bool SameCentral(string? licenseServer, int? licensePort, string? licenseDatabase, string? server, int? port, string? database)
    {
        var (licenseHost, licensePortValue) = SplitServer(licenseServer, licensePort);
        var (host, portValue) = SplitServer(server, port);
        return licenseHost.Length > 0
            && string.Equals(licenseHost, host, StringComparison.OrdinalIgnoreCase)
            && licensePortValue == portValue
            && string.Equals((licenseDatabase ?? "").Trim(), (database ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static (string Host, int Port) SplitServer(string? server, int? port)
    {
        var text = (server ?? "").Trim();
        var parsedPort = port;
        var comma = text.LastIndexOf(',');
        if (comma > 0 && int.TryParse(text[(comma + 1)..].Trim(), out var embedded))
        {
            parsedPort ??= embedded;
            text = text[..comma].Trim();
        }

        if (text.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) text = text[4..];
        return (text.TrimEnd('.'), parsedPort is > 0 ? parsedPort.Value : 1433);
    }

    /// <summary>إصدار اتفاقية الترخيص الحالي (eula.html). شركة جديدة لا تُعدّ بدون الموافقة عليه.</summary>
    public const string EulaVersion = "2026-12-03";

    /// <summary>
    /// شركة جديدة: الترخيص يحدد اسم الشركة ونوع الإدارة. الترخيص المركزي يحدد قاعدة المركز وحسابها
    /// (تُنشأ إن لم تكن موجودة)، فلا يُقبل ما يرسله المتصفح بدلاً منها. المستقل لا مركز له.
    /// </summary>
    public static void ApplyToSetup(XtraPOS.Api.Setup.CreateBranchRequest request, SetupLicense license)
    {
        request.BusinessName = license.CompanyName;
        request.CentralAdminUserId = null;
        if (license.Kind == KindCentral)
        {
            request.OperatingMode = "CentralManagement";
            request.CentralAction = "create";
            request.CentralLocation = XtraPOS.Api.Sync.SqlEndpointSettings.Remote;
            request.CentralServer = license.CentralServer;
            request.CentralInstance = null;
            request.CentralPort = license.CentralPort;
            request.CentralDatabaseName = license.CentralDatabase;
            request.CentralAuthentication = XtraPOS.Api.Sync.SqlEndpointSettings.SqlLogin;
            request.CentralUsername = license.CentralUser;
            request.CentralPassword = license.CentralPassword;
            request.CentralEncrypt = true;
            request.CentralTrustServerCertificate = true;
            request.LinkToCentral = "yes";
            return;
        }

        request.OperatingMode = "Standalone";
        request.CentralAction = null;
        request.CentralLocation = null;
        request.CentralServer = null;
        request.CentralInstance = null;
        request.CentralPort = null;
        request.CentralDatabaseName = null;
        request.CentralAuthentication = null;
        request.CentralUsername = null;
        request.CentralPassword = null;
        request.LinkToCentral = "no";
    }

    /// <summary>الحدود عند التفعيل: رسالة الرفض، أو null إن كانت ضمن الحد.</summary>
    public static string? LimitProblem(int branches, int devices, int maxBranches, int maxDevices) =>
        branches > maxBranches
            ? $"عدد الفروع الحالية ({branches}) أكبر من حد الترخيص ({maxBranches}). اطلب من مزوّد الخدمة رفع الحد."
            : devices > maxDevices
                ? $"عدد الأجهزة الحالية ({devices}) أكبر من حد الترخيص ({maxDevices}). اطلب من مزوّد الخدمة رفع الحد."
                : null;
}
