using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace XtraPOS.Api.Membership;

/// <summary>
/// «تحقق QR بلا شبكة» (المالك، 19 ديسمبر 2026): الرمز الذي يظهر على هاتف الزبون بعد لمس البصمة موقّع بمفتاح
/// سري للشركة يعرفه الموقع العام وأجهزة فروعها، فيتحقق منه جهاز الفرع بنفسه دون أن يسأل الموقع.
/// 34 رقماً: 9946 + وقت الإصدار (ثوانٍ منذ 2026، 9 خانات) + خانات البطاقة الإحدى عشرة + توقيع من 10 خانات.
/// أرقام فقط حتى يكتبه قارئ الباركود صحيحاً مهما كانت لغة لوحة المفاتيح.
/// </summary>
public static class MembershipSignedCode
{
    public const string Prefix = "9946";
    /// <summary>
    /// «البطاقة بلا إنترنت» (المالك، 19 ديسمبر 2026): هاتف الزبون يولّد الرمز بنفسه بعد البصمة، بمفتاح خاص ببطاقته
    /// (مشتق من مفتاح الشركة ورقم البطاقة) استلمه حين فتح بطاقته والإنترنت متاح. الصيغة نفسها ببادئة 9947،
    /// ووقت الإصدار من ساعة الهاتف. جهاز الفرع يشتق مفتاح البطاقة ويتحقق بلا شبكة. الرقم القصير (OTP) لا يعمل معه.
    /// </summary>
    public const string OfflinePrefix = "9947";
    public const int Length = 34;
    /// <summary>فرق مقبول بين ساعة هاتف الزبون وساعة الجهاز الذي يتحقق من الرمز المولَّد على الهاتف.</summary>
    public static readonly TimeSpan OfflineWindow = TimeSpan.FromMinutes(5);
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static string? Create(string? cardNumber, DateTime utcNow, byte[]? secret)
    {
        if (secret is not { Length: >= 16 } || !MembershipWalletCard.IsNumber(cardNumber)) return null;
        var seconds = (long)(utcNow - Epoch).TotalSeconds;
        if (seconds is < 0 or > 999_999_999) return null;
        var payload = Prefix + seconds.ToString("D9") + cardNumber!.Substring(MembershipWalletCard.Prefix.Length, 11);
        return payload + Signature(payload, secret);
    }

    /// <summary>ما كتبه قارئ الباركود (قد يحمل فراغات أو أرقاماً عربية): الرمز بأرقامه، أو null إن لم يكن بهذه الصيغة.</summary>
    public static string? Normalize(string? scanned)
    {
        if (string.IsNullOrWhiteSpace(scanned) || scanned.Length > 80) return null;
        var digits = new StringBuilder(Length);
        foreach (var item in scanned)
        {
            if (char.IsWhiteSpace(item) || item == '-') continue;
            var digit = item switch
            {
                >= '0' and <= '9' => item,
                >= '\u0660' and <= '\u0669' => (char)('0' + (item - '\u0660')),
                >= '\u06F0' and <= '\u06F9' => (char)('0' + (item - '\u06F0')),
                _ => '\0',
            };
            if (digit == '\0' || digits.Length == Length) return null;
            digits.Append(digit);
        }
        var text = digits.ToString();
        return digits.Length == Length && (text.StartsWith(Prefix, StringComparison.Ordinal) || text.StartsWith(OfflinePrefix, StringComparison.Ordinal)) ? text : null;
    }

