using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// «تكلفة صنف» (المالك 30 ديسمبر 2026): قراءة نص البحث، وتحويل سطر الشراء إلى وحدة الصنف المطلوب.
/// </summary>
public static class PurchaseItemCostRules
{
    /// <param name="Number">الرقم كما كُتب بأرقام لاتينية، ويُطابَق به رقم الصنف تماماً.</param>
    /// <param name="NumberOnly">«مطابقة» مع رقم: لا أرقام شبيهة ولا أسماء.</param>
    /// <param name="NumberLike">نمط الأرقام الشبيهة، أو null فلا تُبحث.</param>
    /// <param name="Words">كلمات الاسم، ويجب أن توجد كلها بأي ترتيب.</param>
    public sealed record Search(string Text, string Number, bool NumberOnly, string? NumberLike, IReadOnlyList<string> Words)
    {
        public bool IsEmpty => Text.Length == 0;
    }

    public static Search Parse(string? text, bool exact)
    {
        var clean = (text ?? "").Trim();
        if (clean.Length > 100) clean = clean[..100];
        var number = ArabicSearchNormalizer.NormalizeDigits(clean).Trim();
        var isNumber = number.Length > 0 && number.All(char.IsAsciiDigit);
        var words = ArabicSearchNormalizer.NormalizeLoose(clean)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(Escape)
            .ToList();
        return new Search(clean, number, exact && isNumber, !exact && number.Length > 0 ? $"%{Escape(number)}%" : null, words);
    }

    /// <summary>نص المستخدم داخل LIKE ... ESCAPE '\' كما هو، لا كرموز بحث.</summary>
    public static string Escape(string text) =>
        text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

    /// <summary>كمية السطر وتكلفته بوحدة الصنف المطلوب: علبة فيها 10 حبات بتكلفة 50 هي 10 حبات بتكلفة 5.</summary>
    public static (decimal Quantity, decimal UnitCost) InItemUnit(decimal quantity, decimal unitCost, decimal lineFactor, decimal itemFactor)
    {
        if (lineFactor <= 0 || itemFactor <= 0 || lineFactor == itemFactor) return (quantity, unitCost);
        return (PurchaseRules.Round4(quantity * lineFactor / itemFactor), PurchaseRules.Round4(unitCost * itemFactor / lineFactor));
    }
}
