using System.Globalization;
using System.Text.Json;

namespace XtraPOS.Api.Attendance;

/// <summary>
/// إعداد واحد: مفتاح تشغيل، ومعه قيمة تظهر فقط عند تفعيله.
/// ValueKind: number أو hours أو date أو time (بداية ونهاية) أو week (أوقات كل يوم) أو days (أيام الأسبوع) أو dates أو branch أو employees أو devices (معرّفات) أو ips.
/// </summary>
/// <param name="General">للإعدادات العامة فقط، لا يُخصص لفرع أو مجموعة أو موظف.</param>
/// <param name="Hint">سطر يوضح أثره تحت اسمه.</param>
/// <param name="Needs">ما لا يعمل الإعداد بدونه، ويكفي واحد منها.</param>
public sealed record AttendanceSettingDefinition(
    string Key, string Section, string Label, bool Default, string? ValueKind = null, string? ValueLabel = null, string? DefaultValue = null,
    int Min = 1, int Max = 366, bool General = false, string[]? Needs = null, string? Hint = null);

/// <summary>قيمة محفوظة لإعداد. ما لا يُحفظ يأخذ الموروث ثم الافتراضي.</summary>
public sealed record AttendanceSettingValue(bool On, string? Value);

/// <summary>مستوى جاهز: ما يخالف الافتراضي فقط.</summary>
public sealed record AttendanceLevel(string Key, string Title, string Description, IReadOnlyDictionary<string, AttendanceSettingValue> Values);

/// <summary>
/// «إعدادات الدوام». القائمة هنا هي ما يعمل فعلاً: إضافة إعداد جديد = سطر هنا + استعماله. الافتراضي هو المستوى البسيط.
/// </summary>
public sealed class AttendanceSettings
{
    /// <summary>إيقافه لموظف (كالمدير العام): لا يُحاسب على حضوره. التسجيل يبقى متاحاً له.</summary>
    public const string MustPunch = "mustPunch";

    /// <summary>من يبيع ولم يسجل حضوره (SaleNoticeService).</summary>
    public const string SaleNotice = "saleNotice";

    private const string GeneralSection = "الإعدادات العامة";
    private const string Hours = "أوقات العمل والانضباط";
    private const string Corrections = "نسيان التسجيل والتصحيح";
    private const string Checks = "التحقق والرقابة";
    private const string Notices = "الإشعارات والتنبيهات";

    private static readonly string[] Schedule = ["schedule", "weekSchedule"];
    private static readonly string[] Required = ["dailyHours", "weeklyHours", "schedule", "weekSchedule"];

    /// <summary>وسائل تمنع التسجيل عند عدم تحققها.</summary>
    private static readonly string[] Blocking = ["blockOutside", "network", "devices", "qr"];

    /// <summary>التسجيل يُمنع بلا تحقق: طلب لم يمر بالتحقق لا يُعد حضوراً مثبتاً وقت إرساله.</summary>
    public bool RequiresPresence => Blocking.Any(On);

