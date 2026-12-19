namespace XtraPOS.Api.Audit;

/// <summary>بند في بطاقة الوظيفة: رمز ثابت، اسم، وزن، وما تقرؤه المدققة وما تدخله.</summary>
public sealed record StaffAuditItem(string Code, string Name, int Weight, string Check, string Record);

/// <summary>بطاقة وظيفة من 100 نقطة.</summary>
public sealed record StaffAuditRole(string Code, string Name, string Goal, IReadOnlyList<StaffAuditItem> Items);

/// <summary>فحص واحد كما يدخل الحساب (بلا قاعدة بيانات).</summary>
public sealed record StaffAuditCheckFacts(string ItemCode, string Status, bool Responsible, bool Severe, decimal? Expected, decimal? Actual);

public sealed record StaffAuditItemScore(
    string Code,
    string Name,
    int Weight,
    int Total,
    int Matched,
    int Decided,
    int Pending,
    int NotApplicable,
    decimal? Points,
    string State);

public sealed record StaffAuditScore(
    decimal? Score,
    string? Grade,
    string? Action,
    string State,
    string StateText,
    decimal Coverage,
    int Required,
    int Decided,
    int Matched,
    int Pending,
    int SevereCount,
    decimal Shortage,
    decimal Excess,
    int CountedWeight,
    IReadOnlyList<StaffAuditItemScore> Items);

/// <summary>
/// قواعد «دليل التدقيق المالي وتقييم الموظفين» (19 ديسمبر 2026):
/// نقاط البند = وزنه × المطابق ÷ المحسوم (المحسوم = مطابق + غير مطابق ثبتت مسؤولية الموظف عنه).
/// العلامة = 100 × مجموع النقاط ÷ مجموع أوزان البنود المحتسبة، تُقرَّب مرة واحدة لمنزلة عشرية.
/// «لا ينطبق» يُستبعد. بند واجب بلا فحص محسوم يُستبعد وزنه مؤقتاً وتبقى النتيجة أولية. بلا أي فحص محسوم: لا علامة.
/// التغطية = المحسوم ÷ المطلوب المنطبق × 100.
/// </summary>
public static class StaffAuditRules
{
    public const string Pending = "Pending";
    public const string Matched = "Matched";
    public const string Inquiry = "Inquiry";
    public const string Mismatch = "Mismatch";
    public const string NotApplicable = "NotApplicable";

    public const string FollowUpReferred = "Referred";
    public const string FollowUpCorrected = "Corrected";

    public const string StateNoScore = "NoScore";
    public const string StatePreliminary = "Preliminary";
    public const string StateFinal = "Final";

    public static readonly IReadOnlyList<string> Statuses = [Pending, Matched, Inquiry, Mismatch, NotApplicable];

