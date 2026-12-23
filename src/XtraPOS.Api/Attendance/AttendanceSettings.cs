using System.Globalization;
using System.Text.Json;

namespace XtraPOS.Api.Attendance;

/// <summary>إعداد واحد: مفتاح تشغيل، ومعه قيمة (أيام، عدد، تاريخ) تظهر فقط عند تفعيله.</summary>
public sealed record AttendanceSettingDefinition(string Key, string Section, string Label, bool Default, string? ValueKind = null, string? ValueLabel = null, string? DefaultValue = null);

/// <summary>قيمة محفوظة لإعداد. ما لا يُحفظ يأخذ الافتراضي.</summary>
public sealed record AttendanceSettingValue(bool On, string? Value);

/// <summary>
/// «إعدادات الدوام». القائمة هنا هي ما يعمل فعلاً: إضافة إعداد جديد = سطر هنا + استعماله. الافتراضي هو المستوى البسيط.
/// </summary>
public sealed class AttendanceSettings
{
    public const string General = "الإعدادات العامة";
    public const string Corrections = "نسيان التسجيل والتصحيح";

    public static readonly IReadOnlyList<AttendanceSettingDefinition> Definitions =
    [
        new("enabled", General, "تفعيل نظام الدوام", true),
        new("confirmPunch", General, "طلب تأكيد قبل التسجيل", false),
        new("multiplePeriods", General, "السماح بأكثر من فترة دوام يومياً", false),
        new("overnight", General, "السماح بالدوام بعد منتصف الليل", true),
        new("liveDuration", General, "إظهار مدة الدوام المباشرة", true),
        new("forgotRequests", Corrections, "السماح بطلبات نسيان التسجيل", true),
        new("fixRequests", Corrections, "السماح بتصحيح وقت مسجل", true),
        new("requireApproval", Corrections, "اشتراط موافقة المسؤول", true),
        new("requireReason", Corrections, "اشتراط كتابة السبب", false),
        new("requestDeadline", Corrections, "تحديد مهلة تقديم الطلب", false, "number", "عدد الأيام بعد يوم الدوام", "7"),
        new("monthlyLimit", Corrections, "تحديد عدد الطلبات الشهرية", false, "number", "أقصى عدد للموظف في الشهر", "5"),
        new("cancelRequests", Corrections, "السماح بإلغاء الطلب المعلق", true),
        new("supervisorManual", Corrections, "السماح للمشرف بإضافة حركة يدوية", false),
        new("lockPeriods", Corrections, "منع تعديل الفترات المالية المغلقة", true, "date", "الفترات مغلقة حتى تاريخ (اتركه فارغاً إن لم تُغلق فترة)", ""),
    ];

    private readonly IReadOnlyDictionary<string, AttendanceSettingValue> saved;

    public AttendanceSettings(IReadOnlyDictionary<string, AttendanceSettingValue>? saved = null) => this.saved = saved ?? new Dictionary<string, AttendanceSettingValue>();

    public bool On(string key) => saved.TryGetValue(key, out var value) ? value.On : Definition(key).Default;

    public string Value(string key)
    {
        var fallback = Definition(key).DefaultValue ?? "";
        return saved.TryGetValue(key, out var value) ? value.Value ?? fallback : fallback;
    }

    /// <summary>قيمة رقمية إن كان الإعداد مفعلاً، وإلا null.</summary>
    public int? Number(string key) =>
        On(key) && int.TryParse(Value(key), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    public DateOnly? Date(string key) =>
        On(key) && DateOnly.TryParseExact(Value(key), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    public Dictionary<string, AttendanceSettingValue> Effective() =>
        Definitions.ToDictionary(item => item.Key, item => new AttendanceSettingValue(On(item.Key), item.ValueKind is null ? null : Value(item.Key)));

    public static AttendanceSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, AttendanceSettingValue>>(json, Json) ?? [];
            return new(values.Where(entry => Definitions.Any(item => item.Key == entry.Key)).ToDictionary());
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>يتحقق من القيم المرسلة ويُبقي ما يخالف الافتراضي فقط. الرسالة الثانية سبب الرفض.</summary>
    public static (string Saved, string? Error) Clean(IReadOnlyDictionary<string, AttendanceSettingValue> input)
    {
        var keep = new Dictionary<string, AttendanceSettingValue>();
        foreach (var item in Definitions)
        {
            if (!input.TryGetValue(item.Key, out var given) || given is null) continue;
            var value = item.ValueKind is null ? null : (given.Value ?? item.DefaultValue ?? "").Trim();
            if (given.On && item.ValueKind == "number"
                && !(int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 366))
            {
                return ("", $"أدخل رقماً صحيحاً من 1 إلى 366 في «{item.Label}».");
            }

            if (given.On && item.ValueKind == "date" && value != ""
                && !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                return ("", $"التاريخ غير صالح في «{item.Label}».");
            }

            if (given.On != item.Default || (value ?? "") != (item.DefaultValue ?? "")) keep[item.Key] = new(given.On, value);
        }

        return (JsonSerializer.Serialize(keep, Json), null);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static AttendanceSettingDefinition Definition(string key) => Definitions.First(item => item.Key == key);
}
