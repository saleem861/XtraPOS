using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

namespace XtraPOS.Api.Membership;

/// <summary>
/// «بطاقة العضوية في المحفظة» (المالك، 18 ديسمبر 2026): زبون بلا عضوية يمسح رمز QR على شاشة الزبون فتُنشأ له
/// بطاقة تُضاف إلى Google Wallet أو Apple Wallet، وعليها باركود (ليس QR) خاص به. في الزيارة التالية يمسح
/// البائع الباركود بقارئ الباركود فيدخل الزبون.
/// رقم البطاقة أرقام فقط (قارئ الباركود يكتب كلوحة مفاتيح، والحروف تتغير مع لوحة عربية) بصيغة ثابتة:
/// 9944 + 11 رقماً عشوائياً + رقم تحقق Luhn = 16 رقماً. لا يوجد باركود صنف بهذا الطول والبادئة، فإذا مُسحت
/// البطاقة في خانة رقم الصنف يعرف البرنامج أنها زبون لا صنف.
/// </summary>
public static partial class MembershipWalletCard
{
    public const string Provider = "Wallet";
    public const string Prefix = "9944";
    public const int Length = 16;
    public const int MaxName = 60;

    public static string NewNumber(string prefix = Prefix)
    {
        Span<char> digits = stackalloc char[Length];
        prefix.AsSpan().CopyTo(digits);
        for (var index = prefix.Length; index < Length - 1; index++)
        {
            digits[index] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }
        digits[Length - 1] = CheckDigit(digits[..(Length - 1)]);
        return new string(digits);
    }

    public static bool IsNumber(string? value, string prefix = Prefix)
    {
        if (value is not { Length: Length } || !value.StartsWith(prefix, StringComparison.Ordinal)) return false;
        foreach (var item in value)
        {
            if (item is < '0' or > '9') return false;
        }
        return CheckDigit(value.AsSpan(0, Length - 1)) == value[^1];
    }

