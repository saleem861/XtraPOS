using System.Collections.Concurrent;
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;

namespace XtraPOS.Api.Membership;

/// <summary>
/// «العضوية بالبصمة» (المالك، 18 ديسمبر 2026): الزبون يفعّل بطاقته بلمسة بصمة (passkey) فيُحفظ مفتاحه في حساب
/// Google أو Apple وينتقل معه إلى هاتفه الجديد. في كل زيارة يفتح بطاقته بالبصمة فيظهر رمز متغير صالح دقيقة
/// واحدة ولمسح واحد، يمسحه البائع فيدخل الزبون. صورة الرمز لا تنفع أحداً بعد دقيقة أو بعد مسحه.
/// هنا التحقق من WebAuthn (ES256، بلا شهادة جهاز)، بلا مكتبات خارجية.
/// </summary>
public static class MembershipPasskey
{
    public const byte UserPresent = 0x01;
    public const byte UserVerified = 0x04;
    public const byte AttestedData = 0x40;

    public sealed record Registered(string CredentialId, byte[] PublicKey, uint SignCount);

    public static byte[] RpIdHash(string rpId) => SHA256.HashData(Encoding.UTF8.GetBytes(rpId));

    /// <summary>اسم الموقع الذي يُربط به المفتاح: اسم المضيف بلا منفذ.</summary>
    public static string RpId(string origin) => new Uri(origin).Host;