    public static readonly IReadOnlyList<StaffAuditRole> Roles =
    [
        new("Sales", "موظف المبيعات", "أن تقابل كل بضاعة خرجت فاتورة صحيحة، وأن يُسجَّل ما دفعه الزبون بالطريقة والقيمة الفعليتين.",
        [
            new("SaleRecording", "تسجيل البيع", 30, "قارني تسليم الأصناف بالفاتورة، ثم اختاري فترة كاميرا وابحثي عن فواتير ما رأيتِه.", "رقم الفاتورة أو وقت البيع غير الموجود، والصنف والكمية."),
            new("DrawerCustody", "عهدة الجرار", 25, "قارني عدّ استلام الشيفت وتسليمه بالمحضر والحركات حتى لحظة العد.", "المعدود، فرق النقد، ومرجع العد الثاني عند الاختلاف."),
            new("CreditCollection", "الدين والقبض", 20, "قارني دفع الزبون بالسند والجرار ورصيد الدين. تحققي ممن طلب التأجيل.", "المقبوض المؤكد والمتبقي ومرجع التأكيد."),
            new("Returns", "المرتجع والتبديل", 15, "تحققي من عودة الصنف وقيمته وما استلمه الزبون، حتى لو كان صافي التبديل صفراً.", "الكمية العائدة والمبلغ المردود وموافقة المسؤول."),
            new("PriceDiscount", "السعر والخصم", 10, "راجعي السعر وقت البيع والكمية والعضوية وأي موافقة استثنائية.", "السعر المستحق والفعلي وسبب الفرق."),
        ]),
        new("Store", "أمين المخزن", "تتبّع كل وحدة من استلامها من التاجر حتى خروجها للفرع أو إرجاعها أو إتلافها.",
        [
            new("StockCount", "الجرد والعهدة", 30, "اطلبي عدّاً أعمى لصنف محدد. وحّدي وحدة القياس وراجعي الحركة أثناء العد.", "الكمية المعدودة ووقت العد وفرق الوحدات والتكلفة."),
            new("PurchaseReceipt", "استلام المشتريات", 25, "طابقي طلب الشراء والفاتورة مع ما استُلم فعلاً، بما فيه البونص.", "المفوتر والمستلم والمجاني وحالة النقص."),
            new("StockTransfer", "تحويلات البضاعة", 20, "قارني سند الإرسال بالتحميل والعد المستقل عند الوصول.", "المرسل والمستلم وحامل العهدة والفرق."),
            new("DamageReturn", "التالف والمرتجع", 15, "راجعي معاينة التالف وإذن الإتلاف أو استلام التاجر للمرتجع.", "الكمية ومرجع الموافقة وإثبات التسليم."),
            new("StockAdjust", "تسويات المخزون", 10, "راجعي الكمية قبل التسوية وبعدها واسم المنفذ ومن اعتمدها.", "سبب التعديل ومرجع الجرد والموافقة."),
        ]),
        new("Cashier", "أمين الصندوق المركزي", "يتسلّم تحويلات الفروع ويحفظ النقد ويدفع للتجار. ابدئي من سند إرسال الفرع وتتبّعي المال حتى المستفيد الأخير.",
        [
            new("TransferReceipt", "استلام التحويلات", 30, "قارني سند المرسل بعهدة الناقل والعد المستقل ووقت القبول الفعلي.", "المرسل والمعدود والمقبول ومرجع الاستلام."),
            new("SupplierPayments", "دفعات التجار", 25, "راجعي الرصيد المستحق وأمر الدفع وهوية المستفيد وطابقيها مع إثبات القبض.", "المستحق والمدفوع وطريقة الدفع ورقم السند أو الشيك."),
            new("SafeCustody", "عهدة الخزنة", 20, "اطلبي عدّاً مفاجئاً لكل خزنة وجرار بشكل منفصل وقارني بالحركات.", "النقد الفعلي والفرق لكل عهدة."),
            new("DepositHandover", "الإيداع والتسليم", 15, "تتبّعي المبلغ الخارج للبنك أو لعهدة أخرى حتى يظهر إثبات وصوله.", "المبلغ والتاريخ والوجهة ومرجع الإيداع أو اسم حامل المال."),
            new("ReversalsDocs", "العكس والمستندات", 10, "راجعي أي إلغاء أو عكس واطلبي إثبات عودة المال أو عدم خروجه أصلاً.", "رقم الأصل والعكس وسبب التصحيح ومرجع الدليل."),
        ]),
        new("Finance", "المدير المالي", "تقيّمه الإدارة أو مدقق مستقل وفق ما راجعه واعتمده وعالجه ضمن المهلة، ولا يتحمل تلقائياً أخطاء جميع الفروع.",
        [
            new("FundsReconciliation", "مطابقة الأموال", 25, "راجعي ملف المطابقة اليومي، واكتمال المزامنة وتسويات البنوك والبطاقات والنقد بالطريق.", "عدد الحسابات المطابقة، والفروق التي وثقها وموعد متابعتها."),
            new("ReceivablesApprovals", "الذمم والموافقات", 20, "راجعي كشوف التجار والزبائن واعتماد الدفعات والسقوف والشطب ومنع التكرار.", "مرجع الكشف والموافقة والاستثناء غير المبرر."),
            new("ProfitStock", "الربح والمخزون", 20, "أعيدي حساب عينة من تكلفة المبيعات والهامش. راجعي تفسير فروقات الجرد.", "القيمة المحسوبة والمعلنة ومرجع التحليل."),
            new("VarianceFollowUp", "متابعة الفروقات", 15, "قارني تاريخ فتح الحالة بمهلة التحقيق وقرار المعالجة ودليل التصحيح.", "المسؤول والموعد والإجراء والتأخر إن وجد."),
            new("PermissionsClosing", "الصلاحيات والإقفال", 20, "راجعي فصل المهام وتغييرات الصلاحيات وقيود التسوية وإعادة فتح الفترات.", "رقم التغيير ومن نفّذ ومن اعتمد وتاريخ الإقفال."),
        ]),
    ];

    public static StaffAuditRole? Role(string? code) =>
        Roles.FirstOrDefault(role => string.Equals(role.Code, code?.Trim(), StringComparison.Ordinal));

    public static StaffAuditItem? Item(string? roleCode, string? itemCode) =>
        Role(roleCode)?.Items.FirstOrDefault(item => string.Equals(item.Code, itemCode?.Trim(), StringComparison.Ordinal));

    public static bool IsStatus(string? status) => Statuses.Contains(status ?? "", StringComparer.Ordinal);

    public static string StatusText(string status) => status switch
    {
        Pending => "قيد التدقيق",
        Matched => "مطابق",
        Inquiry => "بحاجة لاستفسار",
        Mismatch => "غير مطابق",
        NotApplicable => "لا ينطبق",
        _ => status,
    };

    /// <summary>المحسوم: مطابق، أو غير مطابق ثبتت مسؤولية الموظف عنه. غير المطابق دون إسناد يبقى معلّقاً ولا يُخصم.</summary>
    public static bool IsDecided(StaffAuditCheckFacts check) =>
        check.Status == Matched || (check.Status == Mismatch && check.Responsible);

    /// <summary>فرق = الفعلي − المتوقع (السالب عجز والموجب زيادة)، فقط عند إدخال القيمتين.</summary>
    public static decimal? Difference(decimal? expected, decimal? actual) =>
        expected is decimal e && actual is decimal a ? a - e : null;

