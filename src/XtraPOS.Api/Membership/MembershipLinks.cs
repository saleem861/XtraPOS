using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Membership;

public static class MembershipLinks
{
    public static string? PhoneOrigin(string? configured, string? pairedServer) =>
        BranchAgentMembershipFile.PhoneOrigin(configured, pairedServer);

    public static string BranchEnrollmentOrigin(string? configured, string? startupServer) =>
        PhoneOrigin(configured, startupServer) ?? BranchAgentMembershipFile.DefaultPhoneOrigin;

    public static string EnrollmentOrigin(string? publicOrigin, string? localBaseUrl, string requestOrigin)
    {
        var phone = PhoneOrigin(publicOrigin, null);
        if (phone is not null) return phone;
        if (IsPhoneReachable(requestOrigin)) return Trim(requestOrigin);
        if (!string.IsNullOrWhiteSpace(localBaseUrl)) return Trim(localBaseUrl);
        return Trim(requestOrigin);
    }

    public static bool IsPhoneReachable(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return false;
        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !uri.IsLoopback;
    }

    public static bool IsEnrollmentToken(string? token) =>
        token is { Length: >= 20 and <= 128 } && token.All(item => char.IsLetterOrDigit(item) || item is '-' or '_');

    public static string? CounterToken(string? path)
    {
        const string prefix = "/membership/counter/";
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var token = path[prefix.Length..];
        return IsEnrollmentToken(token) ? token : null;
    }

    private static string Trim(string origin) => origin.Trim().TrimEnd('/');
}

public sealed class SharedEnrollmentPublish
{
    public Guid EnrollmentId { get; set; }
    public Guid BusinessId { get; set; }
    public Guid? CustomerId { get; set; }
    public Guid CashierUserId { get; set; }
    public string? Token { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    // «بطاقة المحفظة»: ما يلزم الموقع العام ليرسم البطاقة لهذا الزبون.
    public string? ShopName { get; set; }
    public MembershipCardDesign? Card { get; set; }
    public string? CustomerName { get; set; }
    public string? CustomerPhone { get; set; }
    public string? Tier { get; set; }
}

public sealed record SharedEnrollmentView(
    string Status,
    string? Provider,
    string? Display,
    string? Subject,
    string? Email,
    Guid? AttemptId,
    DateTime? AttemptExpiresAtUtc);

public sealed class SharedCounterPublish
{
    public string? Token { get; set; }
    public string? ShopName { get; set; }
    public string? BranchName { get; set; }
    public MembershipCardDesign? Card { get; set; }
    public MembershipCounterCustomer? Customer { get; set; }
    /// <summary>الشركة صاحبة الرمز: الموقع يحفظ آخر تصميم لبطاقتها، فيظهر على كل بطاقة عند فتحها.</summary>
    public Guid? BusinessId { get; set; }
    /// <summary>نسخة أيقونة الشركة عند الفرع ("" = لا أيقونة، null = غير معروف): الموقع يطلبها إن اختلفت عن نسخته.</summary>
    public string? IconVersion { get; set; }
    /// <summary>برنامج الفرع يعرض الرمز بختم يتجدد (19 ديسمبر 2026): الموقع يرفض بعدها الرمز بلا ختم صالح.</summary>
    public bool? Stamps { get; set; }
}

/// <summary>اسم المحل (الشركة) والفرع كما يظهران للزبون بعد مسح رمز التحقق.</summary>
public sealed record MembershipShop(string ShopName, string? BranchName)
{
    private const int MaxLength = 120;

    public static string? Clean(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return null;
        return text.Length <= MaxLength ? text : text[..MaxLength];
    }

    public static MembershipShop? From(string? businessName, string? businessDisplayName, string? branchName)
    {
        var shop = Clean(businessDisplayName) ?? Clean(businessName);
        if (shop is null) return null;
        var branch = Clean(branchName);
        return new MembershipShop(shop, branch is null || string.Equals(branch, shop, StringComparison.OrdinalIgnoreCase) ? null : branch);
    }
}

public sealed record SharedCounterView(string Status, string? Provider, string? Subject, string? Email, string? Display)
{
    /// <summary>بطاقات ترقية تنتظر أن يربطها جهاز الفرع بزبائن حساباتها القديمة.</summary>
    public IReadOnlyList<MembershipCardUpgrade>? Upgrades { get; init; }
}

/// <summary>ما يعيده الموقع لجهاز الفرع عند نشر رمز النقطة: مفتاح توقيع الرموز، وهل تنقصه أيقونة الشركة.</summary>
public sealed record SharedCounterPublished(string? CodeSecret, bool NeedIcon, string? Stamp = null);

/// <summary>أيقونة الشركة من جهاز الفرع إلى الموقع. بلا صور = حُذفت الأيقونة.</summary>
public sealed class SharedCardIconPublish
{
    public Guid BusinessId { get; set; }
    public string? Png192 { get; set; }
    public string? Png512 { get; set; }
}

/// <summary>ما تعرفه صفحة «بطاقة المحفظة» عن الرمز الممسوح: المحل، التصميم، والزبون إن كان الرمز لزبون محدد.</summary>
public sealed record MembershipWalletContext(string Kind, string? ShopName, MembershipCardDesign? Card, string? CustomerName, string? CustomerPhone, string? Tier)
{
    /// <summary>المسار المباشر فقط: مفتاح البيع والزبون لمنع بطاقة ثانية من الرمز نفسه.</summary>
    public string? SaleKey { get; init; }
    public Guid? BusinessId { get; init; }
    /// <summary>رمز نقطة يُعرض بختم يتجدد: لا يُقبل إلا بختم صالح (MembershipCounterStamp).</summary>
    public bool Stamped { get; init; }
}

/// <summary>
/// الزبون المُدخل الآن في البيع عند النقطة، ليظهر اسمه وتصنيفه على بطاقته حين يمسح رمز شاشة الزبون.
/// Key يميّز البيع والزبون: الرمز يعمل لهذا الزبون مرة واحدة، ثم يحتاج إدخالاً جديداً من البائع. Name فارغ = لا زبون.
/// </summary>
public sealed record MembershipCounterCustomer(string Key, string? Name, string? Phone, string? Tier);

/// <summary>بطاقة أُنشئت على الموقع العام ولم تُربط بزبون بعد: اسم صاحبها وجواله ليراهما البائع عند أول مسح.</summary>
public sealed record MembershipWalletCardInfo(string Number, string? Name, string? Phone)
{
    /// <summary>بطاقة ترقية: حساب العضو القديم (Google/Apple) الذي تُربط البطاقة بزبونه.</summary>
    public string? ViaProvider { get; init; }
    public string? ViaSubject { get; init; }
}