    /// <summary>ما يكتبه قارئ الباركود قد يحمل فراغات أو أرقاماً عربية؛ يعيد الرقم الصحيح أو null.</summary>
    public static string? Normalize(string? scanned, string prefix = Prefix)
    {
        if (string.IsNullOrWhiteSpace(scanned)) return null;
        Span<char> digits = stackalloc char[Length];
        var count = 0;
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
            if (digit == '\0' || count == Length) return null;
            digits[count++] = digit;
        }
        var number = new string(digits[..count]);
        return IsNumber(number, prefix) ? number : null;
    }

    /// <summary>رقم البطاقة من خاناته الإحدى عشرة العشوائية (كما يحملها الرمز الموقّع).</summary>
    public static string? FromBody(string? body)
    {
        if (body is not { Length: Length - 5 } || body.Any(item => item is < '0' or > '9')) return null;
        var payload = Prefix + body;
        return payload + CheckDigit(payload);
    }

    private static char CheckDigit(ReadOnlySpan<char> payload)
    {
        var sum = 0;
        var doubled = true;
        for (var index = payload.Length - 1; index >= 0; index--)
        {
            var digit = payload[index] - '0';
            if (doubled)
            {
                digit *= 2;
                if (digit > 9) digit -= 9;
            }
            sum += digit;
            doubled = !doubled;
        }
        return (char)('0' + (10 - sum % 10) % 10);
    }

    /// <summary>الرقم كما يُقرأ تحت الباركود: 9944 1234 5678 9012.</summary>
    public static string Spaced(string number) =>
        number.Length == Length ? string.Join(' ', Enumerable.Range(0, 4).Select(part => number.Substring(part * 4, 4))) : number;

    public static string? CleanName(string? value)
    {
        var text = Spaces().Replace((value ?? "").Trim(), " ");
        text = new string(text.Where(item => !char.IsControl(item)).ToArray());
        if (text.Length < 2) return null;
        return text.Length <= MaxName ? text : text[..MaxName];
    }

    /// <summary>
    /// دخول مباشر (المالك، 22 ديسمبر 2026): الزبون لا يكتب اسمه، فبطاقته بهذا الاسم حتى يربطها البائع بزبون.
    /// للبطاقة وحدها: لا يظهر للبائع اسماً ولا يُعبأ في شاشة إضافة زبون.
    /// </summary>
    public const string GuestName = "عضو";

    /// <summary>الاسم الذي كتبه الزبون أو عُرف من البيع، أو null لبطاقة بلا اسم.</summary>
    public static string? KnownName(string? value) => CleanName(value) is string name && name != GuestName ? name : null;

    /// <summary>رقم الجوال اختياري: أرقام فقط (مع + في أوله)، من 7 إلى 15 رقماً، وإلا null.</summary>
    public static string? CleanPhone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length is < 7 or > 15) return null;
        return value.TrimStart().StartsWith('+') ? "+" + digits : digits;
    }

    /// <summary>ما يراه البائع عن بطاقة لم تُربط بزبون بعد، وما يُحفظ وصفاً لها عند الربط.</summary>
    public static string Display(string number, string? name, string? phone)
    {
        var parts = new List<string> { "بطاقة عضوية" };
        if (KnownName(name) is string known) parts.Add(known);
        if (!string.IsNullOrWhiteSpace(phone)) parts.Add(phone.Trim());
        parts.Add("…" + (number.Length > 4 ? number[^4..] : number));
        return string.Join(" · ", parts);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>
/// «تصميم بطاقة العضوية» من الإعدادات (المدير والمشرف): العنوان (اسم الشركة مثل «عالم المدخن»)، السطر الثاني،
/// العنوان/الهاتف، لون الخلفية، وهل يظهر تصنيف الزبون.
/// </summary>
public sealed partial record MembershipCardDesign
{
    public const string DefaultBackground = "#1F3A5F";
    public const string DefaultSubtitle = "بطاقة عضوية";
    public const string DefaultTier = "عضو";

    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public string? Address { get; init; }
    public string? Background { get; init; }
    public bool ShowTier { get; init; } = true;
    /// <summary>لون البطاقة حسب تصنيف الزبون (ذهبي، فضي، برونزي…). لمن لا تصنيف مميزاً له يبقى لون الخلفية.</summary>
    public bool ColorByTier { get; init; } = true;
    /// <summary>التصنيف المكتوب لمن لم يُعرف تصنيفه بعد (زبون جديد مسح رمز الشاشة).</summary>
    public string? DefaultTierText { get; init; }

    public static MembershipCardDesign Clean(MembershipCardDesign? wanted) => new()
    {
        Title = Text(wanted?.Title, 40),
        Subtitle = Text(wanted?.Subtitle, 40),
        Address = Text(wanted?.Address, 120),
        Background = Color(wanted?.Background),
        ShowTier = wanted?.ShowTier ?? true,
        ColorByTier = wanted?.ColorByTier ?? true,
        DefaultTierText = Text(wanted?.DefaultTierText, 30),
    };

    /// <summary>لون التصنيف من اسم التسعيرة (الأسماء ثابتة من PriceTypeNames.sql). null للسعر العادي وغير المعروف.</summary>
    public static string? TierColor(string? tier) => (tier ?? "").Trim() switch
    {
        "ذهبي" => "#9A7400",
        "فضي" => "#5F6B7A",
        "برونزي" => "#8A5A2E",
        "المميز" => "#7A1F3D",
        "الجملة" => "#3D2F73",
        "مستهلك" => "#0F5E5E",
        _ => null,
    };

    public static string? Color(string? value)
    {
        var text = (value ?? "").Trim();
        return Hex().IsMatch(text) ? text.ToUpperInvariant() : null;
    }

    private static string? Text(string? value, int max)
    {
        var text = new string((value ?? "").Where(item => !char.IsControl(item)).ToArray()).Trim();
        if (text.Length == 0) return null;
        return text.Length <= max ? text : text[..max];
    }

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex Hex();
}

/// <summary>كل ما يُكتب على بطاقة واحدة. يُحفظ مشفّراً على هاتف الزبون ليعيد فتح بطاقته دون قاعدة بيانات على الموقع.</summary>
public sealed record MembershipWalletCardFace(
    string Number,
    string Name,
    string? Phone,
    string Title,
    string Subtitle,
    string? Address,
    string Background,
    string? Tier)
{
    public static MembershipWalletCardFace From(string number, string name, string? phone, string? shopName, MembershipCardDesign? design, string? tier)
    {
        var clean = MembershipCardDesign.Clean(design);
        var shownTier = clean.ShowTier ? (string.IsNullOrWhiteSpace(tier) ? clean.DefaultTierText ?? MembershipCardDesign.DefaultTier : tier.Trim()) : null;
        return new MembershipWalletCardFace(
            number,
            name,
            phone,
            clean.Title ?? MembershipShop.Clean(shopName) ?? "بطاقة عضوية",
            clean.Subtitle ?? MembershipCardDesign.DefaultSubtitle,
            clean.Address,
            (clean.ColorByTier ? MembershipCardDesign.TierColor(tier) : null) ?? clean.Background ?? MembershipCardDesign.DefaultBackground,
            shownTier);
    }
}

public static class MembershipWalletTicket
{
    private const string Purpose = "XtraPOS.Membership.WalletCard.v1";

    public static string Protect(IDataProtectionProvider provider, MembershipWalletCardFace face) =>
        provider.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(face));

    public static MembershipWalletCardFace? Unprotect(IDataProtectionProvider provider, string? ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 4000) return null;
        try
        {
            var face = JsonSerializer.Deserialize<MembershipWalletCardFace>(provider.CreateProtector(Purpose).Unprotect(ticket));
            return face is not null && MembershipWalletCard.IsNumber(face.Number) && !string.IsNullOrWhiteSpace(face.Name) ? face : null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