    /// <summary>
    /// يتحقق من ردّ المتصفح على navigator.credentials.create ويعيد المفتاح العام (SubjectPublicKeyInfo) ومعرّفه.
    /// null إن لم يطابق التحدي أو الموقع أو لم تُلمس البصمة.
    /// </summary>
    public static Registered? VerifyRegistration(byte[]? clientDataJson, byte[]? attestationObject, byte[] challenge, string origin)
    {
        if (!ClientData(clientDataJson, "webauthn.create", challenge, origin)) return null;
        try
        {
            byte[]? authData = null;
            var reader = new CborReader(attestationObject, CborConformanceMode.Lax);
            var count = reader.ReadStartMap();
            for (var index = 0; count is null ? reader.PeekState() != CborReaderState.EndMap : index < count; index++)
            {
                var key = reader.ReadTextString();
                if (key == "authData") authData = reader.ReadByteString();
                else reader.SkipValue();
            }
            if (authData is null || authData.Length < 37 + 18) return null;
            if (!authData.AsSpan(0, 32).SequenceEqual(RpIdHash(RpId(origin)))) return null;
            var flags = authData[32];
            if ((flags & UserPresent) == 0 || (flags & UserVerified) == 0 || (flags & AttestedData) == 0) return null;
            var signCount = ReadUInt32(authData.AsSpan(33, 4));
            var idLength = (authData[53] << 8) | authData[54];
            if (idLength is < 1 or > 1023 || authData.Length < 55 + idLength + 10) return null;
            var credentialId = authData.AsSpan(55, idLength).ToArray();
            var key2 = CosePublicKey(authData.AsMemory(55 + idLength));
            return key2 is null ? null : new Registered(WebEncoders.Base64UrlEncode(credentialId), key2, signCount);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or ArgumentException or CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>يتحقق من ردّ navigator.credentials.get بالمفتاح العام المحفوظ. يعيد عدّاد التوقيع، أو null إن فشل.</summary>
    public static uint? VerifyAssertion(byte[]? clientDataJson, byte[]? authenticatorData, byte[]? signature, byte[] publicKey, byte[] challenge, string origin)
    {
        if (!ClientData(clientDataJson, "webauthn.get", challenge, origin)) return null;
        if (authenticatorData is null || authenticatorData.Length < 37 || signature is null || signature.Length is < 8 or > 200) return null;
        if (!authenticatorData.AsSpan(0, 32).SequenceEqual(RpIdHash(RpId(origin)))) return null;
        var flags = authenticatorData[32];
        if ((flags & UserPresent) == 0 || (flags & UserVerified) == 0) return null;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            var signed = new byte[authenticatorData.Length + 32];
            authenticatorData.CopyTo(signed, 0);
            SHA256.HashData(clientDataJson!).CopyTo(signed, authenticatorData.Length);
            return key.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
                ? ReadUInt32(authenticatorData.AsSpan(33, 4))
                : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static bool ClientData(byte[]? clientDataJson, string type, byte[] challenge, string origin)
    {
        if (clientDataJson is null || clientDataJson.Length is < 20 or > 4000) return false;
        try
        {
            using var document = JsonDocument.Parse(clientDataJson);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() != type) return false;
            if (!string.Equals(root.GetProperty("origin").GetString(), origin, StringComparison.OrdinalIgnoreCase)) return false;
            if (root.TryGetProperty("crossOrigin", out var cross) && cross.ValueKind == JsonValueKind.True) return false;
            var sent = WebEncoders.Base64UrlDecode(root.GetProperty("challenge").GetString() ?? "");
            return CryptographicOperations.FixedTimeEquals(sent, challenge);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>مفتاح COSE من نوع EC2 / P-256 / ES256 فقط (ما تصدره هواتف Android و iPhone).</summary>
    private static byte[]? CosePublicKey(ReadOnlyMemory<byte> cose)
    {
        var reader = new CborReader(cose, CborConformanceMode.Lax, allowMultipleRootLevelValues: true);
        var count = reader.ReadStartMap();
        long keyType = 0, algorithm = 0, curve = 0;
        byte[]? x = null, y = null;
        for (var index = 0; count is null ? reader.PeekState() != CborReaderState.EndMap : index < count; index++)
        {
            if (reader.PeekState() is not (CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger))
            {
                reader.SkipValue();
                reader.SkipValue();
                continue;
            }
            switch (reader.ReadInt64())
            {
                case 1: keyType = reader.ReadInt64(); break;
                case 3: algorithm = reader.ReadInt64(); break;
                case -1: curve = reader.ReadInt64(); break;
                case -2: x = reader.ReadByteString(); break;
                case -3: y = reader.ReadByteString(); break;
                default: reader.SkipValue(); break;
            }
        }
        if (keyType != 2 || algorithm != -7 || curve != 1 || x is not { Length: 32 } || y is not { Length: 32 }) return null;
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
        return key.ExportSubjectPublicKeyInfo();
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes) => (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
}

/// <summary>
/// الرمز المتغير الذي يظهر على هاتف الزبون بعد لمس البصمة: 16 رقماً (9945 + 11 عشوائياً + Luhn)، أرقام فقط حتى
/// يكتبه قارئ الباركود صحيحاً مهما كانت لغة لوحة المفاتيح. صالح دقيقة واحدة ولمسح واحد.
/// </summary>
public static class MembershipLiveCode
{
    public const string Prefix = "9945";
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    public static string New() => MembershipWalletCard.NewNumber(Prefix);

    public static string? Normalize(string? scanned) => MembershipWalletCard.Normalize(scanned, Prefix);
}

/// <summary>
/// مفاتيح البصمة والرموز المتغيرة على الموقع العام (الذي يفتحه هاتف الزبون). المفاتيح في ملف دائم بجانب ملف
/// الوسيط (App_Data مشترك بين الإصدارات)، والرموز في الذاكرة لأنها تعيش دقيقة.
/// </summary>
public sealed class MembershipPasskeyStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly string _path;
    private readonly List<Entry> _entries;
    private readonly ConcurrentDictionary<string, (string Number, DateTime ExpiresAtUtc, string? Short, Guid? BusinessId)> _codes = new();

    public MembershipPasskeyStore(IHostEnvironment environment)
        : this(Path.Combine(environment.ContentRootPath, "App_Data"))
    {
    }

    public MembershipPasskeyStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "membership-passkeys.json");
        _entries = Load();
    }

    public sealed record Passkey(string CredentialId, byte[] PublicKey, uint SignCount, MembershipWalletCardFace Face, Guid? BusinessId, string? Tier);

    /// <param name="tier">تصنيف الزبون كما عرفه البائع (لا النص الافتراضي)، ليُعاد رسم البطاقة بتصميم جديد.</param>
    /// <param name="viaProvider">ترقية عضو قديم: حسابه (Google/Apple) الذي تُربط البطاقة بزبونه.</param>
    public void Save(MembershipPasskey.Registered registered, MembershipWalletCardFace face, DateTime utcNow, Guid? businessId = null, string? tier = null, string? viaProvider = null, string? viaSubject = null)
    {
        lock (_gate)
        {
            _entries.RemoveAll(item => item.Id == registered.CredentialId);
            _entries.Add(new Entry
            {
                Id = registered.CredentialId,
                Key = Convert.ToBase64String(registered.PublicKey),
                Count = registered.SignCount,
                Face = face,
                BusinessId = businessId,
                Tier = tier,
                ViaProvider = viaProvider,
                ViaSubject = viaSubject,
                CreatedAtUtc = utcNow,
                UsedAtUtc = utcNow,
            });
            Write();
        }
    }

    // ---- «التفعيل بكلمة السر» (المالك، 19 ديسمبر 2026): لهاتف بصمته معطلة أو متصفحه يرفضها.
    // البطاقة تُحفظ بمعرّف عشوائي يبقى في هاتف صاحبها، ومعه تجزئة كلمة السر (PBKDF2). فتحها يحتاج الاثنين معاً.

    public const string PasswordPrefix = "pw-";
    public const int PasswordMinLength = 4;
    public const int PasswordMaxLength = 64;
    public const int PasswordMaxWrong = 5;
    public static readonly TimeSpan PasswordLock = TimeSpan.FromMinutes(15);
    private const int PasswordRounds = 100_000;
    private readonly Dictionary<string, (int Wrong, DateTime SinceUtc)> _wrong = new();

    public static bool PasswordAcceptable(string? password) =>
        password is { Length: >= PasswordMinLength and <= PasswordMaxLength } && !string.IsNullOrWhiteSpace(password);

    private static string HashPassword(string password, byte[] salt) =>
        Convert.ToBase64String(salt) + "." + Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordRounds, HashAlgorithmName.SHA256, 32));