    public static readonly IReadOnlyList<AttendanceSettingDefinition> Definitions =
    [
        new("enabled", GeneralSection, "تفعيل نظام الدوام", true, General: true),
        new("fingerprint", GeneralSection, "تأكيد التسجيل ببصمة الهاتف (الباسكي) عند توفرها", true),
        new("confirmPunch", GeneralSection, "طلب تأكيد قبل التسجيل", false),
        new("multiplePeriods", GeneralSection, "السماح بأكثر من فترة دوام يومياً", false),
        new("overnight", GeneralSection, "السماح بالدوام بعد منتصف الليل", true, General: true),
        new("newDay", GeneralSection, "بداية يوم الدوام الجديد: من لم يسجل انصرافه قبلها يُسأل عنه عند حضوره", true, "number", "الساعة صباحاً", "6", Max: 11, General: true, Needs: ["overnight"]),
        new("liveDuration", GeneralSection, "إظهار مدة الدوام المباشرة", true),
        new("homeOnly", GeneralSection, "حصر التسجيل في فرع واحد (بدل أي فرع مصرح به)", false, "branch", "الفرع", ""),
        new("manualBranch", GeneralSection, "اشتراط تحديد الفرع يدوياً", false),
        new("autoIn", GeneralSection, "تسجيل الحضور تلقائياً عند دخول التطبيق", false),
        new("autoOut", GeneralSection, "تسجيل الانصراف تلقائياً عند الخروج الصريح من التطبيق", false),
        new("offline", GeneralSection, "السماح بالتسجيل دون اتصال (يصل كطلب عند عودة الاتصال)", false),
        new("breaks", GeneralSection, "تسجيل الاستراحات", false),
        new("supervisorSettings", GeneralSection, "السماح للمشرف بتعديل إعدادات فروعه", false, General: true),
        new("supervisorGeneral", GeneralSection, "السماح للمشرف بتعديل الإعدادات العامة", false, General: true),

        new(MustPunch, Hours, "التقيد بتسجيل الدوام", true, Hint: "عند إيقافه لموظف: لا يُحسب عليه غياب ولا تأخير، وراتبه الشهري كامل ولو لم يسجل دوامه."),
        new("dailyHours", Hours, "تحديد ساعات العمل اليومية", false, "hours", "ساعات اليوم", "8", Max: 24),
        new("weeklyHours", Hours, "تحديد ساعات العمل الأسبوعية", false, "hours", "ساعات الأسبوع", "48", Max: 168),
        new("schedule", Hours, "تحديد وقت بداية الدوام ونهايته", false, "time", "البداية والنهاية", "08:00-16:00"),
        new("weekSchedule", Hours, "جدول مختلف لكل يوم (مناوبات)", false, "week", "أوقات كل يوم", "08:00-16:00,08:00-16:00,08:00-16:00,08:00-16:00,08:00-16:00,off,08:00-16:00"),
        new("weekend", Hours, "تحديد أيام العطلة الأسبوعية", false, "days", "أيام العطلة", "5"),
        new("holidays", Hours, "تحديد العطل الرسمية", false, "dates", "تواريخ العطل", ""),
        new("late", Hours, "احتساب التأخير", false, Needs: Schedule),
        new("lateGrace", Hours, "فترة السماح بالتأخير", false, "number", "دقائق السماح", "10", Max: 240, Needs: ["late"]),
        new("earlyLeave", Hours, "احتساب الانصراف المبكر", false, Needs: Schedule),
        new("overtime", Hours, "احتساب الساعات الإضافية", false, Needs: Required),
        new("shortage", Hours, "احتساب نقص ساعات العمل", false, Needs: Required),
        new("absence", Hours, "احتساب الغياب", false, Needs: Required),
        new("breakDeduct", Hours, "خصم مدة الاستراحة", false, "number", "دقائق تُخصم من كل يوم عمل (أو المسجلة فعلاً عند تسجيل الاستراحات)", "30", Max: 240),
        new("rounding", Hours, "تقريب أوقات الدوام في الاحتساب", false, "number", "لأقرب كم دقيقة", "5", Min: 2, Max: 60),
        new("maxOpen", Hours, "تحديد الحد الأقصى لمدة الدوام المفتوح", false, "number", "عدد الساعات", "14", Max: 24, General: true),
        new("autoClose", Hours, "إغلاق الدوام المفتوح تلقائياً (وقت تقديري يحتاج مراجعة)", false, General: true),

        new("forgotRequests", Corrections, "السماح بطلبات نسيان التسجيل", true),
        new("fixRequests", Corrections, "السماح بتصحيح وقت مسجل", true),
        new("requireApproval", Corrections, "اشتراط موافقة المسؤول", true),
        new("requireReason", Corrections, "اشتراط كتابة السبب", false),
        new("requireEvidence", Corrections, "اشتراط إرفاق صورة إثبات", false),
        new("requestDeadline", Corrections, "تحديد مهلة تقديم الطلب", false, "number", "عدد الأيام بعد يوم الدوام", "7"),
        new("monthlyLimit", Corrections, "تحديد عدد الطلبات الشهرية", false, "number", "أقصى عدد للموظف في الشهر", "5"),
        new("autoApprove", Corrections, "الموافقة التلقائية على تصحيح بسيط", false, "number", "أقصى فرق بالدقائق عن الوقت المسجل", "10", Max: 120, Needs: ["requireApproval"]),
        new("cancelRequests", Corrections, "السماح بإلغاء الطلب المعلق", true),
        new("supervisorManual", Corrections, "السماح للمشرف بإضافة حركة يدوية", false, General: true),
        new("managerApproval", Corrections, "اشتراط موافقة المدير بعد المشرف", false, General: true, Needs: ["requireApproval"]),
        new("approvers", Corrections, "تحديد مسؤولين بدلاء للموافقة", false, "employees", "يوافقون على طلبات فروعهم، ولا يعتمد أحد طلبه", "", General: true),
        new("lockPeriods", Corrections, "منع تعديل الفترات المالية المغلقة", true, "date", "الفترات مغلقة حتى تاريخ (اتركه فارغاً إن لم تُغلق فترة)", "", General: true),

        new("location", Checks, "التحقق من الموقع الجغرافي GPS", false, "number", "نطاق الفرع بالمتر", "150", Min: 30, Max: 5000),
        new("blockOutside", Checks, "منع التسجيل خارج الفرع", false, Needs: ["location"]),
        new("network", Checks, "التحقق من شبكة الفرع (عنوان IP)", false, "ips", "عناوين الشبكة المسموحة", ""),
        new("devices", Checks, "تقييد التسجيل بالأجهزة المعتمدة", false, "devices", "الأجهزة المعتمدة", ""),
        new("qr", Checks, "التسجيل بمسح رمز QR متغير معروض في الفرع", false),
        new("photo", Checks, "التحقق بصورة شخصية عند التسجيل", false),
        new("pin", Checks, "طلب رمز شخصي PIN", false),
        new("deviceInfo", Checks, "تسجيل معلومات الجهاز المستخدم", false),
        new("exceptions", Checks, "السماح بالاستثناء بموافقة المسؤول", false, Needs: Blocking),
        new("compareFirst", Checks, "مقارنة وقت الحضور بأول عملية بيع", false, "number", "أكبر فرق عادي بالدقائق", "60", Max: 720),
        new("compareLast", Checks, "مقارنة وقت الانصراف بآخر عملية بيع", false, "number", "أكبر فرق عادي بالدقائق", "60", Max: 720),
        new("keepChecks", Checks, "حذف صور التسجيل ومواقعه بعد مدة", true, "number", "عدد الأيام", "90", Max: 1000, General: true),

        new("resultNotice", Notices, "إشعار الموظف بنتيجة طلبه", true),
        new(SaleNotice, Notices, "تنبيه الموظف إذا بدأ البيع ولم يسجل حضوره", true, Hint: "إشعار هادئ على شاشة البيع ورنة على جواله مرة في اليوم. لا يصل من أُوقف عنه «التقيد بتسجيل الدوام»."),
        new("remindIn", Notices, "تذكير الموظف بتسجيل الحضور", false, Needs: Schedule),
        new("remindOut", Notices, "تذكير الموظف بتسجيل الانصراف", false, Needs: Schedule),
        new("monthlySummary", Notices, "ملخص شهري للموظف", false),
        new("requestAlert", Notices, "تنبيه المسؤول عند وصول طلب تصحيح", false, General: true),
        new("outsideAlert", Notices, "تنبيه المسؤول عند التسجيل خارج الفرع", false, General: true, Needs: ["location"]),
        new("longAlert", Notices, "تنبيه عند بقاء الدوام مفتوحاً مدة طويلة", false, "number", "عدد الساعات", "12", Max: 24, General: true),
        new("lateAlert", Notices, "تنبيه عند التأخير", false, General: true, Needs: ["late"]),
        new("earlyAlert", Notices, "تنبيه عند الانصراف المبكر", false, General: true, Needs: ["earlyLeave"]),
        new("absentAlert", Notices, "تنبيه عند عدم الحضور", false, General: true, Needs: Schedule),
        new("forgetAlert", Notices, "تنبيه عند تكرار نسيان التسجيل", false, "number", "عدد المرات في الشهر", "3", Max: 60, General: true),
        new("dailySummary", Notices, "ملخص يومي للإدارة", false, General: true),
    ];