    /// <summary>مفتاح بطاقة واحدة: يُسلَّم لهاتف صاحبها فقط، فلا يولّد به رمزاً لبطاقة غيره.</summary>
    public static byte[]? CardKey(byte[]? secret, string? cardNumber) =>
        secret is { Length: >= 16 } && MembershipWalletCard.IsNumber(cardNumber)
            ? HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes("card:" + cardNumber))
            : null;

    /// <summary>ما يولّده هاتف الزبون بلا إنترنت (هنا للاختبار والمطابقة مع offlineCard.ts).</summary>
    public static string? CreateOffline(string? cardNumber, DateTime utcNow, byte[]? cardKey)
    {
        if (cardKey is not { Length: >= 16 } || !MembershipWalletCard.IsNumber(cardNumber)) return null;
        var seconds = (long)(utcNow - Epoch).TotalSeconds;
        if (seconds is < 0 or > 999_999_999) return null;
        var payload = OfflinePrefix + seconds.ToString("D9") + cardNumber!.Substring(MembershipWalletCard.Prefix.Length, 11);
        return payload + Signature(payload, cardKey);
    }

    /// <summary>رمز ولّده هاتف الزبون: رقم البطاقة ووقت الإصدار (بساعة الهاتف) إن صحّ توقيعه بمفتاح بطاقته. لا يفحص الوقت.</summary>
    public static (string Number, DateTime IssuedAtUtc)? ReadOffline(string? code, byte[]? secret)
    {
        if (secret is not { Length: >= 16 } || Normalize(code) is not string clean || !clean.StartsWith(OfflinePrefix, StringComparison.Ordinal)) return null;
        var payload = clean[..(Length - 10)];
        var number = MembershipWalletCard.FromBody(payload.Substring(OfflinePrefix.Length + 9, 11));
        if (number is null || CardKey(secret, number) is not { } key) return null;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Signature(payload, key)), Encoding.ASCII.GetBytes(clean[^10..]))) return null;
        return (number, Epoch.AddSeconds(long.Parse(payload.AsSpan(OfflinePrefix.Length, 9))));
    }

    /// <summary>رقم البطاقة ووقت الإصدار إن صحّ التوقيع بهذا المفتاح، وإلا null. لا يفحص الوقت.</summary>
    public static (string Number, DateTime IssuedAtUtc)? Read(string? code, byte[]? secret)
    {
        if (secret is not { Length: >= 16 } || Normalize(code) is not string clean || !clean.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var payload = clean[..(Length - 10)];
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Signature(payload, secret)), Encoding.ASCII.GetBytes(clean[^10..]))) return null;
        var number = MembershipWalletCard.FromBody(payload.Substring(Prefix.Length + 9, 11));
        return number is null ? null : (number, Epoch.AddSeconds(long.Parse(payload.AsSpan(Prefix.Length, 9))));
    }

    private static string Signature(string payload, byte[] secret)
    {
        var hash = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(payload));
        return (BitConverter.ToUInt64(hash, 0) % 10_000_000_000UL).ToString("D10");
    }
}

/// <summary>
/// «ختم رمز شاشة الزبون» (المالك، 19 ديسمبر 2026: «الخوف أن الزبون يبصم من بيته فيدخل لشاشة البيع»): رمز النقطة
/// ثابت طوال اليوم، فمن صوّره أو حفظ رابطه كان يستطيع فتحه لاحقاً من أي مكان. الآن يحمل الرمز المعروض ختماً يصدره
/// الموقع ويتجدد كل دقيقة، ولا يُقبل بعد خمس دقائق: من ليس أمام الشاشة الآن لا يدخل شاشة البيع ولا يربط بطاقة.
/// </summary>
public static class MembershipCounterStamp
{
    /// <summary>
    /// قرار المالك 20 ديسمبر 2026 («نكتفي بالساعة والتاريخ»): الختم بالتاريخ والساعة لا بالدقيقة، فلا يرفض الموقع رمزاً
    /// لأن ساعة حاسوب الفرع تختلف دقائق أو لأن الإنترنت تأخر. صورة الرمز تبقى صالحة حتى ساعتين على الأكثر.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public static string? Create(byte[]? secret, string? token, DateTime utcNow) =>
        secret is { Length: >= 16 } && !string.IsNullOrWhiteSpace(token) ? Of(secret, token, Window(utcNow)) : null;

    public static bool Valid(byte[]? secret, string? token, string? stamp, DateTime utcNow)
    {
        if (secret is not { Length: >= 16 } || string.IsNullOrWhiteSpace(token) || stamp is not { Length: 10 }) return false;
        var now = Window(utcNow);
        var given = Encoding.ASCII.GetBytes(stamp.ToLowerInvariant());
        // الساعة الحالية والسابقة، والتالية لفرق ساعة الجهاز عند تغيّر الساعة.
        for (var window = now + 1; window >= now - 1; window--)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Of(secret, token, window)), given)) return true;
        }
        return false;
    }

    private static long Window(DateTime utcNow) => new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds() / 3600;

    private static string Of(byte[] secret, string token, long window) =>
        Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes($"counter:{token}:h{window}")), 0, 5).ToLowerInvariant();
}