    public static (string Grade, string Action) Grade(decimal score) => score switch
    {
        >= 95m => ("ممتاز", "استمرار المراجعة المعتادة"),
        >= 90m => ("جيد جداً", "متابعة البنود الناقصة"),
        >= 80m => ("جيد", "تدريب محدد وإعادة فحص"),
        >= 70m => ("يحتاج تحسيناً", "خطة متابعة أسبوعية"),
        _ => ("يحتاج مراجعة مكثفة", "توسيع العينة ومراجعة مستقلة"),
    };

    /// <summary>
    /// يتحقق من فحص قبل حفظه. يرجع رسالة الخطأ أو null.
    /// غير المطابق والاستفسار ولا ينطبق تحتاج ملاحظة (السبب)؛ المسؤولية والجسامة لغير المطابق فقط.
    /// </summary>
    public static string? Validate(string? roleCode, string? itemCode, string? status, string? note, string? followUp, decimal? expected, decimal? actual)
    {
        if (Role(roleCode) is null) return "اختر صفة الموظف.";
        if (Item(roleCode, itemCode) is null) return "اختر بند الفحص من بطاقة الوظيفة.";
        if (!IsStatus(status)) return "اختر نتيجة الفحص.";
        if (status is Mismatch or Inquiry or NotApplicable && string.IsNullOrWhiteSpace(note))
        {
            return status == NotApplicable ? "اكتب سبب «لا ينطبق» لاعتماده." : "اكتب الملاحظة: ما الذي اختلف أو ما الدليل المطلوب.";
        }

        if (!string.IsNullOrWhiteSpace(followUp) && followUp is not (FollowUpReferred or FollowUpCorrected)) return "حالة المتابعة غير صالحة.";
        if (expected is decimal e && Math.Abs(e) > 1_000_000_000m || actual is decimal a && Math.Abs(a) > 1_000_000_000m) return "القيمة كبيرة جداً.";
        return null;
    }

    public static StaffAuditScore Score(string roleCode, IEnumerable<StaffAuditCheckFacts> checks)
    {
        var role = Role(roleCode) ?? throw new ArgumentException("Unknown role.", nameof(roleCode));
        var list = checks.ToList();
        var items = new List<StaffAuditItemScore>();
        decimal earned = 0m;
        var counted = 0;
        var preliminary = false;
        foreach (var item in role.Items)
        {
            var rows = list.Where(check => check.ItemCode == item.Code).ToList();
            var notApplicable = rows.Count(check => check.Status == NotApplicable);
            var matched = rows.Count(check => check.Status == Matched);
            var decided = rows.Count(IsDecided);
            var pending = rows.Count - notApplicable - decided;
            decimal? points = null;
            string state;
            if (rows.Count > 0 && notApplicable == rows.Count)
            {
                state = "Excluded";
            }
            else if (decided == 0)
            {
                state = "Missing";
                preliminary = true;
            }
            else
            {
                points = item.Weight * (decimal)matched / decided;
                earned += points.Value;
                counted += item.Weight;
                state = pending > 0 ? "Partial" : "Done";
                if (pending > 0) preliminary = true;
            }

            items.Add(new StaffAuditItemScore(item.Code, item.Name, item.Weight, rows.Count, matched, decided, pending, notApplicable,
                points is decimal p ? Math.Round(p, 1, MidpointRounding.AwayFromZero) : null, state));
        }

        var roleRows = list.Where(check => role.Items.Any(item => item.Code == check.ItemCode)).ToList();
        var required = roleRows.Count(check => check.Status != NotApplicable);
        var decidedTotal = roleRows.Count(IsDecided);
        var matchedTotal = roleRows.Count(check => check.Status == Matched);
        var coverage = required == 0 ? 0m : Math.Round(100m * decidedTotal / required, 1, MidpointRounding.AwayFromZero);
        decimal? score = counted == 0 ? null : Math.Round(100m * earned / counted, 1, MidpointRounding.AwayFromZero);
        var state2 = score is null ? StateNoScore : preliminary ? StatePreliminary : StateFinal;
        var stateText = state2 switch
        {
            StateNoScore => "لا علامة: لا يوجد فحص محسوم",
            StatePreliminary => "أولية: توجد بنود أو فحوص غير محسومة",
            _ => "مكتملة وجاهزة للاعتماد",
        };
        var (grade, action) = score is decimal value ? Grade(value) : ((string?)null, (string?)null);
        var differences = roleRows.Select(check => Difference(check.Expected, check.Actual)).OfType<decimal>().ToList();
        return new StaffAuditScore(
            score,
            grade,
            action,
            state2,
            stateText,
            coverage,
            required,
            decidedTotal,
            matchedTotal,
            required - decidedTotal,
            roleRows.Count(check => check.Severe && check.Status == Mismatch),
            differences.Where(value => value < 0).Sum(value => -value),
            differences.Where(value => value > 0).Sum(),
            counted,
            items);
    }

    /// <summary>أول يوم في الشهر لأي تاريخ (فترة العلامة الشهرية).</summary>
    public static DateOnly MonthStart(DateOnly day) => new(day.Year, day.Month, 1);
}
