using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace XtraPOS.Api.Attendance;

/// <summary>ما يرسله الهاتف لحظة التسجيل، وفقط ما فعّلته الإدارة. لا تتبع قبلها ولا بعدها.</summary>
/// <param name="NewPin">أول مرة: يختار الموظف رمزه.</param>
public sealed record AttendanceProof(
    Guid? BranchId = null, decimal? Latitude = null, decimal? Longitude = null, double? Accuracy = null, string? Qr = null, string? Photo = null,
    string? Pin = null, string? NewPin = null, string? DeviceInfo = null);

/// <summary>قواعد التحقق بلا قاعدة بيانات.</summary>
public static class AttendanceProofRules
{
    /// <summary>موقع أقل دقة من هذا لا يُبنى عليه حكم (حاسوب بلا GPS مثلاً).</summary>
    public const int WorstAccuracy = 300;
    public const int MaxPhotoBytes = 1024 * 1024;
    private const int QrSeconds = 20;

    /// <summary>المسافة بالمتر (هافرساين).</summary>
    public static int Distance(decimal fromLatitude, decimal fromLongitude, decimal toLatitude, decimal toLongitude)
    {
        static double Rad(decimal degrees) => (double)degrees * Math.PI / 180;
        var latitude = Rad(toLatitude - fromLatitude);
        var longitude = Rad(toLongitude - fromLongitude);
        var h = Math.Pow(Math.Sin(latitude / 2), 2) + Math.Cos(Rad(fromLatitude)) * Math.Cos(Rad(toLatitude)) * Math.Pow(Math.Sin(longitude / 2), 2);
        return (int)Math.Round(2 * 6371000 * Math.Asin(Math.Min(1, Math.Sqrt(h))));
    }

    /// <summary>خارج النطاق فعلاً، بعد احتساب دقة الجهاز لصالح الموظف.</summary>
    public static bool Outside(int distance, int radius, double? accuracy) => distance > Math.Max(radius, Math.Min(accuracy ?? 0, WorstAccuracy));

    /// <summary>رمز يتغير كل 20 ثانية ويحمل الفرع، موقّع بمفتاح المنشأة.</summary>
    public static (string Code, int ExpiresIn) Qr(byte[] secret, Guid branch, DateTime now)
    {
        var seconds = new DateTimeOffset(now).ToUnixTimeSeconds();
        var step = seconds / QrSeconds;
        return ($"XTA1.{branch:N}.{step}.{Sign(secret, branch, step)}", (int)(QrSeconds - seconds % QrSeconds));
    }

    /// <summary>فرع الرمز إن كان صحيحاً وحديثاً (حتى دقيقة، ليكفي المسح والتأكيد)، وإلا null.</summary>
    public static Guid? ReadQr(byte[] secret, string? code, DateTime now)
    {
        var parts = code?.Trim().Split('.');
        if (parts is not ["XTA1", _, _, _] || !Guid.TryParseExact(parts[1], "N", out var branch) || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var step)) return null;
        var age = new DateTimeOffset(now).ToUnixTimeSeconds() / QrSeconds - step;
        return age is >= 0 and <= 3 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(secret, branch, step)), Encoding.ASCII.GetBytes(parts[3])) ? branch : null;
    }

    private static string Sign(byte[] secret, Guid branch, long step) =>
        Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes($"{branch:N}.{step}")))[..24];

    /// <summary>
    /// داخل شبكة الفرع: عنوان مسموح، أو الجهاز نفسه يشغّل الخادم أو يتصل به من شبكته الداخلية (كمبيوتر الفرع).
    /// </summary>
    public static bool OnBranchNetwork(AttendanceSettings settings, IPAddress? address)
    {
        address = Plain(address);
        if (address is null) return false;
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168)) return true;
        }

        return settings.Lists("network", address.ToString());
    }

    public static IPAddress? Plain(IPAddress? address) => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    /// <summary>أرقام فقط، 4 إلى 8.</summary>
    public static bool ValidPin(string? pin) => pin is { Length: >= 4 and <= 8 } && pin.All(char.IsAsciiDigit);

    /// <summary>صورة JPEG أو PNG أو WebP ضمن الحد، من محتواها لا من اسمها.</summary>
    public static (byte[] Bytes, string Type)? Image(string? base64)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > MaxPhotoBytes * 4 / 3 + 8) return null;
        var bytes = new byte[base64.Length];
        if (!Convert.TryFromBase64String(base64, bytes, out var length) || length < 12) return null;
        bytes = bytes[..length];
        var type = bytes switch
        {
            [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
            [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
            [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
            _ => null,
        };
        return type is null ? null : (bytes, type);
    }
}
