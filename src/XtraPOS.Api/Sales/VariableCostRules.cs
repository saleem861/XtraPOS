namespace XtraPOS.Api.Sales;

/// <summary>تكلفة متغيرة مدفوعة، بعد التصنيف. Date = اليوم المحلي. BranchId null = على الشركة كلها.</summary>
public sealed record VariableCostEntry(DateOnly Date, string Category, decimal Amount, Guid? BranchId);

/// <summary>
/// المصاريف المتغيرة في «تقرير الربح والخسارة» (المالك 23 ديسمبر 2026): المدفوع فعلياً في آخر 35 يوماً ÷ 35،
/// وتتقدم الفترة يومياً. 35 يوماً (5 أسابيع كاملة) حتى تدخل فيها دائماً دفعة رواتب أول الشهر ولو تأخر موعدها يوماً أو يومين. قواعد بحتة قابلة للاختبار.
/// </summary>
public static class VariableCostRules
{
    public const int BasisDays = 35;
    public const string Wages = "رواتب ويوميات";
    public const string Electricity = "كهرباء";
    public const string Transport = "مواصلات ونقل";
    public const string Other = "مصاريف تشغيل متفرقة";

    // مسحوبات المالكين والديون والأرباح: ليست مصروف تشغيل.
    private static readonly string[] NotOperating = ["مسحوبات", "شاربل", "ديون", "دين", "ارباح"];

    // بنود «التكاليف الثابتة»: تُحسب هناك، فلا تُحسب مرتين.
    private static readonly string[] Fixed = ["ايجار", "انترنت", "فاتورة", "فواتير", "جوال", "اتصالات", "ضريبة"];

    private static readonly string[] WageWords = ["رواتب", "راتب", "سلفة", "سلف", "مكافاة", "يومية", "يوميات", "يومي"];
    private static readonly char[] Separators = [' ', '\t', '\r', '\n', '-', '—', '/', '+', '،', ',', '(', ')'];
    private static readonly string[] TransportWords = ["مواصلات", "نقليات"];

    /// <summary>فئة النفقة حسب جهتها، أو null إذا لم تكن تكلفة متغيرة (مسحوبات، ديون، أو بند ثابت).</summary>
    public static string? CategoryOfExpense(string? destination)
    {
        var words = Words(destination);
        if (words.Length == 0) return Other;
        if (HasAny(words, NotOperating)) return null;
        // قبل البنود الثابتة: «فاتورة كهرباء» كهرباء لا بند ثابت.
        if (words.Contains("كهرباء")) return Electricity;
        if (HasAny(words, Fixed)) return null;
        if (IsWage(words)) return Wages;
        return HasAny(words, TransportWords) ? Transport : Other;
    }

    /// <summary>
    /// فئة الدفعة حسب اسم حساب التاجر. حسابات «رواتب» و«مواصلات» و«كهرباء» فقط مصاريف؛ الباقي (ومنه «متفرقات»)
    /// ثمن بضاعة محسوب في تكلفة البضاعة، فيعيد null.
    /// </summary>
    public static string? CategoryOfSupplier(string? supplier)
    {
        var words = Words(supplier);
        if (words.Contains("كهرباء")) return Electricity;
        if (IsWage(words)) return Wages;
        return HasAny(words, TransportWords) ? Transport : null;
    }

    /// <summary>آخر يوم في فترة الحساب: نهاية التقرير، لكن اليوم الجاري لا يدخل لأنه لم يكتمل.</summary>
    public static DateOnly BasisEnd(DateOnly reportTo, DateOnly today) => reportTo < today ? reportTo : today.AddDays(-1);

    /// <summary>
    /// فترة الحساب: 35 يوماً تنتهي في end. إذا لم يُسجّل فيها شيء: آخر فترة قبلها فيها مصاريف، وإلا أول فترة بعدها.
    /// </summary>
    public static (DateOnly From, DateOnly To)? BasisWindow(IEnumerable<DateOnly> dates, DateOnly end)
    {
        DateOnly? last = null, next = null;
        foreach (var date in dates)
        {
            if (date <= end) last = last is null || date > last ? date : last;
            else next = next is null || date < next ? date : next;
        }

        if (last is DateOnly before) return before > end.AddDays(-BasisDays) ? (end.AddDays(1 - BasisDays), end) : (before.AddDays(1 - BasisDays), before);
        return next is DateOnly after ? (after, after.AddDays(BasisDays - 1)) : null;
    }

    /// <summary>فترة الحساب ومجموع كل فئة فيه.</summary>
    public static ((DateOnly From, DateOnly To)? Basis, List<VariableCostTotal> Totals) Recent(IReadOnlyCollection<VariableCostEntry> entries, DateOnly end)
    {
        var basis = BasisWindow(entries.Select(entry => entry.Date), end);
        if (basis is not (DateOnly from, DateOnly to)) return (null, []);
        var totals = entries
            .Where(entry => entry.Date >= from && entry.Date <= to)
            .GroupBy(entry => (entry.Category, entry.BranchId))
            .Select(group => new VariableCostTotal(group.Key.Category, group.Sum(entry => entry.Amount), group.Key.BranchId))
            .ToList();
        return (basis, totals);
    }

    private static bool IsWage(string[] words) => HasAny(words, WageWords) || (words.Contains("عمل") && words.Contains("اضافي"));

    private static bool HasAny(string[] words, string[] wanted) => words.Any(word => wanted.Contains(word));

    /// <summary>كلمات الاسم بلا «ال» التعريف وبألف موحدة.</summary>
    private static string[] Words(string? text) =>
        (text ?? "").Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا')
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Length > 4 && word.StartsWith("ال", StringComparison.Ordinal) ? word[2..] : word)
            .ToArray();
}