/// <summary>
/// المفتاح السري لكل شركة. الموقع العام يولّده ويحفظه، وجهاز الفرع يحفظ نسخته حين يستلمها مع نشر رمز النقطة،
/// فيبقى قادراً على التحقق والإنترنت مقطوع. الملف في App_Data (دائم بين الإصدارات).
/// </summary>
public sealed class MembershipCodeSecrets
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly Dictionary<Guid, Entry> _entries;
    // رموز موقّعة استُعملت (عند هذا الجهاز، أو عند الموقع لكل الأجهزة): مسح واحد لكل رمز.
    private readonly ConcurrentDictionary<string, DateTime> _used = new();

    public static readonly TimeSpan UsedMemory = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LegacyWindow = TimeSpan.FromHours(24);

    public MembershipCodeSecrets(IHostEnvironment environment)
        : this(Path.Combine(environment.ContentRootPath, "App_Data"))
    {
    }

    public MembershipCodeSecrets(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "membership-code-secrets.json");
        _entries = Load();
    }

    public byte[]? Find(Guid? businessId)
    {
        if (businessId is not Guid business || business == Guid.Empty) return null;
        lock (_gate)
        {
            return _entries.TryGetValue(business, out var entry) ? Decode(entry.Secret) : null;
        }
    }

    /// <summary>الموقع العام: مفتاح الشركة، يُولَّد عند أول طلب.</summary>
    public byte[]? GetOrCreate(Guid? businessId)
    {
        if (businessId is not Guid business || business == Guid.Empty) return null;
        lock (_gate)
        {
            if (_entries.TryGetValue(business, out var entry) && Decode(entry.Secret) is byte[] known) return known;
            var secret = RandomNumberGenerator.GetBytes(32);
            entry ??= new Entry();
            entry.Secret = Convert.ToBase64String(secret);
            _entries[business] = entry;
            Write();
            return secret;
        }
    }

    /// <summary>جهاز الفرع: يحفظ ما سلّمه الموقع.</summary>
    public void Remember(Guid? businessId, string? encoded)
    {
        if (businessId is not Guid business || business == Guid.Empty || Decode(encoded) is null) return;
        lock (_gate)
        {
            if (_entries.TryGetValue(business, out var entry) && entry.Secret == encoded) return;
            entry ??= new Entry();
            entry.Secret = encoded;
            _entries[business] = entry;
            Write();
        }
    }

    /// <summary>الموقع العام: جهاز فرع نشر رمز نقطته. signed = برنامجه يعرف الرمز الموقّع.</summary>
    public void MarkBranch(Guid businessId, bool signed, DateTime utcNow)
    {
        if (businessId == Guid.Empty) return;
        lock (_gate)
        {
            if (!_entries.TryGetValue(businessId, out var entry)) _entries[businessId] = entry = new Entry();
            var last = signed ? entry.SignedAtUtc : entry.LegacyAtUtc;
            if (signed) entry.SignedAtUtc = utcNow;
            else entry.LegacyAtUtc = utcNow;
            // الملف يُكتب مرة في الساعة لكل نوع: يكفي ليبقى القرار بعد إعادة تشغيل الموقع.
            if (last is null || utcNow - last.Value > TimeSpan.FromHours(1)) Write();
        }
    }

    /// <summary>
    /// مفتاح التوقيع إن كانت أجهزة الشركة محدَّثة: جهاز بنسخة قديمة نشر خلال آخر 24 ساعة لا يقرأ الرمز الموقّع،
    /// فيبقى الرمز العادي (يُتحقق منه عند الموقع) حتى يُحدَّث.
    /// </summary>
    public byte[]? Signing(Guid? businessId, DateTime utcNow)
    {
        if (businessId is not Guid business) return null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(business, out var entry) || entry.SignedAtUtc is null) return null;
            if (entry.LegacyAtUtc is DateTime legacy && utcNow - legacy < LegacyWindow) return null;
            return Decode(entry.Secret);
        }
    }

    /// <summary>يسجّل استعمال الرمز. false إن كان استُعمل من قبل.</summary>
    public bool Use(string code, DateTime utcNow)
    {
        if (_used.Count > 5000)
        {
            foreach (var old in _used.Where(item => utcNow - item.Value > UsedMemory).Select(item => item.Key).ToArray()) _used.TryRemove(old, out _);
        }
        if (_used.TryGetValue(code, out var at) && utcNow - at <= UsedMemory) return false;
        _used[code] = utcNow;
        return true;
    }

    private static byte[]? Decode(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > 100) return null;
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            return bytes.Length >= 16 ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private Dictionary<Guid, Entry> Load()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<Guid, Entry>>(File.ReadAllText(_path)) ?? [] : [];
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Write()
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_entries));
        File.Move(temporary, _path, true);
    }

    private sealed class Entry
    {
        public string? Secret { get; set; }
        public DateTime? SignedAtUtc { get; set; }
        public DateTime? LegacyAtUtc { get; set; }
    }
}