    private static AttendanceSettingValue Yes(string? value = null) => new(true, value);

    public static readonly IReadOnlyList<AttendanceLevel> Levels =
    [
        new("simple", "بسيط", "حضور وانصراف بضغطة واحدة، وتصحيح بالموافقة", new Dictionary<string, AttendanceSettingValue>()),
        new("organized", "منظم", "ساعات عمل محددة وتنبيهات واحتساب التأخير", new Dictionary<string, AttendanceSettingValue>
        {
            ["schedule"] = Yes("08:00-16:00"), ["weekend"] = Yes("5"), ["late"] = Yes(), ["lateGrace"] = Yes("10"), ["earlyLeave"] = Yes(), ["overtime"] = Yes(),
            ["remindIn"] = Yes(), ["remindOut"] = Yes(), ["lateAlert"] = Yes(), ["requestAlert"] = Yes(),
        }),
        new("strict", "رقابي", "جداول عمل وغياب وتحقق من الموقع وضوابط إضافية", new Dictionary<string, AttendanceSettingValue>
        {
            ["schedule"] = Yes("08:00-16:00"), ["weekend"] = Yes("5"), ["late"] = Yes(), ["lateGrace"] = Yes("10"), ["earlyLeave"] = Yes(), ["overtime"] = Yes(),
            ["shortage"] = Yes(), ["absence"] = Yes(), ["maxOpen"] = Yes("14"), ["autoClose"] = Yes(), ["requireReason"] = Yes(), ["requestDeadline"] = Yes("7"), ["monthlyLimit"] = Yes("5"),
            ["remindIn"] = Yes(), ["remindOut"] = Yes(), ["lateAlert"] = Yes(), ["requestAlert"] = Yes(), ["absentAlert"] = Yes(), ["longAlert"] = Yes("12"), ["location"] = Yes("150"), ["outsideAlert"] = Yes(),
        }),
    ];

