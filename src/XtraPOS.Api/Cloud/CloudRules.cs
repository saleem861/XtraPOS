using System.Globalization;
using System.Text;

namespace XtraPOS.Api.Cloud;

public enum CloudCommand
{
    None,
    Subscribe,
    AskCancel,
    ConfirmCancel,
    Keep,
    AddDevice,
    AddPoint,
    Status,
}

/// <summary>قواعد الاشتراك السحابي بلا قاعدة بيانات (قرارات المالك 30 ديسمبر 2026).</summary>
public static class CloudRules
{
    /// <summary>40 شيكل لكل جهاز في الشهر (اختيار المالك)، والنقاط بلا رسوم إضافية.</summary>
    public const decimal PricePerDevice = 40m;
    /// <summary>التجربة: جهاز واحد ونقطة واحدة.</summary>
    public const int TrialDays = 7;
    public const int MaxDevices = 50;
    public const int MaxShopName = 80;

    public const string ConfirmCancelText = "نعم، ألغِ الاشتراك";
    public const string KeepText = "لا، أبقِه";
    public const string SubscribeText = "اشتراك";

    public static decimal Amount(int devices) => devices * PricePerDevice;

    /// <summary>جهاز يُضاف في منتصف الشهر يُدفع عن الأيام الباقية فقط، لأقرب شيكل أعلى، ثم يُجدَّد مع الباقي.</summary>
    public static decimal AddAmount(int added, int daysLeft) =>
        Math.Min(Amount(added), Math.Max(1, Math.Ceiling(Amount(added) * Math.Max(1, daysLeft) / 30m)));

    public static string? CountsProblem(int points, int devices) =>
        points is < 1 or > MaxDevices || devices is < 1 or > MaxDevices ? $"العدد من 1 إلى {MaxDevices}."
        : devices < points ? "كل نقطة تحتاج جهازاً واحداً على الأقل."
        : null;

    /// <summary>أسماء نقاط البيع كما كتبها المشتري عند التسجيل. الاسم لا يتكرر.</summary>
    public static string? PointNamesProblem(IReadOnlyList<string>? names) =>
        names is null ? null
        : names.Count > MaxDevices || names.Any(name => ShopName(name) is null) ? "اكتب اسم نقطة البيع (حرفان على الأقل)."
        : names.Select(ShopName).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() < names.Count ? "لكل نقطة بيع اسم مختلف."
        : null;

    /// <summary>تعديل صاحب الموقع. مدفوع بلا تاريخ نهاية: نسخة دائمة. التاريخ الماضي مسموح: به يوقف المحل الآن.</summary>
    public static string? EditProblem(CloudShopEdit edit, int currentPoints, int usedDevices) =>
        CountsProblem(edit.Points, edit.Devices)
        ?? (edit.Points < currentPoints ? $"المحل فيه {currentPoints} نقاط، ولا تُقلَّل من هنا."
        : edit.Devices < usedDevices ? $"يعمل في المحل {usedDevices} أجهزة. افصل جهازاً أولاً ثم قلّل العدد."
        : edit.Until is not DateOnly until ? (edit.Paid ? null : "اختر تاريخ نهاية التجربة.")
        : until.Year is < 2020 or > 2100 ? "تاريخ النهاية غير صحيح."
        : edit.StartsOn > until ? "تاريخ البداية بعد تاريخ النهاية."
        : null);

    public static string? ShopName(string? value)
    {
        var name = string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return name.Length is >= 2 and <= MaxShopName && !name.Any(char.IsControl) ? name : null;
    }

    /// <summary>الدفع يضيف شهراً على ما بقي، فمن يدفع مبكراً لا يخسر أيامه. المنتهي يبدأ من اليوم.</summary>
    public static DateOnly Extend(DateOnly? expires, DateOnly today) => (expires is DateOnly date && date > today ? date : today).AddMonths(1);

    public static string Day(DateOnly date) => date.ToString("d/M/yyyy", CultureInfo.InvariantCulture);

    public static string Money(decimal amount) => amount.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>الأمر كلمة وحدها في الرسالة، فلا تُفهم جملة عادية أمراً.</summary>
    public static CloudCommand CommandOf(string? text) => Plain(text) switch
    {
        "اشتراك" or "اشترك" or "الاشتراك" or "تجديد" or "جدد" or "تجديد الاشتراك" or "تفعيل" => CloudCommand.Subscribe,
        "الغاء" or "الغاء الاشتراك" or "الغي الاشتراك" or "الغ الاشتراك" => CloudCommand.AskCancel,
        "نعم الغ الاشتراك" or "نعم الغي الاشتراك" => CloudCommand.ConfirmCancel,
        "لا ابقه" => CloudCommand.Keep,
        "جهاز جديد" or "اضافه جهاز" or "اضف جهاز" => CloudCommand.AddDevice,
        "فرع جديد" or "اضافه فرع" or "اضف فرع" or "نقطه جديده" or "اضافه نقطه" or "محل جديد" => CloudCommand.AddPoint,
        "حاله" or "الحاله" or "حاله الاشتراك" or "اشتراكي" => CloudCommand.Status,
        _ => CloudCommand.None,
    };

    /// <summary>«إلغاء 2»: الأمر ورقم المحل، لمن له أكثر من محل على رقمه.</summary>
    public static (CloudCommand Command, int? Shop) CommandWithShop(string? text)
    {
        var plain = Plain(text);
        var space = plain.LastIndexOf(' ');
        return space > 0 && plain.Length - space is 2 or 3 && int.TryParse(plain[(space + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var shop)
            ? (CommandOf(plain[..space]), shop)
            : (CommandOf(text), null);
    }

    private static string Plain(string? text)
    {
        if (text is null || text.Length > 60) return "";
        var plain = new StringBuilder();
        foreach (var letter in text)
        {
            if (letter == 'ـ' || CharUnicodeInfo.GetUnicodeCategory(letter) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) continue;
            plain.Append(letter switch { 'أ' or 'إ' or 'آ' => 'ا', 'ة' => 'ه', 'ى' => 'ي', _ when char.IsDigit(letter) => (char)('0' + CharUnicodeInfo.GetDecimalDigitValue(letter)), _ => char.IsLetter(letter) ? letter : ' ' });
        }

        return string.Join(' ', plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
