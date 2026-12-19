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
    /// <summary>نوع الزبون (تسعيرته: ذهبي، محل تجاري…) — واحد من الأنواع المختارة. لا يعتمد على الفواتير.</summary>
    public const string CustomerType = "CustomerType";
    public const int MaxTypes = 12;
    /// <summary>أقصى عدد للزبائن المستثنين من التحقق.</summary>
    public const int MaxExcluded = 5000;

    public const string ActionNone = "None";
    public const string ActionVerify = "Verify";
    public const string ActionEnroll = "Enroll";

    public static readonly IReadOnlyList<string> Kinds = [AverageSale, InvoiceCount, AverageDaysBetween, AverageProfit, TotalSales, CustomerType];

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
            if (rule.ActiveFrom is DateOnly from && rule.ActiveTo is DateOnly to && to < from)
                throw new MembershipRoutingException($"{label}: تاريخ النهاية قبل تاريخ البداية.");
            var conditions = new List<MembershipRoutingCondition>();
            foreach (var condition in rule.Conditions ?? [])
            {
                if (!Kinds.Contains(condition.Kind)) throw new MembershipRoutingException($"{label}: خاصية غير معروفة.");
                if (conditions.Any(existing => existing.Kind == condition.Kind))
                    throw new MembershipRoutingException($"{label}: الخاصية مكررة.");
                if (condition.Kind == CustomerType)
                {
                    var types = (condition.Types ?? [])
                        .Select(type => (type ?? "").Trim())
                        .Where(type => type.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (types.Length == 0) throw new MembershipRoutingException($"{label}: اختر نوع زبون واحداً على الأقل.");
                    if (types.Length > MaxTypes || types.Any(type => type.Length > 40))
                        throw new MembershipRoutingException($"{label}: أنواع الزبائن غير صالحة.");
                    conditions.Add(condition with { Value = 0m, Types = types });
                    continue;
                }

                if (condition.Value < 0m || condition.Value > 100_000_000m)
                    throw new MembershipRoutingException($"{label}: قيمة الخاصية غير صالحة.");
                if (condition.Kind is InvoiceCount or AverageDaysBetween && condition.Value != decimal.Truncate(condition.Value))
                    throw new MembershipRoutingException($"{label}: {KindLabel(condition.Kind)} عدد صحيح.");
                if (condition.Kind is AverageDaysBetween && condition.Value < 1m)
                    throw new MembershipRoutingException($"{label}: متوسط الأيام بين الفواتير يوم واحد على الأقل.");
                conditions.Add(condition with { Value = decimal.Round(condition.Value, 2), Types = null });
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
        CustomerType => "نوع الزبون",
        _ => kind,
    };

    /// <summary>
    /// هل تنطبق الخاصية؟ زبون بلا فواتير لا تنطبق عليه أي خاصية مشتريات.
    /// نوع الزبون يُقارن برمز تسعيرته (DealerPrice = Dealer).
    /// </summary>
    public static bool Holds(MembershipRoutingCondition condition, CustomerRoutingFacts facts, string? priceCode = null)
    {
        if (condition.Kind == CustomerType)
        {
            if (string.IsNullOrWhiteSpace(priceCode)) return false;
            var code = XtraPOS.Api.Catalog.PricingStepDown.Normalize(priceCode);
            return (condition.Types ?? []).Any(type => string.Equals(XtraPOS.Api.Catalog.PricingStepDown.Normalize(type), code, StringComparison.OrdinalIgnoreCase));
        }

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
    public static bool Matches(MembershipRoutingRule rule, CustomerRoutingFacts facts, string? priceCode = null)
    {
        var conditions = rule.Conditions ?? [];
        if (conditions.Where(condition => condition.Must).Any(condition => !Holds(condition, facts, priceCode))) return false;
        var optional = conditions.Where(condition => !condition.Must).ToArray();
        return optional.Length == 0 || optional.Any(condition => Holds(condition, facts, priceCode));
    }

    /// <summary>هل يمكن أن تنطبق القاعدة على زبون بلا فواتير؟ (بلا خصائص، أو نوع الزبون وحده يكفي.)</summary>
    public static bool CanMatchWithoutInvoices(MembershipRoutingRule rule)
    {
        var conditions = rule.Conditions ?? [];
        if (conditions.Any(condition => condition.Must && condition.Kind != CustomerType)) return false;
        var optional = conditions.Where(condition => !condition.Must).ToArray();
        return optional.Length == 0 || optional.Any(condition => condition.Kind == CustomerType);
    }

    /// <summary>
    /// القرار: القواعد المفعّلة التي تنطبق؛ الإجبارية تتقدم على الاختيارية، ثم ترتيب القواعد.
    /// hasMembership = null حين تعذر معرفة العضوية: تُتخطى القواعد المقيدة بالعضوية ويُطلب التحقق.
    /// </summary>
    public static MembershipRoutingDecision Decide(
        IReadOnlyList<MembershipRoutingRule> rules,
        bool? hasMembership,
        Func<int, CustomerRoutingFacts> factsForWindow,
        string? priceCode = null,
        DateOnly? today = null)
    {
        var day = today ?? MembershipCalendar.Today();
        MembershipRoutingRule? chosen = null;
        foreach (var rule in rules)
        {
            if (!IsActiveOn(rule, day)) continue;
            if (rule.Membership == MembershipMember && hasMembership != true) continue;
            if (rule.Membership == MembershipNonMember && hasMembership != false) continue;
            if (!Matches(rule, factsForWindow(rule.WindowDays), priceCode)) continue;
            if (chosen is null || (chosen.Mode == ModeOptional && rule.Mode == ModeRequired)) chosen = rule;
            if (chosen.Mode == ModeRequired) break;
        }

        // لا قاعدة تنطبق: لا إجراء، لكن حالة العضوية تُذكر (زر «ربط الحساب» في البيع يعتمد عليها).
        if (chosen is null) return MembershipRoutingDecision.None with { HasMembership = hasMembership };
        return new MembershipRoutingDecision(
            hasMembership == false ? ActionEnroll : ActionVerify,
            chosen.Mode == ModeRequired,
            chosen.Name,
            hasMembership);
    }

    /// <summary>مفعّلة، وتاريخ اليوم (بتوقيت الخليل) داخل فترة التفعيل إن حُدّدت؛ اليومان الأول والأخير ضمنها.</summary>
    public static bool IsActiveOn(MembershipRoutingRule rule, DateOnly day) =>
        rule.Enabled
        && (rule.ActiveFrom is not DateOnly from || day >= from)
        && (rule.ActiveTo is not DateOnly to || day <= to);

    public const string AllMembersRuleName = "عضوية مسجلة";

    /// <summary>
    /// قرار المالك 15 ديسمبر 2026: كل من له عضوية مسجلة (حساب جيميل) وأُدخل رقمه يدوياً يجب أن يمسح الرمز،
    /// ولا يأخذ خصمه قبل ذلك. خيار عام في «توجيه التحقق» مفعّل افتراضياً.
    /// </summary>
    public static MembershipRoutingDecision WithAllMembers(MembershipRoutingDecision decision, bool? hasMembership, bool allMembers)
    {
        if (!allMembers || hasMembership != true) return decision;
        if (decision.Action == ActionVerify && decision.Required) return decision;
        return new MembershipRoutingDecision(ActionVerify, true, decision.RuleName ?? AllMembersRuleName, true);
    }

    public static string Serialize(IReadOnlyList<MembershipRoutingRule> rules) => JsonSerializer.Serialize(rules, Json);

    public static Guid[] ValidateExcluded(IEnumerable<Guid>? excluded)
    {
        var clean = (excluded ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (clean.Length > MaxExcluded) throw new MembershipRoutingException($"الحد الأعلى للمستثنين {MaxExcluded} زبون.");
        return clean;
    }

    /// <summary>الصيغة المحفوظة: {"rules":[…],"excluded":[…]}. الصيغة الأولى (مصفوفة قواعد فقط) تُقرأ كذلك.</summary>
    public static string SerializeDocument(IReadOnlyList<MembershipRoutingRule> rules, IReadOnlyList<Guid> excluded, bool allMembers = true, bool continueWithDiscount = true) =>
        JsonSerializer.Serialize(new MembershipRoutingDocument([.. rules], [.. excluded], allMembers, continueWithDiscount), Json);

    public static MembershipRoutingDocument DeserializeDocument(string? json)
    {
        var text = (json ?? "").TrimStart();
        if (text.StartsWith('[')) return new MembershipRoutingDocument(Deserialize(text), [], null);
        if (text.Length == 0) return new MembershipRoutingDocument([], [], null);
        try
        {
            var document = JsonSerializer.Deserialize<MembershipRoutingDocument>(text, Json);
            return new MembershipRoutingDocument(document?.Rules ?? [], document?.Excluded ?? [], document?.AllMembers, document?.ContinueWithDiscount);
        }
        catch (JsonException)
        {
            return new MembershipRoutingDocument([], [], null);
        }
    }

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

/// <summary>Types: رموز التسعيرة لخاصية «نوع الزبون» فقط.</summary>
public sealed record MembershipRoutingCondition(string Kind, decimal Value, bool Must, string[]? Types = null);

/// <summary>
/// AllMembers: null (قواعد محفوظة قبل الخيار) = مفعّل.
/// ContinueWithDiscount («التقيد بالتحقق»، 19 ديسمبر 2026): null أو true = الزبون المُدخل رقمه يأخذ خصمه دون تحقق؛
/// false = لا خصم إلا بعد التحقق ببطاقة العضوية.
/// </summary>
public sealed record MembershipRoutingDocument(MembershipRoutingRule[]? Rules, Guid[]? Excluded, bool? AllMembers = null, bool? ContinueWithDiscount = null);

public sealed record MembershipRoutingRule(
    string Name,
    bool Enabled,
    string Membership,
    string Mode,
    int WindowDays,
    MembershipRoutingCondition[] Conditions,
    DateOnly? ActiveFrom = null,
    DateOnly? ActiveTo = null);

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