    private readonly IReadOnlyDictionary<string, AttendanceSettingValue> saved;

    public AttendanceSettings(IReadOnlyDictionary<string, AttendanceSettingValue>? saved = null) => this.saved = saved ?? new Dictionary<string, AttendanceSettingValue>();

    /// <summary>المحفوظ كما هو، بلا الافتراضي.</summary>
    public IReadOnlyDictionary<string, AttendanceSettingValue> Saved => saved;

    public ShiftRules Shifts => Number("maxOpen") is int hours
        ? new(On("overnight"), hours)
        : new(On("overnight"), NewDay: On("overnight") && Number("newDay") is int hour ? (hour, AttendanceStore.Zone) : null);

    /// <summary>طبقة أخص فوق هذه: ما حُدد فيها يغلب، والباقي موروث. الإعدادات العامة لا تُخصص.</summary>
    public AttendanceSettings With(AttendanceSettings specific)
    {
        if (specific.saved.Count == 0) return this;
        var merged = saved.ToDictionary();
        foreach (var (key, value) in specific.saved) if (!Definition(key).General) merged[key] = value;
        return new(merged);
    }

    public bool On(string key) => saved.TryGetValue(key, out var value) ? value.On : Definition(key).Default;

    public string Value(string key)
    {
        var fallback = Definition(key).DefaultValue ?? "";
        return saved.TryGetValue(key, out var value) ? value.Value ?? fallback : fallback;
    }