/// <summary>أيقونة الشركة لبطاقة العضوية المثبتة على هاتف الزبون: صورتان PNG (192 و512) ورقم نسخة يتغير مع كل رفع.</summary>
public sealed record MembershipCardIcon(string Version, byte[] Png192, byte[] Png512)
{
    public const int MaxBytes = 500_000;
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>PNG مربع بالمقاس المطلوب (يُقرأ من ترويسة الملف)، وإلا false.</summary>
    public static bool IsPng(byte[]? bytes, int size)
    {
        if (bytes is null || bytes.Length < 33 || bytes.Length > MaxBytes || !bytes.AsSpan(0, 8).SequenceEqual(Signature)) return false;
        if (!bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return false;
        var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        return width == size && height == size;
    }

    public static MembershipCardIcon? From(byte[]? png192, byte[]? png512)
    {
        if (!IsPng(png192, 192) || !IsPng(png512, 512)) return null;
        var version = Convert.ToHexString(SHA256.HashData(png512!))[..16].ToLowerInvariant();
        return new MembershipCardIcon(version, png192!, png512!);
    }

    public static bool IsVersion(string? value) => value is { Length: 16 } && value.All(char.IsAsciiHexDigitLower);
}

/// <summary>الموقع العام: أيقونات الشركات كما نشرتها أجهزة فروعها، في App_Data/membership-card-icons.</summary>
public sealed class MembershipCardIconStore
{
    private readonly string _directory;
    private readonly ConcurrentDictionary<Guid, string> _versions = new();

    public MembershipCardIconStore(IHostEnvironment environment)
        : this(Path.Combine(environment.ContentRootPath, "App_Data"))
    {
    }

    public MembershipCardIconStore(string directory)
    {
        _directory = Path.Combine(directory, "membership-card-icons");
        Directory.CreateDirectory(_directory);
    }

    public string? Version(Guid? businessId)
    {
        if (businessId is not Guid business || business == Guid.Empty) return null;
        if (_versions.TryGetValue(business, out var known)) return known.Length == 0 ? null : known;
        string? version = null;
        try
        {
            var path = PathOf(business, "version");
            if (File.Exists(path) && File.ReadAllText(path).Trim() is var text && MembershipCardIcon.IsVersion(text)) version = text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            version = null;
        }
        _versions[business] = version ?? "";
        return version;
    }

    public void Save(Guid businessId, MembershipCardIcon? icon)
    {
        if (businessId == Guid.Empty) return;
        if (icon is null)
        {
            foreach (var name in new[] { "version", "192", "512" })
            {
                File.Delete(PathOf(businessId, name));
            }
            _versions[businessId] = "";
            return;
        }
        File.WriteAllBytes(PathOf(businessId, "192"), icon.Png192);
        File.WriteAllBytes(PathOf(businessId, "512"), icon.Png512);
        File.WriteAllText(PathOf(businessId, "version"), icon.Version);
        _versions[businessId] = icon.Version;
    }

