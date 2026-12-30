using System.Security.Cryptography;
using System.Text.RegularExpressions;
using XtraPOS.Api.Customers;

namespace XtraPOS.Api.Cloud;

public sealed record CloudEntryStarted(Guid Id, string Code, string Link, DateTime ExpiresAtUtc);

/// <param name="Status">Pending، أو Verified، أو NoNumber (أخفى واتساب الرقم).</param>
public sealed record CloudEntryView(string Status, string? Phone, string? PhoneE164);

/// <summary>
/// التحقق من صاحب المحل برسالة واتساب منه: كود VN- في رسالة جاهزة، ووصولها من ميتا يعرّف برقمه.
/// المعرّف يبقى في المتصفح الذي بدأ ولا يظهر في الرسالة ولا في رمز QR، فمن رأى الرمز لا يدخل به.
/// </summary>
public sealed partial class CloudEntries
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    /// <summary>بعد التحقق: وقت لإدخال الأعداد وفتح المحل.</summary>
    public static readonly TimeSpan VerifiedLifetime = TimeSpan.FromMinutes(60);
    public const int MaxOpen = 5000;
    public const int MaxOpenPerAddress = 30;
    public const int MaxWaitSeconds = 8;
    public const string Prefix = "VN-";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];

    /// <summary>null: طلبات كثيرة مفتوحة الآن.</summary>
    public CloudEntryStarted? Start(string businessNumber, string? address, DateTime utcNow)
    {
        lock (_gate)
        {
            foreach (var old in _entries.Where(pair => pair.Value.ExpiresAtUtc <= utcNow).Select(pair => pair.Key).ToList()) _entries.Remove(old);
            if (_entries.Count >= MaxOpen || _entries.Values.Count(entry => entry.Address == address && entry.Phone is null) >= MaxOpenPerAddress) return null;
            string code;
            do
            {
                code = Prefix + RandomNumberGenerator.GetString(Alphabet, 8);
            }
            while (_entries.Values.Any(entry => entry.Code == code));
            var id = new Guid(RandomNumberGenerator.GetBytes(16));
            _entries[id] = new Entry(code, address) { ExpiresAtUtc = utcNow.Add(Lifetime) };
            return new CloudEntryStarted(id, code, Link(businessNumber, code), utcNow.Add(Lifetime));
        }
    }

    /// <summary>أول رسالة تحمل الكود تحسمه، ولا يُقبل بعدها غيرها.</summary>
    public bool Receive(WhatsAppInboundMessage message, DateTime utcNow)
    {
        if (CodeIn(message.Text) is not string code) return false;
        lock (_gate)
        {
            var entry = _entries.Values.FirstOrDefault(item => item.Code == code && item.ExpiresAtUtc > utcNow);
            if (entry is null || entry.Phone is not null) return false;
            if (message.From is null)
            {
                entry.NoNumber = true;
                entry.Arrived.TrySetResult();
                return false;
            }

            entry.PhoneE164 = message.From;
            entry.Phone = WhatsAppPhoneForms.For(message.From).Local;
            entry.ExpiresAtUtc = utcNow.Add(VerifiedLifetime);
            entry.Arrived.TrySetResult();
            return true;
        }
    }

    public CloudEntryView? Read(Guid id, DateTime utcNow)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(id, out var entry) && entry.ExpiresAtUtc > utcNow
                ? new CloudEntryView(entry.Phone is not null ? "Verified" : entry.NoNumber ? "NoNumber" : "Pending", entry.Phone, entry.PhoneE164)
                : null;
        }
    }

    /// <summary>ينتظر وصول الرسالة ثوانيَ قليلة، فتتبدل الشاشة لحظة وصولها.</summary>
    public async Task<CloudEntryView?> WaitAsync(Guid id, TimeSpan wait, CancellationToken cancellationToken)
    {
        Task arrived;
        lock (_gate)
        {
            var view = Read(id, DateTime.UtcNow);
            if (view is null || view.Status != "Pending" || wait <= TimeSpan.Zero) return view;
            arrived = _entries[id].Arrived.Task;
        }

        await Task.WhenAny(arrived, Task.Delay(wait, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        return Read(id, DateTime.UtcNow);
    }

    /// <summary>كل رسالة لفتح محل على جهاز واحد. false: استُعمل قبل هذا أو انتهى.</summary>
    public bool Use(Guid id)
    {
        lock (_gate)
        {
            return _entries.Remove(id);
        }
    }

    public static string? CodeIn(string text)
    {
        var match = CodePattern().Match(text);
        return match.Success ? Prefix + match.Groups[1].Value.ToUpperInvariant() : null;
    }

    public static string Link(string businessNumber, string code) =>
        $"https://wa.me/{businessNumber}?text={Uri.EscapeDataString($"فتح محلي على VellPOS {code}\nلا ترسلها إن طلبها منك شخص آخر.")}";

    [GeneratedRegex(@"\bVN-([A-HJ-NP-Z2-9]{8})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    private sealed class Entry(string code, string? address)
    {
        public string Code { get; } = code;
        public string? Address { get; } = address;
        public DateTime ExpiresAtUtc { get; set; }
        public string? Phone { get; set; }
        public string? PhoneE164 { get; set; }
        public bool NoNumber { get; set; }
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