    /// <summary>قيمة رقمية إن كان الإعداد مفعلاً، وإلا null.</summary>
    public int? Number(string key) =>
        On(key) && int.TryParse(Value(key), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>ساعات («7.5») بالدقائق.</summary>
    public int? Minutes(string key) => On(key) && HoursOf(Value(key)) is decimal hours ? (int)Math.Round(hours * 60) : null;

    /// <summary>قائمة (معرّفات أو عناوين) إن كان الإعداد مفعلاً.</summary>
    public bool Lists(string key, string value) => On(key) && Value(key).Split(',').Contains(value, StringComparer.OrdinalIgnoreCase);

    public DateOnly? Date(string key) => On(key) ? DateOf(Value(key)) : null;

    /// <summary>بداية ونهاية العمل في هذا اليوم. null: لا جدول أو يوم عطلة في الجدول.</summary>
    public (TimeOnly Start, TimeOnly End)? ScheduleOn(DateOnly day) =>
        On("weekSchedule") ? SpanOf(Value("weekSchedule").Split(',').ElementAtOrDefault((int)day.DayOfWeek))
            : On("schedule") ? SpanOf(Value("schedule")) : null;

    public bool IsDayOff(DateOnly day) =>
        (On("weekSchedule") && Value("weekSchedule").Split(',').ElementAtOrDefault((int)day.DayOfWeek) == "off")
        || (On("weekend") && !On("weekSchedule") && Value("weekend").Split(',').Contains(((int)day.DayOfWeek).ToString(CultureInfo.InvariantCulture)))
        || (On("holidays") && Value("holidays").Split(',').Contains(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    /// <summary>عدد أيام العمل في الأسبوع العادي.</summary>
    public int WorkingWeekdays
    {
        get
        {
            var off = On("weekSchedule") ? Value("weekSchedule").Split(',').Count(entry => entry == "off")
                : On("weekend") ? Value("weekend").Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct().Count() : 0;
            return Math.Max(1, 7 - off);
        }
    }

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

    /// <summary>
    /// يتحقق من القيم المرسلة. العامة: يبقى ما يخالف الافتراضي فقط. المخصصة: يبقى كل ما أُرسل، لأن الغائب عنها موروث.
    /// </summary>
    public static (string Saved, string? Error) Clean(IReadOnlyDictionary<string, AttendanceSettingValue> input, bool scoped = false)
    {
        var keep = new Dictionary<string, AttendanceSettingValue>();
        foreach (var item in Definitions)
        {
            if (!input.TryGetValue(item.Key, out var given) || given is null || (scoped && item.General)) continue;
            var value = item.ValueKind is null ? null : (given.Value ?? item.DefaultValue ?? "").Trim();
            if (given.On && Problem(item, value ?? "") is string problem) return ("", $"{problem} في «{item.Label}».");
            if (scoped || given.On != item.Default || (value ?? "") != (item.DefaultValue ?? "")) keep[item.Key] = new(given.On, value);
        }

        return (JsonSerializer.Serialize(keep, Json), null);
    }

    private static string? Problem(AttendanceSettingDefinition item, string value) => item.ValueKind switch
    {
        "number" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= item.Min && number <= item.Max
            ? null : $"أدخل رقماً صحيحاً من {item.Min} إلى {item.Max}",
        "hours" => HoursOf(value) is decimal hours && hours > 0 && hours <= item.Max ? null : $"أدخل عدد ساعات صحيحاً حتى {item.Max}",
        "date" => value == "" || DateOf(value) is not null ? null : "التاريخ غير صالح",
        "time" => SpanOf(value) is null ? "أدخل وقت البداية والنهاية" : null,
        "week" => value.Split(',') is { Length: 7 } days && days.All(day => day == "off" || SpanOf(day) is not null) ? null : "أكمل أوقات كل يوم أو اجعله عطلة",
        "days" => value.Split(',') is { Length: <= 6 } days && days.All(day => day.Length == 1 && day[0] is >= '0' and <= '6') ? null : "اختر يوماً واحداً على الأقل واترك يوم عمل",
        "branch" => Guid.TryParse(value, out _) ? null : "اختر الفرع",
        "employees" or "devices" => value != "" && value.Split(',').All(id => Guid.TryParse(id, out _)) ? null : "اختر واحداً على الأقل",
        "ips" => value != "" && value.Split(',').All(ip => System.Net.IPAddress.TryParse(ip, out _)) ? null : "أدخل عنوان شبكة صحيحاً",
        "dates" => value == "" || value.Split(',').All(day => DateOf(day) is not null) ? null : "تاريخ غير صالح",
        _ => null,
    };

    private static decimal? HoursOf(string value) => decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var hours) ? hours : null;

    private static DateOnly? DateOf(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static (TimeOnly Start, TimeOnly End)? SpanOf(string? value) =>
        value?.Split('-') is { Length: 2 } parts
        && TimeOnly.TryParseExact(parts[0], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
        && TimeOnly.TryParseExact(parts[1], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
        && start != end ? (start, end) : null;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static AttendanceSettingDefinition Definition(string key) => Definitions.First(item => item.Key == key);
}
