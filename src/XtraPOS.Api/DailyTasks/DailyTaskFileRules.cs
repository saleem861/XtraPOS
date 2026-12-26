namespace XtraPOS.Api.DailyTasks;

/// <summary>ملفات الإثبات: النوع من المحتوى لا من الاسم، والحجم ضمن الحد.</summary>
public static class DailyTaskFileRules
{
    public const int MaxPhotoBytes = 2 * 1024 * 1024;
    /// <summary>ضمن حد خادم الويب (10 ميغابايت) بعد ترميز base64.</summary>
    public const int MaxVideoBytes = 6 * 1024 * 1024;
    public const int MaxThumbBytes = 100 * 1024;
    public const int MaxPerItem = 60;

    public static (byte[] Bytes, string Type)? Read(string? base64, bool video)
    {
        var bytes = Decode(base64, video ? MaxVideoBytes : MaxPhotoBytes);
        var type = bytes switch
        {
            [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
            [_, _, _, _, 0x66, 0x74, 0x79, 0x70, ..] => "video/mp4",
            [0x1A, 0x45, 0xDF, 0xA3, ..] => "video/webm",
            _ => null,
        };
        return type is not null && type.StartsWith(video ? "video/" : "image/", StringComparison.Ordinal) ? (bytes!, type) : null;
    }

    /// <summary>الصورة المصغرة JPEG فقط، أو لا شيء.</summary>
    public static byte[]? Thumb(string? base64) => Decode(base64, MaxThumbBytes) is [0xFF, 0xD8, 0xFF, ..] bytes ? bytes : null;

    private static byte[]? Decode(string? base64, int max)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > max * 4L / 3 + 8) return null;
        var bytes = new byte[base64.Length];
        return Convert.TryFromBase64String(base64, bytes, out var length) && length >= 12 && length <= max ? bytes[..length] : null;
    }
}
