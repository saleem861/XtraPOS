using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace XtraPOS.Api.Customers;

/// <summary>
/// تحقق الزبون برسالة منه (قرار المالك 25 ديسمبر 2026): يمسح رمزاً فيفتح واتسابه برسالة جاهزة فيها كود،
/// يرسلها لرقم VellPOS، فتصل للموقع العام من ميتا ويُعرف رقمه من الرسالة نفسها. لا رسالة تُرسل من جهتنا.
/// الأسرار (App Secret ورمز التحقق) على خادم الموقع فقط: WhatsApp__AppSecret و WhatsApp__WebhookVerifyToken.
/// </summary>
public sealed record WhatsAppInboundOptions(string? AppSecret, string? VerifyToken, string? BusinessNumber, string? PhoneNumberId)
{
    public static WhatsAppInboundOptions Read(IConfiguration configuration) => new(
        Clean(configuration["WhatsApp:AppSecret"]),
        Clean(configuration["WhatsApp:WebhookVerifyToken"]),
        Digits(configuration["WhatsApp:BusinessNumber"]),
        Clean(configuration["WhatsApp:PhoneNumberId"]));

    public bool Available => AppSecret is not null && VerifyToken is not null && BusinessNumber is not null;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Digits(string? value)
    {
        var digits = new string((value ?? "").Where(char.IsAsciiDigit).ToArray());
        return digits.Length is >= 8 and <= 15 ? digits : null;
    }
}

public sealed record WhatsAppInboundMessage(string? From, string Text);

public static class WhatsAppWebhook
{
    public const string SignatureHeader = "X-Hub-Signature-256";
    public const int MaxBodyBytes = 3 * 1024 * 1024;