    /// <summary>يحفظ بطاقة تُفتح بكلمة سر ويعيد معرّفها الذي يحتفظ به الهاتف.</summary>
    public string SavePassword(string password, MembershipWalletCardFace face, DateTime utcNow, Guid? businessId = null, string? tier = null, string? viaProvider = null, string? viaSubject = null)
    {
        var id = PasswordPrefix + Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(18));
        lock (_gate)
        {
            _entries.Add(new Entry
            {
                Id = id,
                Secret = HashPassword(password, RandomNumberGenerator.GetBytes(16)),
                Face = face,
                BusinessId = businessId,
                Tier = tier,
                ViaProvider = viaProvider,
                ViaSubject = viaSubject,
                CreatedAtUtc = utcNow,
                UsedAtUtc = utcNow,
            });
            Write();
        }
        return id;
    }

    /// <summary>
    /// بطاقة هذا المعرّف إن صحت كلمة السر. خمس محاولات خاطئة تقفل المعرّف ربع ساعة (locked)، فلا تُخمَّن كلمة السر.
    /// </summary>
    public Passkey? CheckPassword(string? id, string? password, DateTime utcNow, out bool locked)
    {
        locked = false;
        if (string.IsNullOrWhiteSpace(id) || id.Length > 80 || !id.StartsWith(PasswordPrefix, StringComparison.Ordinal) || password is null || password.Length > PasswordMaxLength) return null;
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(item => item.Id == id);
            if (entry?.Face is null || string.IsNullOrEmpty(entry.Secret)) return null;
            if (_wrong.TryGetValue(id, out var seen) && utcNow - seen.SinceUtc >= PasswordLock) _wrong.Remove(id);
            if (_wrong.TryGetValue(id, out seen) && seen.Wrong >= PasswordMaxWrong)
            {
                locked = true;
                return null;
            }
            var parts = entry.Secret.Split('.');
            var right = parts.Length == 2 && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(HashPassword(password, Convert.FromBase64String(parts[0]))),
                System.Text.Encoding.ASCII.GetBytes(entry.Secret));
            if (!right)
            {
                _wrong[id] = _wrong.TryGetValue(id, out seen) ? (seen.Wrong + 1, seen.SinceUtc) : (1, utcNow);
                locked = _wrong[id].Wrong >= PasswordMaxWrong;
                return null;
            }
            _wrong.Remove(id);
            var write = entry.UsedAtUtc.Date != utcNow.Date;
            entry.UsedAtUtc = utcNow;
            if (write) Write();
            return new Passkey(entry.Id, [], entry.Count, entry.Face, entry.BusinessId, entry.Tier);
        }
    }

    public Passkey? Find(string? credentialId)
    {
        if (string.IsNullOrWhiteSpace(credentialId) || credentialId.Length > 1400) return null;
        lock (_gate)
        {
            // بطاقة بكلمة سر لا مفتاح بصمة لها: لا تُفتح من مسار البصمة.
            var entry = _entries.FirstOrDefault(item => item.Id == credentialId && string.IsNullOrEmpty(item.Secret));
            return entry?.Face is null ? null : new Passkey(entry.Id, Convert.FromBase64String(entry.Key), entry.Count, entry.Face, entry.BusinessId, entry.Tier);
        }
    }

    public void Used(string credentialId, uint signCount, DateTime utcNow)
    {
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(item => item.Id == credentialId);
            if (entry is null) return;
            entry.Count = Math.Max(entry.Count, signCount);
            // الكتابة على القرص مرة في اليوم لكل مفتاح تكفي لمعرفة آخر استعمال.
            var write = entry.UsedAtUtc.Date != utcNow.Date;
            entry.UsedAtUtc = utcNow;
            if (write) Write();
        }
    }

    /// <summary>بطاقة أُنشئت بالترقية: حساب صاحبها القديم، ليربطها جهاز الفرع بزبونه عند أول مسح.</summary>
    public MembershipWalletCardInfo? CardInfo(string? number)
    {
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(item => item.Face?.Number == number);
            return entry?.Face is null ? null : new MembershipWalletCardInfo(entry.Face.Number, MembershipWalletCard.KnownName(entry.Face.Name), entry.Face.Phone) { ViaProvider = entry.ViaProvider, ViaSubject = entry.ViaSubject };
        }
    }

    public bool HasUpgrade(string? provider, string? subject)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(subject)) return false;
        lock (_gate)
        {
            return _entries.Any(item => item.ViaProvider == provider && item.ViaSubject == subject);
        }
    }

    /// <summary>حد المتصفحات (Chromium) لقائمة المفاتيح المستثناة في طلب واحد.</summary>
    public const int KnownCredentialLimit = 64;

    /// <summary>
    /// مفاتيح بصمة الشركة، الأحدث استعمالاً أولاً: الهاتف الذي يحمل أحدها يرفض إنشاء بطاقة ثانية فتُفتح بطاقته.
    /// (22 ديسمبر 2026: iPhone يفتح الرمز بلا تخزين الصفحة السابق، فلا يبقى فيه ما يدل على البطاقة إلا مفتاح البصمة.)
    /// </summary>
    public string[] KnownCredentials(Guid? businessId)
    {
        if (businessId is null) return [];
        lock (_gate)
        {
            return _entries
                .Where(item => item.BusinessId == businessId && item.Face is not null && string.IsNullOrEmpty(item.Secret))
                .OrderByDescending(item => item.UsedAtUtc)
                .Take(KnownCredentialLimit)
                .Select(item => item.Id)
                .ToArray();
        }
    }

    public bool HasPasskey(string? number)
    {
        lock (_gate)
        {
            return _entries.Any(item => item.Face?.Number == number);
        }
    }

    /// <summary>
    /// رمز جديد لبطاقة فُتحت بالبصمة. الرمز السابق للبطاقة نفسها يُلغى. معه رقم قصير من 4 خانات (1000 إلى 9999،
    /// فريد بين رموز الشركة الحية) يكتبه البائع بيده إن لم يكن عنده قارئ يقرأ من الشاشة؛ null إن لم تُعرف الشركة.
    /// </summary>
    public (string Code, string? Short) NewCode(string number, DateTime utcNow, Guid? businessId = null)
    {
        lock (_gate)
        {
            foreach (var old in _codes.Where(item => item.Value.Number == number || item.Value.ExpiresAtUtc <= utcNow).Select(item => item.Key).ToArray())
            {
                _codes.TryRemove(old, out _);
            }
            string? brief = null;
            if (businessId is Guid business && business != Guid.Empty)
            {
                var taken = _codes.Values.Where(item => item.BusinessId == business).Select(item => item.Short).ToHashSet();
                for (var attempt = 0; attempt < 50 && brief is null; attempt++)
                {
                    var candidate = RandomNumberGenerator.GetInt32(1000, 10000).ToString();
                    if (!taken.Contains(candidate)) brief = candidate;
                }
            }
            string code;
            do
            {
                code = MembershipLiveCode.New();
            }
            while (!_codes.TryAdd(code, (number, utcNow + MembershipLiveCode.Lifetime, brief, businessId)));
            return (code, brief);
        }
    }

    /// <summary>البائع مسح الرمز: يعيد رقم البطاقة ويحذف الرمز (مسح واحد فقط). null للمنتهي أو المستعمل أو المجهول.</summary>
    public string? Redeem(string? code, DateTime utcNow)
    {
        var clean = MembershipLiveCode.Normalize(code);
        if (clean is null || !_codes.TryRemove(clean, out var entry)) return null;
        // مهلة 10 ثوانٍ فوق الدقيقة لفرق الساعة وزمن المسح.
        return entry.ExpiresAtUtc.AddSeconds(10) > utcNow ? entry.Number : null;
    }

    /// <summary>
    /// البائع كتب الخانات الأربع («إدخال OTP»): تُقبل فقط لبطاقات شركته، ولمرة واحدة. بعد 8 محاولات خاطئة في
    /// 5 دقائق تُرفض محاولات الشركة حتى تنقضي المهلة، فلا يُخمَّن الرقم.
    /// </summary>
    public string? RedeemShort(string? brief, Guid businessId, DateTime utcNow)
    {
        if (brief is not { Length: 4 } || businessId == Guid.Empty) return null;
        lock (_gate)
        {
            if (_misses.TryGetValue(businessId, out var missed) && utcNow - missed.Start < MissWindow && missed.Count >= MaxMisses) return null;
            var found = _codes.FirstOrDefault(item => item.Value.BusinessId == businessId && item.Value.Short == brief && item.Value.ExpiresAtUtc.AddSeconds(10) > utcNow);
            if (found.Key is null)
            {
                _misses[businessId] = _misses.TryGetValue(businessId, out var seen) && utcNow - seen.Start < MissWindow ? (seen.Start, seen.Count + 1) : (utcNow, 1);
                return null;
            }
            _codes.TryRemove(found.Key, out _);
            return found.Value.Number;
        }
    }

    private const int MaxMisses = 8;
    private static readonly TimeSpan MissWindow = TimeSpan.FromMinutes(5);
    private readonly Dictionary<Guid, (DateTime Start, int Count)> _misses = [];

    private List<Entry> Load()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_path), Json) ?? [] : [];
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Write()
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_entries, Json));
        File.Move(temporary, _path, true);
    }

    private sealed class Entry
    {
        public string Id { get; set; } = "";
        public string Key { get; set; } = "";
        /// <summary>بطاقة بكلمة سر: الملح والتجزئة (لا مفتاح بصمة لها).</summary>
        public string? Secret { get; set; }
        public uint Count { get; set; }
        public MembershipWalletCardFace? Face { get; set; }
        public Guid? BusinessId { get; set; }
        public string? Tier { get; set; }
        public string? ViaProvider { get; set; }
        public string? ViaSubject { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UsedAtUtc { get; set; }
    }
}

/// <summary>ما يحمله الهاتف بين طلب التحدي وردّه، وبعد فتح البطاقة ليجدد الرمز: مشفّر ومؤقت، فلا حالة على الخادم.</summary>
public sealed record MembershipPasskeyState(string Purpose, string Challenge, string? Number, string? Token);

public static class MembershipPasskeyStates
{
    private const string Purpose = "XtraPOS.Membership.Passkey.v1";

    public static string Protect(IDataProtectionProvider provider, MembershipPasskeyState state, TimeSpan lifetime) =>
        provider.CreateProtector(Purpose).ToTimeLimitedDataProtector().Protect(JsonSerializer.Serialize(state), lifetime);

    public static MembershipPasskeyState? Unprotect(IDataProtectionProvider provider, string? text, string purpose)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4000) return null;
        try
        {
            var state = JsonSerializer.Deserialize<MembershipPasskeyState>(provider.CreateProtector(Purpose).ToTimeLimitedDataProtector().Unprotect(text));
            return state?.Purpose == purpose ? state : null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
