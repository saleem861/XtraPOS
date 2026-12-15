using System.Text.Json;
using System.Text.Json.Serialization;

namespace XtraPOS.Api.Membership;

/// <summary>
/// «توجيه التحقق» (15 ديسمبر 2026): قواعد يضعها المدير، فإذا انطبقت قاعدة على الزبون عند إدخاله في البيع
/// يُطلب من البائع التحقق من عضويته (إن كانت له عضوية) أو إضافة عضوية له (إن لم تكن).
/// كل قاعدة: فلتر العضوية، وخصائص مشتريات الزبون خلال آخر عدد من الأيام، ونوع التحقق (إجباري أو اختياري).
/// الخاصية «ضرورية» يجب أن تنطبق دائماً، والخصائص غير الضرورية يكفي أن تنطبق واحدة منها.
/// </summary>
public static class MembershipRoutingRules
{
    public const int MaxRules = 5;
    public const int DefaultWindowDays = 90;

    public const string MembershipAny = "Any";
    public const string MembershipMember = "Member";
    public const string MembershipNonMember = "NonMember";

    public const string ModeRequired = "Required";
    public const string ModeOptional = "Optional";

    /// <summary>متوسط قيمة الفاتورة (₪) — على الأقل.</summary>
    public const string AverageSale = "AverageSale";
    /// <summary>عدد الفواتير خلال المدة — على الأقل.</summary>
    public const string InvoiceCount = "InvoiceCount";
    /// <summary>متوسط الأيام بين فاتورة وأخرى — على الأكثر.</summary>
    public const string AverageDaysBetween = "AverageDaysBetween";
    /// <summary>متوسط ربح الفاتورة (₪) — على الأقل.</summary>
    public const string AverageProfit = "AverageProfit";
    /// <summary>مجموع المشتريات خلال المدة (₪) — على الأقل.</summary>
    public const string TotalSales = "TotalSales";

    public const string ActionNone = "None";
    public const string ActionVerify = "Verify";
    public const string ActionEnroll = "Enroll";

    public static readonly IReadOnlyList<string> Kinds = [AverageSale, InvoiceCount, AverageDaysBetween, AverageProfit, TotalSales];

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static MembershipRoutingRule[] Validate(IReadOnlyList<MembershipRoutingRule>? rules)
    {
        rules ??= [];
        if (rules.Count > MaxRules)
        {
            throw new MembershipRoutingException($"الحد الأعلى {MaxRules} قواعد.");
        }

        var clean = new List<MembershipRoutingRule>();
        for (var index = 0; index < rules.Count; index++)
        {
            var rule = rules[index];
            var label = $"القاعدة {index + 1}";
            var name = (rule.Name ?? "").Trim();
            if (name.Length == 0) name = label;
            if (name.Length > 60) throw new MembershipRoutingException($"{label}: الاسم أطول من 60 حرفاً.");
            if (rule.WindowDays is < 7 or > 730) throw new MembershipRoutingException($"{label}: مدة الاحتساب بين 7 و730 يوماً.");
            if (rule.Membership is not (MembershipAny or MembershipMember or MembershipNonMember))
                throw new MembershipRoutingException($"{label}: اختر حالة العضوية.");
            if (rule.Mode is not (ModeRequired or ModeOptional))
                throw new MembershipRoutingException($"{label}: اختر إجباري أو اختياري.");
            var conditions = new List<MembershipRoutingCondition>();
            foreach (var condition in rule.Conditions ?? [])
            {
                if (!Kinds.Contains(condition.Kind)) throw new MembershipRoutingException($"{label}: خاصية غير معروفة.");
                if (conditions.Any(existing => existing.Kind == condition.Kind))
                    throw new MembershipRoutingException($"{label}: الخاصية مكررة.");
                if (condition.Value < 0m || condition.Value > 100_000_000m)
                    throw new MembershipRoutingException($"{label}: قيمة الخاصية غير صالحة.");
                if (condition.Kind is InvoiceCount or AverageDaysBetween && condition.Value != decimal.Truncate(condition.Value))
                    throw new MembershipRoutingException($"{label}: {KindLabel(condition.Kind)} عدد صحيح.");
                if (condition.Kind is AverageDaysBetween && condition.Value < 1m)
                    throw new MembershipRoutingException($"{label}: متوسط الأيام بين الفواتير يوم واحد على الأقل.");
                conditions.Add(condition with { Value = decimal.Round(condition.Value, 2) });
            }

            clean.Add(rule with { Name = name, Conditions = [.. conditions] });
        }

        return [.. clean];
    }

    public static string KindLabel(string kind) => kind switch
    {
        AverageSale => "متوسط قيمة الفاتورة",
        InvoiceCount => "عدد الفواتير",
        AverageDaysBetween => "متوسط الأيام بين الفواتير",
        AverageProfit => "متوسط ربح الفاتورة",
        TotalSales => "مجموع المشتريات",
        _ => kind,
    };

