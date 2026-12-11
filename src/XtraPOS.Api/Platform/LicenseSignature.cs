using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace XtraPOS.Api.Platform;

/// <summary>حالة ترخيص موقّعة من الموقع: النص (JSON بـ base64url) وتوقيع ECDSA P-256 عليه.</summary>
public sealed record SignedLicenseStatus(string Payload, string Signature);

/// <summary>
/// ما يوقّعه الموقع لجهاز بعينه: الشركة، الجهاز، بصمته، الحالة، الانتهاء، ووقت الإصدار.
/// الحاسوب لا يثق بأي حالة غير موقّعة، فلا يمكن تزوير «ترخيص سليم» بتعديل ملف.
/// </summary>
public sealed record LicenseStatusClaims(
    Guid CompanyId,
    Guid DeviceId,
    string Fingerprint,
    string Status,
    DateOnly? ExpiresAt,
    DateTime IssuedAt);

public static class LicenseSignature
{
    /// <summary>
    /// المفتاح العام المضمّن في البرنامج. المفتاح الخاص المقابل على خادم الموقع فقط (Platform:LicenseSigningKeyPath).
    /// فارغ = لم يُجهَّز التوقيع بعد. أُنشئ على السيرفر في 11 ديسمبر 2026 (app-site.sh license-key)، ولا يُستبدل أبداً.
    /// </summary>
    public const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEsOFa/wGQGu8WUm4ThFT5nwHwi1Du
        wPTY9b1J2iitDjNn55d43TqyU9o/YQUNKx06lv/FzGiVcFbCBVAiBwfOgQ==
        -----END PUBLIC KEY-----
        """;

    /// <summary>
    /// المرحلة الأولى (false): الأجهزة تطلب حالتها الموقّعة وتُسجَّل على الموقع وتُربط بصمتها، لكن البوابة تبقى على قواعد
    /// الخطوة (أ)، فلا يتوقف أي فرع. بعد التأكد من صفحة البائع أن كل النقاط الحية مسجّلة وتتصل، تصبح true في PR منفصل.
    /// </summary>
    public const bool EnforceSigned = false;

    public const string DeviceStopped = "DeviceStopped";
    public const string DeviceMismatch = "DeviceMismatch";
    public const string DeviceUnknown = "DeviceUnknown";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static SignedLicenseStatus Sign(LicenseStatusClaims claims, ECDsa key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(claims, Json);
        var signature = key.SignData(payload, HashAlgorithmName.SHA256);
        return new SignedLicenseStatus(Base64Url(payload), Base64Url(signature));
    }

    /// <summary>الحالة الموقّعة إن صحّ التوقيع بالمفتاح العام، وإلا null.</summary>
    public static LicenseStatusClaims? Verify(SignedLicenseStatus? signed, string publicKeyPem)
    {
        if (signed is null || string.IsNullOrWhiteSpace(publicKeyPem)) return null;
        try
        {
            var payload = FromBase64Url(signed.Payload);
            var signature = FromBase64Url(signed.Signature);
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            if (!key.VerifyData(payload, signature, HashAlgorithmName.SHA256)) return null;
            return JsonSerializer.Deserialize<LicenseStatusClaims>(payload, Json);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(text.PadRight(text.Length + (4 - text.Length % 4) % 4, '='));
    }
}

/// <summary>على الموقع: يوقّع حالة الترخيص بالمفتاح الخاص (ملف PEM خارج المستودع). بلا مفتاح لا توقيع.</summary>
public sealed class LicenseSigner : IDisposable
{
    private readonly ECDsa? _key;

    public LicenseSigner(IOptions<PlatformOptions> options, ILogger<LicenseSigner> logger)
    {
        var path = options.Value.LicenseSigningKeyPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(path));
            _key = key;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            logger.LogError(exception, "License signing key could not be read from {Path}.", path);
        }
    }

    public bool IsConfigured => _key is not null;

    public SignedLicenseStatus? Sign(LicenseStatusClaims claims) => _key is null ? null : LicenseSignature.Sign(claims, _key);

    public void Dispose() => _key?.Dispose();
}
