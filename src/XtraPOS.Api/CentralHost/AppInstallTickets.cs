using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// iPhone: الأيقونة المثبتة من Safari لها تخزين منفصل عن Safari، فيضيع ربط الجهاز عند أول فتح لها.
/// هاتف مربوط في Safari يأخذ رمزاً لمرة واحدة يوضع في start_url لملف التثبيت (‎/?install=‎)، والأيقونة تستبدله
/// عند أول فتح بمعرّف الجهاز ومفتاحه. الرموز في الذاكرة فقط (24 ساعة)، وكل رمز يُستعمل مرة واحدة.
/// </summary>
public static partial class AppInstallTickets
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private const int MaxTickets = 5000;
    private static readonly ConcurrentDictionary<string, Entry> Tickets = new(StringComparer.Ordinal);

    private sealed record Entry(Guid DeviceId, string DeviceToken, DateTime ExpiresAtUtc);

    public static string Issue(Guid deviceId, string deviceToken, DateTime nowUtc)
    {
        Purge(nowUtc);
        var code = "XI-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Tickets[code] = new Entry(deviceId, deviceToken, nowUtc + Lifetime);
        return code;
    }

    /// <summary>يعيد الجهاز ومفتاحه مرة واحدة، ثم يُحذف الرمز.</summary>
    public static (Guid DeviceId, string DeviceToken)? Redeem(string? code, DateTime nowUtc)
    {
        if (!IsCode(code) || !Tickets.TryRemove(code!, out var entry)) return null;
        return entry.ExpiresAtUtc > nowUtc ? (entry.DeviceId, entry.DeviceToken) : null;
    }

    public static bool IsCode(string? code) => code is not null && CodePattern().IsMatch(code);

    private static void Purge(DateTime nowUtc)
    {
        foreach (var pair in Tickets)
        {
            if (pair.Value.ExpiresAtUtc <= nowUtc) Tickets.TryRemove(pair.Key, out _);
        }
        if (Tickets.Count < MaxTickets) return;
        foreach (var pair in Tickets.OrderBy(item => item.Value.ExpiresAtUtc).Take(Tickets.Count - MaxTickets + 1))
        {
            Tickets.TryRemove(pair.Key, out _);
        }
    }

    [GeneratedRegex("^XI-[A-Za-z0-9_-]{32}$")]
    private static partial Regex CodePattern();
}
