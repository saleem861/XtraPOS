using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XtraPOS.Api.Attendance;

/// <summary>إشعار إلى متصفح هاتف (Web Push): تشفير RFC 8291 وتوقيع VAPID، بلا مكتبة خارجية.</summary>
public static class WebPush
{
    public const string HttpClientName = "WebPush";
    private const int RecordSize = 4096;

    public sealed record Target(string Endpoint, byte[] P256dh, byte[] Auth);

    /// <summary>خدمات الإشعارات المعروفة فقط: العنوان يأتي من المتصفح، والخادم لا يراسل عنواناً غيرها.</summary>
    public static bool IsPushService(string? endpoint) =>
        endpoint is { Length: <= 1000 } && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo == ""
        && (uri.Host is "fcm.googleapis.com" or "updates.push.services.mozilla.com"
            || uri.Host.EndsWith(".push.apple.com", StringComparison.Ordinal) || uri.Host.EndsWith(".notify.windows.com", StringComparison.Ordinal));

    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? Decode(string? text)
    {
        if (text is null or { Length: > 200 }) return null;
        var plain = text.TrimEnd('=').Replace('-', '+').Replace('_', '/');
        try { return Convert.FromBase64String(plain.PadRight((plain.Length + 3) / 4 * 4, '=')); }
        catch (FormatException) { return null; }
    }

    /// <summary>نقطة P-256 غير مضغوطة: 0x04 ثم X ثم Y.</summary>
    public static byte[] Point(ECParameters key) => [4, .. key.Q.X!, .. key.Q.Y!];

    public static bool IsPoint(byte[]? point)
    {
        if (point is not { Length: 65 } || point[0] != 4) return false;
        try { using var _ = Import(point); return true; }
        catch (CryptographicException) { return false; }
    }

    private static ECDiffieHellman Import(byte[] point) => ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..65] } });

    public static byte[] Encrypt(byte[] message, Target target, ECDiffieHellman sender, byte[] salt)
    {
        var own = Point(sender.ExportParameters(false));
        using var receiver = Import(target.P256dh);
        var shared = sender.DeriveRawSecretAgreement(receiver.PublicKey);
        var secret = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, target.Auth, [.. "WebPush: info\0"u8, .. target.P256dh, .. own]);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());
        // السجل الأخير ينتهي بالبايت 2.
        byte[] plain = [.. message, 2];
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, tag.Length)) aes.Encrypt(nonce, plain, cipher, tag);
        var size = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(size, RecordSize);
        return [.. salt, .. size, (byte)own.Length, .. own, .. cipher, .. tag];
    }

    public static string Authorization(string endpoint, ECDsa key, DateTimeOffset now)
    {
        var claims = JsonSerializer.SerializeToUtf8Bytes(new { aud = new Uri(endpoint).GetLeftPart(UriPartial.Authority), exp = now.AddHours(12).ToUnixTimeSeconds(), sub = "https://app.vellpos.com" });
        var body = $"{Encode("""{"typ":"JWT","alg":"ES256"}"""u8)}.{Encode(claims)}";
        return $"t={body}.{Encode(key.SignData(Encoding.ASCII.GetBytes(body), HashAlgorithmName.SHA256))}, k={Encode(Point(key.ExportParameters(false)))}";
    }

    /// <returns>true: وصل خدمة الإشعارات. null: الهاتف ألغى اشتراكه فيُحذف. false: تعذر الآن.</returns>
    public static async Task<bool?> SendAsync(HttpClient http, ECDsa key, Target target, object message, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        using var sender = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint)
        {
            Content = new ByteArrayContent(Encrypt(JsonSerializer.SerializeToUtf8Bytes(message), target, sender, RandomNumberGenerator.GetBytes(16))),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");
        request.Headers.TryAddWithoutValidation("TTL", ((int)lifetime.TotalSeconds).ToString());
        request.Headers.TryAddWithoutValidation("Urgency", "high");
        request.Headers.TryAddWithoutValidation("Topic", "attendance");
        request.Headers.Authorization = new AuthenticationHeaderValue("vapid", Authorization(target.Endpoint, key, DateTimeOffset.UtcNow));
        using var response = await http.SendAsync(request, cancellationToken);
        return response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone ? null : response.IsSuccessStatusCode;
    }
}
