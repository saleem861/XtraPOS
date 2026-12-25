using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Customers;

namespace XtraPOS.Api.CentralHost;

public sealed record StaffEntryStarted(Guid Id, string Code, string Link, DateTime ExpiresAtUtc);

/// <param name="Status">Pending، أو Verified، أو NoNumber (أخفى واتساب الرقم)، أو Mismatch (أُرسلت من رقم غير المكتوب).</param>
public sealed record StaffEntryView(string Status, string Phone);

/// <summary>
/// دخول الموظف من الموبايل برسالة واتساب منه (المالك 26 ديسمبر 2026): يكتب رقمه، فيفتح واتسابه برسالة جاهزة فيها كود،
/// ووصولها من ميتا يثبت الرقم. منفصل عن أكواد الزبائن (VP-)، فلا يملأ أحدهما مكان الآخر.
/// المعرّف يبقى في الهاتف الذي بدأ الدخول ولا يظهر في الرسالة: من رأى الرسالة لا يدخل بها.
/// </summary>
public sealed partial class StaffPhoneEntries
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxOpen = 5000;
    /// <summary>موظفو المحل قد يكونون خلف عنوان إنترنت واحد.</summary>
    public const int MaxOpenPerAddress = 30;
    public const string Prefix = "VS-";
    public const string Expired = "انتهت مهلة الدخول. ابدأ من جديد.";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];

    /// <summary>null: طلبات كثيرة مفتوحة الآن.</summary>
    public StaffEntryStarted? Start(string phoneLocal, string businessNumber, string? address, DateTime utcNow)
    {
        lock (_gate)
        {
            foreach (var old in _entries.Where(pair => pair.Value.ExpiresAtUtc <= utcNow).Select(pair => pair.Key).ToList()) _entries.Remove(old);
            if (_entries.Count >= MaxOpen || _entries.Values.Count(entry => entry.Address == address) >= MaxOpenPerAddress) return null;
            string code;
            do
            {
                code = Prefix + RandomNumberGenerator.GetString(Alphabet, 8);
            }
            while (_entries.Values.Any(entry => entry.Code == code));
            var id = new Guid(RandomNumberGenerator.GetBytes(16));
            _entries[id] = new Entry(phoneLocal, code, address) { ExpiresAtUtc = utcNow.Add(Lifetime) };
            return new StaffEntryStarted(id, code, Link(businessNumber, code), utcNow.Add(Lifetime));
        }
    }

    /// <summary>أول رسالة تحمل الكود تحسمه، ولا يُقبل بعدها غيرها.</summary>
    public bool Receive(WhatsAppInboundMessage message, DateTime utcNow)
    {
        if (CodeIn(message.Text) is not string code) return false;
        lock (_gate)
        {
            var entry = _entries.Values.FirstOrDefault(item => item.Code == code && item.ExpiresAtUtc > utcNow);
            if (entry is null || entry.Status is not ("Pending" or "NoNumber")) return false;
            if (message.From is null)
            {
                entry.Status = "NoNumber";
                return false;
            }

            entry.Status = WhatsAppPhoneForms.For(message.From).Local == entry.PhoneLocal ? "Verified" : "Mismatch";
            // وقت لاختيار الفرع وإكمال الدخول.
            entry.ExpiresAtUtc = utcNow.Add(Lifetime);
            return entry.Status == "Verified";
        }
    }

    public StaffEntryView? Read(Guid id, DateTime utcNow)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(id, out var entry) && entry.ExpiresAtUtc > utcNow ? new StaffEntryView(entry.Status, entry.PhoneLocal) : null;
        }
    }

    /// <summary>البحث عن شركات الموظف مرة واحدة لكل دخول: إعادة السؤال تعيد الجواب نفسه. تعذر البحث يُعاد.</summary>
    public async Task<object> OnceAsync(Guid id, Func<Task<object>> work)
    {
        Task<object> found;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) throw new CentralHostException(Expired, StatusCodes.Status410Gone);
            if (entry.Found is null or { IsFaulted: true } or { IsCanceled: true }) entry.Found = work();
            found = entry.Found;
        }

        return await found;
    }

    /// <summary>كل رسالة لدخول واحد. false: استُعمل قبل هذا أو انتهى.</summary>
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

    /// <summary>النص يقول صراحة إنها رسالة دخول، فلا يرسلها موظف طلبها منه غيره.</summary>
    public static string Link(string businessNumber, string code) =>
        $"https://wa.me/{businessNumber}?text={Uri.EscapeDataString($"دخول موظف إلى VellPOS {code}\nلا ترسلها إن طلبها منك شخص آخر.")}";

    [GeneratedRegex(@"\bVS-([A-HJ-NP-Z2-9]{8})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    private sealed class Entry(string phoneLocal, string code, string? address)
    {
        public string PhoneLocal { get; } = phoneLocal;
        public string Code { get; } = code;
        public string? Address { get; } = address;
        public DateTime ExpiresAtUtc { get; set; }
        public string Status { get; set; } = "Pending";
        public Task<object>? Found { get; set; }
    }
}

public static class StaffPhones
{
    /// <summary>
    /// الموظف الفعال صاحب الموبايل على مركز الشركة: من «رقم الموبايل» في بطاقته، وإلا من رقم الموظف إن كان هو نفسه رقم موبايل
    /// ولم يُسجَّل له موبايل آخر. أكثر من موظف ← null.
    /// </summary>
    public static async Task<Guid?> FindAsync(SqlConnection central, string phoneLocal, CancellationToken cancellationToken)
    {
        var recorded = await CentralHostIdentity.TableExistsAsync(central, "dbo.UserMobilePhones", cancellationToken);
        if (recorded)
        {
            var owners = await ReadAsync(
                "SELECT TOP (2) u.UserID FROM dbo.UserMobilePhones AS p JOIN dbo.Users AS u ON u.UserID = p.UserID WHERE p.Phone = @phone AND u.IsActive = 1;");
            if (owners.Count == 1) return owners[0];
        }

        if (!phoneLocal.StartsWith("05", StringComparison.Ordinal)) return null;
        var numbered = await ReadAsync(
            $"""
            SELECT TOP (2) u.UserID FROM dbo.Users AS u
            WHERE u.EmployeeNumber = @phone AND u.IsActive = 1
              {(recorded ? "AND NOT EXISTS (SELECT 1 FROM dbo.UserMobilePhones AS p WHERE p.UserID = u.UserID)" : "")};
            """);
        return numbered.Count == 1 ? numbered[0] : null;

        async Task<List<Guid>> ReadAsync(string sql)
        {
            await using var command = new SqlCommand(sql, central);
            command.Parameters.AddWithValue("@phone", phoneLocal);
            var found = new List<Guid>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) found.Add(reader.GetGuid(0));
            return found;
        }
    }
}