    /// <summary>هل تنطبق الخاصية؟ زبون بلا فواتير لا تنطبق عليه أي خاصية.</summary>
    public static bool Holds(MembershipRoutingCondition condition, CustomerRoutingFacts facts)
    {
        if (facts.Count <= 0) return false;
        return condition.Kind switch
        {
            AverageSale => facts.Total / facts.Count >= condition.Value,
            InvoiceCount => facts.Count >= condition.Value,
            TotalSales => facts.Total >= condition.Value,
            AverageProfit => facts.Profit is decimal profit && profit / facts.Count >= condition.Value,
            AverageDaysBetween => facts.AverageDaysBetween is decimal days && days <= condition.Value,
            _ => false,
        };
    }

    /// <summary>الضرورية كلها، ثم واحدة على الأقل من غير الضرورية (إن وُجدت). قاعدة بلا خصائص تنطبق على الجميع.</summary>
    public static bool Matches(MembershipRoutingRule rule, CustomerRoutingFacts facts)
    {
        var conditions = rule.Conditions ?? [];
        if (conditions.Where(condition => condition.Must).Any(condition => !Holds(condition, facts))) return false;
        var optional = conditions.Where(condition => !condition.Must).ToArray();
        return optional.Length == 0 || optional.Any(condition => Holds(condition, facts));
    }

    /// <summary>
    /// القرار: القواعد المفعّلة التي تنطبق؛ الإجبارية تتقدم على الاختيارية، ثم ترتيب القواعد.
    /// hasMembership = null حين تعذر معرفة العضوية: تُتخطى القواعد المقيدة بالعضوية ويُطلب التحقق.
    /// </summary>
    public static MembershipRoutingDecision Decide(
        IReadOnlyList<MembershipRoutingRule> rules,
        bool? hasMembership,
        Func<int, CustomerRoutingFacts> factsForWindow)
    {
        MembershipRoutingRule? chosen = null;
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            if (rule.Membership == MembershipMember && hasMembership != true) continue;
            if (rule.Membership == MembershipNonMember && hasMembership != false) continue;
            if (!Matches(rule, factsForWindow(rule.WindowDays))) continue;
            if (chosen is null || (chosen.Mode == ModeOptional && rule.Mode == ModeRequired)) chosen = rule;
            if (chosen.Mode == ModeRequired) break;
        }

        if (chosen is null) return MembershipRoutingDecision.None;
        return new MembershipRoutingDecision(
            hasMembership == false ? ActionEnroll : ActionVerify,
            chosen.Mode == ModeRequired,
            chosen.Name,
            hasMembership);
    }

    public static string Serialize(IReadOnlyList<MembershipRoutingRule> rules) => JsonSerializer.Serialize(rules, Json);

    public static MembershipRoutingRule[] Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<MembershipRoutingRule[]>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

public sealed record MembershipRoutingCondition(string Kind, decimal Value, bool Must);

public sealed record MembershipRoutingRule(
    string Name,
    bool Enabled,
    string Membership,
    string Mode,
    int WindowDays,
    MembershipRoutingCondition[] Conditions);

/// <summary>مشتريات الزبون خلال مدة: عدد الفواتير ومجموعها وربحها وأول وآخر فاتورة.</summary>
public sealed record CustomerRoutingFacts(int Count, decimal Total, decimal? Profit, DateTime? First, DateTime? Last)
{
    public static CustomerRoutingFacts Empty { get; } = new(0, 0m, null, null, null);

    /// <summary>
    /// يضم فواتير مصدر آخر (أرشيف مبيعات النظام القديم) إلى فواتير VellPOS: العدد والمجموع والربح معاً،
    /// وأول وآخر فاتورة من المصدرين (قرار المالك 15 ديسمبر 2026: المشتريات المؤرشفة تدخل في حساب الخصائص).
    /// </summary>
    public CustomerRoutingFacts Plus(CustomerRoutingFacts other)
    {
        if (other.Count <= 0) return this;
        if (Count <= 0) return other;
        return new CustomerRoutingFacts(
            Count + other.Count,
            Total + other.Total,
            Profit is null && other.Profit is null ? null : (Profit ?? 0m) + (other.Profit ?? 0m),
            First is DateTime a && other.First is DateTime b ? (a < b ? a : b) : First ?? other.First,
            Last is DateTime c && other.Last is DateTime d ? (c > d ? c : d) : Last ?? other.Last);
    }

    /// <summary>المدة بين أول وآخر فاتورة مقسومة على عدد الفترات بينها؛ يلزم فاتورتان على الأقل.</summary>
    public decimal? AverageDaysBetween =>
        Count < 2 || First is not DateTime first || Last is not DateTime last
            ? null
            : decimal.Round((decimal)(last - first).TotalDays / (Count - 1), 2);
}

public sealed record MembershipRoutingDecision(string Action, bool Required, string? RuleName, bool? HasMembership)
{
    public static MembershipRoutingDecision None { get; } = new(MembershipRoutingRules.ActionNone, false, null, null);
}

public sealed class MembershipRoutingException(string message) : Exception(message);
