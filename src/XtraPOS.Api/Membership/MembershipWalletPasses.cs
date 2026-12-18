using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XtraPOS.Api.Membership;

/// <summary>
/// رابط «إضافة إلى Google Wallet»: JWT موقّع بمفتاح حساب الخدمة (RS256) يحمل البطاقة نفسها (Generic pass)،
/// فلا يحتاج الخادم أي اتصال بـ Google عند إنشاء البطاقة.
/// </summary>
public static class GoogleWalletPass
{
    public const string ClassSuffix = "vellpos_member";

    public sealed record ServiceAccount(string Email, string PrivateKeyPem);

    public static ServiceAccount? ReadServiceAccount(string? keyFile)
    {
        if (string.IsNullOrWhiteSpace(keyFile) || !File.Exists(keyFile)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(keyFile));
            var email = document.RootElement.TryGetProperty("client_email", out var mail) ? mail.GetString() : null;
            var key = document.RootElement.TryGetProperty("private_key", out var pem) ? pem.GetString() : null;
            return string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(key) ? null : new ServiceAccount(email, key);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static JsonObject Claims(string issuerId, string serviceEmail, string? origin, MembershipWalletCardFace face, DateTime utcNow)
    {
        var classId = issuerId + "." + ClassSuffix;
        var card = new JsonObject
        {
            ["id"] = issuerId + ".c" + face.Number,
            ["classId"] = classId,
            ["state"] = "ACTIVE",
            ["cardTitle"] = Localized(face.Title),
            ["subheader"] = Localized(face.Subtitle),
            ["header"] = Localized(face.Name),
            ["hexBackgroundColor"] = face.Background,
            ["barcode"] = new JsonObject
            {
                ["type"] = "CODE_128",
                ["value"] = face.Number,
                ["alternateText"] = MembershipWalletCard.Spaced(face.Number),
            },
        };
        var modules = new JsonArray();
        if (!string.IsNullOrWhiteSpace(face.Tier)) modules.Add(new JsonObject { ["id"] = "tier", ["header"] = "التصنيف", ["body"] = face.Tier });
        if (!string.IsNullOrWhiteSpace(face.Address)) modules.Add(new JsonObject { ["id"] = "address", ["header"] = "العنوان", ["body"] = face.Address });
        if (modules.Count > 0) card["textModulesData"] = modules;

        var claims = new JsonObject
        {
            ["iss"] = serviceEmail,
            ["aud"] = "google",
            ["typ"] = "savetowallet",
            ["iat"] = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds(),
            ["payload"] = new JsonObject
            {
                ["genericClasses"] = new JsonArray(new JsonObject { ["id"] = classId }),
                ["genericObjects"] = new JsonArray(card),
            },
        };
        if (!string.IsNullOrWhiteSpace(origin)) claims["origins"] = new JsonArray(origin);
        return claims;
    }

    public static string SaveUrl(string issuerId, ServiceAccount account, string? origin, MembershipWalletCardFace face, DateTime utcNow)
    {
        var header = Base64Url(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));
        var body = Base64Url(Encoding.UTF8.GetBytes(Claims(issuerId, account.Email, origin, face, utcNow).ToJsonString()));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(account.PrivateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(header + "." + body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return "https://pay.google.com/gp/v/save/" + header + "." + body + "." + Base64Url(signature);
    }

    private static JsonObject Localized(string value) =>
        new() { ["defaultValue"] = new JsonObject { ["language"] = "ar", ["value"] = value } };

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// ملف Apple Wallet (.pkpass): مضغوط فيه pass.json والأيقونات و manifest.json (SHA-1 لكل ملف) وتوقيع PKCS#7
/// منفصل للـ manifest بشهادة Pass Type ID مع شهادة Apple الوسيطة (WWDR).
/// </summary>
public static class AppleWalletPass
{
    public const string ContentType = "application/vnd.apple.pkpass";

    public static JsonObject PassJson(string passTypeId, string teamId, MembershipWalletCardFace face)
    {
        var secondary = new JsonArray();
        if (!string.IsNullOrWhiteSpace(face.Tier)) secondary.Add(Field("tier", "التصنيف", face.Tier));
        secondary.Add(Field("number", "رقم العضوية", MembershipWalletCard.Spaced(face.Number)));
        var back = new JsonArray();
        if (!string.IsNullOrWhiteSpace(face.Address)) back.Add(Field("address", "العنوان", face.Address));
        if (!string.IsNullOrWhiteSpace(face.Phone)) back.Add(Field("phone", "الجوال", face.Phone));
        var card = new JsonObject
        {
            ["headerFields"] = new JsonArray(Field("kind", face.Subtitle, "")),
            ["primaryFields"] = new JsonArray(Field("name", "العضو", face.Name)),
            ["secondaryFields"] = secondary,
        };
        if (back.Count > 0) card["backFields"] = back;
        var foreground = Readable(face.Background);
        return new JsonObject
        {
            ["formatVersion"] = 1,
            ["passTypeIdentifier"] = passTypeId,
            ["teamIdentifier"] = teamId,
            ["serialNumber"] = face.Number,
            ["organizationName"] = face.Title,
            ["description"] = face.Subtitle + " - " + face.Title,
            ["logoText"] = face.Title,
            ["backgroundColor"] = Rgb(face.Background),
            ["foregroundColor"] = foreground,
            ["labelColor"] = foreground,
            ["storeCard"] = card,
            ["barcodes"] = new JsonArray(new JsonObject
            {
                ["format"] = "PKBarcodeFormatCode128",
                ["message"] = face.Number,
                ["messageEncoding"] = "iso-8859-1",
                ["altText"] = MembershipWalletCard.Spaced(face.Number),
            }),
        };
    }

    public static byte[] Build(string passTypeId, string teamId, MembershipWalletCardFace face, X509Certificate2 signer, X509Certificate2? intermediate, DateTime utcNow)
    {
        var (red, green, blue) = Parse(face.Background);
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["pass.json"] = Encoding.UTF8.GetBytes(PassJson(passTypeId, teamId, face).ToJsonString()),
            ["icon.png"] = SolidPng(29, red, green, blue),
            ["icon@2x.png"] = SolidPng(58, red, green, blue),
            ["icon@3x.png"] = SolidPng(87, red, green, blue),
        };
        var manifest = new JsonObject();
        foreach (var (name, bytes) in files) manifest[name] = Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());

        var cms = new SignedCms(new ContentInfo(manifestBytes), detached: true);
        var cmsSigner = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, signer)
        {
            IncludeOption = X509IncludeOption.EndCertOnly,
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
        };
        if (intermediate is not null) cmsSigner.Certificates.Add(intermediate);
        cmsSigner.SignedAttributes.Add(new Pkcs9SigningTime(utcNow));
        cms.ComputeSignature(cmsSigner);

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files) Add(zip, name, bytes);
            Add(zip, "manifest.json", manifestBytes);
            Add(zip, "signature", cms.Encode());
        }
        return stream.ToArray();
    }

    private static void Add(ZipArchive zip, string name, byte[] bytes)
    {
        using var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        entry.Write(bytes);
    }

    private static JsonObject Field(string key, string label, string value) =>
        new() { ["key"] = key, ["label"] = label, ["value"] = value };

    public static (byte Red, byte Green, byte Blue) Parse(string hex)
    {
        var color = MembershipCardDesign.Color(hex) ?? MembershipCardDesign.DefaultBackground;
        return (
            byte.Parse(color.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(color.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(color.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    private static string Rgb(string hex)
    {
        var (red, green, blue) = Parse(hex);
        return $"rgb({red}, {green}, {blue})";
    }

    /// <summary>لون النص فوق الخلفية: أبيض على الغامق، وغامق على الفاتح.</summary>
    public static string Readable(string hex)
    {
        var (red, green, blue) = Parse(hex);
        var luminance = (0.299 * red + 0.587 * green + 0.114 * blue) / 255;
        return luminance > 0.6 ? "rgb(20, 24, 31)" : "rgb(255, 255, 255)";
    }

    /// <summary>PNG مربّع بلون واحد (أيقونة البطاقة المطلوبة من Apple).</summary>
    public static byte[] SolidPng(int size, byte red, byte green, byte blue)
    {
        var raw = new byte[size * (1 + size * 3)];
        for (var row = 0; row < size; row++)
        {
            var start = row * (1 + size * 3);
            for (var column = 0; column < size; column++)
            {
                raw[start + 1 + column * 3] = red;
                raw[start + 2 + column * 3] = green;
                raw[start + 3 + column * 3] = blue;
            }
        }
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(raw);

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BitConverter.TryWriteBytes(header.AsSpan(0, 4), System.Net.IPAddress.HostToNetworkOrder(size));
        BitConverter.TryWriteBytes(header.AsSpan(4, 4), System.Net.IPAddress.HostToNetworkOrder(size));
        header[8] = 8;
        header[9] = 2;
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", packed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        var name = Encoding.ASCII.GetBytes(type);
        Span<byte> length = stackalloc byte[4];
        BitConverter.TryWriteBytes(length, System.Net.IPAddress.HostToNetworkOrder(data.Length));
        png.Write(length);
        png.Write(name);
        png.Write(data);
        var crc = Crc(data, Crc(name, 0xFFFFFFFF)) ^ 0xFFFFFFFF;
        png.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static uint Crc(byte[] bytes, uint crc)
    {
        foreach (var item in bytes)
        {
            crc ^= item;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return crc;
    }
}