    public byte[]? Read(Guid businessId, int size)
    {
        if (size is not (192 or 512) || Version(businessId) is null) return null;
        try
        {
            var path = PathOf(businessId, size.ToString());
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string PathOf(Guid businessId, string name) => Path.Combine(_directory, $"{businessId:N}-{name}" + (name == "version" ? ".txt" : ".png"));
}

/// <summary>
/// «ترقية القدامى» (المالك، 19 ديسمبر 2026): عضو مربوط بحساب Google/Apple مسح رمز النقطة بالطريقة المعتادة
/// وتحقق منه جهاز الفرع، فينشر الفرع للموقع اسمه وتصنيفه. الموقع يعرض عليه «فعّل البصمة وثبّت بطاقتك»، والبطاقة
/// الجديدة تُربط بزبونه نفسه عبر حسابه القديم دون تدخل البائع.
/// </summary>
public sealed record MembershipMemberFace(Guid BusinessId, string Provider, string Subject, string? Name, string? Phone, string? Tier, bool HasCard);

/// <summary>بطاقة أُنشئت بالترقية وتنتظر أن يربطها جهاز فرع بزبون الحساب القديم.</summary>
public sealed record MembershipCardUpgrade(string Number, string? Name, string? Phone, string ViaProvider, string ViaSubject);

/// <summary>الموقع العام، في الذاكرة: الأعضاء الذين تحقق منهم فرع للتو (30 دقيقة)، وبطاقات الترقية التي لم تُسلَّم بعد.</summary>
public sealed class MembershipUpgrades
{
    public static readonly TimeSpan FaceLifetime = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, (MembershipMemberFace Face, DateTime At)> _faces = new();
    private readonly object _gate = new();
    private readonly List<(Guid BusinessId, MembershipCardUpgrade Upgrade, DateTime At)> _pending = [];

    public void Remember(MembershipMemberFace face, DateTime utcNow)
    {
        if (face.BusinessId == Guid.Empty || string.IsNullOrWhiteSpace(face.Provider) || string.IsNullOrWhiteSpace(face.Subject)) return;
        if (_faces.Count > 5000)
        {
            foreach (var old in _faces.Where(item => utcNow - item.Value.At > FaceLifetime).Select(item => item.Key).ToArray()) _faces.TryRemove(old, out _);
        }
        _faces[Key(face.Provider, face.Subject)] = (face, utcNow);
    }

    public MembershipMemberFace? Find(string? provider, string? subject, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(subject)) return null;
        return _faces.TryGetValue(Key(provider, subject), out var entry) && utcNow - entry.At <= FaceLifetime ? entry.Face : null;
    }

    /// <summary>صار للعضو بطاقة: لا يُعرض عليه التفعيل ثانية.</summary>
    public void MarkCard(string provider, string subject)
    {
        var key = Key(provider, subject);
        if (_faces.TryGetValue(key, out var entry)) _faces[key] = (entry.Face with { HasCard = true }, entry.At);
    }

    public void Queue(Guid businessId, MembershipCardUpgrade upgrade, DateTime utcNow)
    {
        lock (_gate)
        {
            _pending.RemoveAll(item => utcNow - item.At > TimeSpan.FromHours(12) || item.Upgrade.Number == upgrade.Number);
            _pending.Add((businessId, upgrade, utcNow));
        }
    }

    /// <summary>ما ينتظر هذه الشركة، ويُحذف (يُسلَّم مرة؛ إن ضاع رُبطت البطاقة عند أول مسح لها).</summary>
    public IReadOnlyList<MembershipCardUpgrade> Take(Guid? businessId)
    {
        if (businessId is not Guid business || business == Guid.Empty) return [];
        lock (_gate)
        {
            if (_pending.Count == 0) return [];
            var taken = _pending.Where(item => item.BusinessId == business).Select(item => item.Upgrade).ToArray();
            if (taken.Length > 0) _pending.RemoveAll(item => item.BusinessId == business);
            return taken;
        }
    }

    private static string Key(string provider, string subject) => provider + "|" + subject;
}