    public static bool TokenMatches(string? expected, string? given) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(given)
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(given)));

    /// <summary>توقيع ميتا: "sha256=" ثم HMAC-SHA256 للنص الخام بـ App Secret.</summary>
    public static bool SignatureMatches(string? appSecret, ReadOnlySpan<byte> body, string? header)
    {
        const string prefix = "sha256=";
        if (string.IsNullOrEmpty(appSecret) || header is null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        byte[] given;
        try
        {
            given = Convert.FromHexString(header.AsSpan(prefix.Length).Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), body), given);
    }

    /// <summary>الرسائل النصية الواردة لرقمنا. أي شكل غير متوقع يُتجاهل. From = null إن أخفى واتساب رقم المرسل.</summary>
    public static IReadOnlyList<WhatsAppInboundMessage> TextMessages(ReadOnlyMemory<byte> body, string? phoneNumberId)
    {
        var found = new List<WhatsAppInboundMessage>();
        try
        {
            using var document = JsonDocument.Parse(body);
            foreach (var entry in Items(document.RootElement, "entry"))
            foreach (var change in Items(entry, "changes"))
            {
                if (Text(change, "field") != "messages" || !Child(change, "value", out var value)) continue;
                if (phoneNumberId is not null && (!Child(value, "metadata", out var metadata) || Text(metadata, "phone_number_id") != phoneNumberId)) continue;
                foreach (var message in Items(value, "messages"))
                {
                    if (Content(message) is not string content) continue;
                    var from = Text(message, "from")?.TrimStart('+');
                    found.Add(new WhatsAppInboundMessage(from is { Length: >= 8 and <= 15 } && from.All(char.IsAsciiDigit) ? "+" + from : null, content));
                }
            }
        }
        catch (JsonException)
        {
        }

        return found;
    }

    /// <summary>كل رسالة واردة لرقمنا بأي نوع، لصندوق الرسائل. غير النص يُحفظ بنوعه دون محتواه.</summary>
    public static IReadOnlyList<WhatsAppInboxMessage> InboxMessages(ReadOnlyMemory<byte> body, string? phoneNumberId)
    {
        var found = new List<WhatsAppInboxMessage>();
        try
        {
            using var document = JsonDocument.Parse(body);
            foreach (var entry in Items(document.RootElement, "entry"))
            foreach (var change in Items(entry, "changes"))
            {
                if (Text(change, "field") != "messages" || !Child(change, "value", out var value)) continue;
                if (phoneNumberId is not null && (!Child(value, "metadata", out var metadata) || Text(metadata, "phone_number_id") != phoneNumberId)) continue;
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var contact in Items(value, "contacts"))
                {
                    if (Text(contact, "wa_id") is string wa && Child(contact, "profile", out var profile) && Text(profile, "name") is string name) names[wa] = name;
                }

                foreach (var message in Items(value, "messages"))
                {
                    if (Text(message, "id") is not { Length: > 0 and <= 200 } id || Text(message, "type") is not { Length: > 0 } type) continue;
                    var from = Text(message, "from")?.TrimStart('+');
                    var valid = from is { Length: >= 8 and <= 15 } && from.All(char.IsAsciiDigit);
                    var text = Content(message);
                    DateTime? sent = long.TryParse(Text(message, "timestamp"), out var seconds) && seconds is > 0 and < 99_999_999_999
                        ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                        : null;
                    found.Add(new WhatsAppInboxMessage(
                        id,
                        valid ? "+" + from : null,
                        from is not null && names.TryGetValue(from, out var sender) ? Cut(sender, 120) : null,
                        Cut(type, 30)!,
                        Cut(text, 4000),
                        sent));
                }
            }
        }
        catch (JsonException)
        {
        }

        return found;
    }

    /// <summary>نص الرسالة، أو عنوان الزر الذي ضغطه المرسل في رسالة منا.</summary>
    private static string? Content(JsonElement message) => Text(message, "type") switch
    {
        "text" => Child(message, "text", out var text) ? Text(text, "body") : null,
        "interactive" => Child(message, "interactive", out var answer) && Child(answer, "button_reply", out var button) ? Text(button, "title") : null,
        "button" => Child(message, "button", out var quick) ? Text(quick, "text") : null,
        _ => null,
    };

    private static string? Cut(string? value, int max) => value is null || value.Length <= max ? value : value[..max];

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        Child(parent, name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static bool Child(JsonElement parent, string name, out JsonElement child)
    {
        child = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out child);
    }

    private static string? Text(JsonElement parent, string name) =>
        Child(parent, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>رسالة واردة كما تُحفظ في صندوق الرسائل.</summary>
public sealed record WhatsAppInboxMessage(string MetaId, string? FromE164, string? SenderName, string Type, string? Text, DateTime? SentAtUtc);

public sealed record WhatsAppCodeStarted(Guid Id, string Code, string Link, DateTime ExpiresAtUtc);

/// <param name="Status">Pending أو Verified أو NoNumber (وصلت الرسالة دون رقم المرسل).</param>
public sealed record WhatsAppCodeView(string Status, string? PhoneE164);

public sealed class SharedWhatsAppStart
{
    public Guid BusinessId { get; set; }
}

/// <summary>
/// أكواد التحقق المفتوحة على الموقع العام: في الذاكرة فقط (عشر دقائق)، وإعادة تشغيل الموقع تعني كوداً جديداً.
/// رقم VellPOS واحد لكل الشركات، فالكود وحده يحدد الطلب؛ وأول رسالة تحمله تثبته ولا يقبل بعدها غيرها.
/// </summary>
public sealed partial class WhatsAppCodeStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxOpen = 5000;
    public const string Prefix = "VP-";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 8;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Dictionary<string, Guid> _codes = new(StringComparer.Ordinal);

    public WhatsAppCodeStarted? Start(Guid businessId, string businessNumber, DateTime utcNow)
    {
        lock (_gate)
        {
            foreach (var old in _entries.Where(pair => pair.Value.ExpiresAtUtc <= utcNow).ToList())
            {
                _entries.Remove(old.Key);
                _codes.Remove(old.Value.Code);
            }

            if (_entries.Count >= MaxOpen) return null;
            string code;
            do
            {
                code = Prefix + RandomNumberGenerator.GetString(Alphabet, CodeLength);
            }
            while (_codes.ContainsKey(code));
            var id = new Guid(RandomNumberGenerator.GetBytes(16));
            var entry = new Entry(businessId, code, utcNow.Add(Lifetime));
            _entries[id] = entry;
            _codes[code] = id;
            return new WhatsAppCodeStarted(id, code, Link(businessNumber, code), entry.ExpiresAtUtc);
        }
    }

    public WhatsAppCodeView? Read(Guid id, Guid businessId, DateTime utcNow)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.BusinessId != businessId || entry.ExpiresAtUtc <= utcNow) return null;
            return new WhatsAppCodeView(entry.PhoneE164 is not null ? "Verified" : entry.NoNumber ? "NoNumber" : "Pending", entry.PhoneE164);
        }
    }

    /// <summary>أطول انتظار يقبله الموقع لسؤال واحد عن الكود.</summary>
    public const int MaxWaitSeconds = 8;

    /// <summary>
    /// تسريع الاستجابة للمسح (المالك 25 ديسمبر 2026): السؤال عن كود لم تصل رسالته ينتظر على الموقع حتى تصل (أو تنتهي المهلة)،
    /// فيعرف برنامج المحل بالرسالة لحظة وصولها بدل انتظار السؤال التالي.
    /// </summary>
    public async Task<WhatsAppCodeView?> WaitAsync(Guid id, Guid businessId, TimeSpan wait, CancellationToken cancellationToken)
    {
        Task arrived;
        lock (_gate)
        {
            var view = Read(id, businessId, DateTime.UtcNow);
            if (view is null || view.Status != "Pending" || wait <= TimeSpan.Zero) return view;
            arrived = _entries[id].Arrived.Task;
        }

        await Task.WhenAny(arrived, Task.Delay(wait, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        return Read(id, businessId, DateTime.UtcNow);
    }

    public bool Receive(WhatsAppInboundMessage message, DateTime utcNow)
    {
        if (CodeIn(message.Text) is not string code) return false;
        lock (_gate)
        {
            if (!_codes.TryGetValue(code, out var id) || !_entries.TryGetValue(id, out var entry)) return false;
            if (entry.ExpiresAtUtc <= utcNow || entry.PhoneE164 is not null) return false;
            if (message.From is null)
            {
                entry.NoNumber = true;
                entry.Arrived.TrySetResult();
                return false;
            }

            entry.PhoneE164 = message.From;
            entry.Arrived.TrySetResult();
            return true;
        }
    }

    /// <summary>الشركة التي أكّدت هذه الرسالة كودها (بعد Receive). null إن لم تؤكد كوداً لهذا الرقم.</summary>
    public Guid? ConfirmedBusiness(WhatsAppInboundMessage message)
    {
        if (message.From is null || CodeIn(message.Text) is not string code) return null;
        lock (_gate)
        {
            return _codes.TryGetValue(code, out var id) && _entries.TryGetValue(id, out var entry) && entry.PhoneE164 == message.From ? entry.BusinessId : null;
        }
    }

    public static string? CodeIn(string text)
    {
        var match = CodePattern().Match(text);
        return match.Success ? Prefix + match.Groups[1].Value.ToUpperInvariant() : null;
    }

    public static string Link(string businessNumber, string code) =>
        $"https://wa.me/{businessNumber}?text={Uri.EscapeDataString($"كود التحقق {code}")}";

    [GeneratedRegex(@"\bVP-([A-HJ-NP-Z2-9]{8})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    private sealed class Entry(Guid businessId, string code, DateTime expiresAtUtc)
    {
        public Guid BusinessId { get; } = businessId;
        public string Code { get; } = code;
        public DateTime ExpiresAtUtc { get; } = expiresAtUtc;
        public string? PhoneE164 { get; set; }
        public bool NoNumber { get; set; }
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public sealed class WhatsAppLinkBody
{
    public Guid CustomerId { get; set; }
}

/// <summary>
/// صور الرقم الذي وصل من واتساب كما قد يكون محفوظاً للزبون. أرقام فلسطين تصل بـ 970 أو 972 والخط واحد،
/// فتُجرَّب المقدمتان؛ ورقم الزبون في المحل هو هاتفه المحلي غالباً (0592594707).
/// </summary>
public sealed record WhatsAppPhoneForms(string Local, string[] E164, string[] Phones, string[] CustomerNumbers)
{
    public static WhatsAppPhoneForms For(string phoneE164)
    {
        var digits = new string(phoneE164.Where(char.IsAsciiDigit).ToArray());
        string[] shared = ["970", "972"];
        var prefix = shared.FirstOrDefault(code => digits.StartsWith(code, StringComparison.Ordinal) && digits.Length > code.Length + 6);
        if (prefix is null)
        {
            return new WhatsAppPhoneForms(digits, ["+" + digits], [digits, "+" + digits, "00" + digits], []);
        }

        var national = digits[prefix.Length..].TrimStart('0');
        var local = "0" + national;
        var e164 = shared.Select(code => "+" + code + national).ToArray();
        string[] phones = [local, national, .. e164, .. shared.Select(code => code + national), .. shared.Select(code => "00" + code + national)];
        return new WhatsAppPhoneForms(local, e164, phones, [local]);
    }
}
