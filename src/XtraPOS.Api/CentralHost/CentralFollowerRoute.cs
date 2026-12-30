using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// قرار المالك (12 ديسمبر 2026): حاسوب «الفرع التابع» في شركة مركزية يبيع على قاعدة المركز مباشرة،
/// ويتعطل بتعطل الإنترنت. كل عملية تأخذ اسم الفرع المختار واسم ورقم النقطة التابعة.
/// داخل طلب بيع من الحاسوب التابع على الموقع العام، «قاعدة الفرع» هي قاعدة المركز (لهذا الطلب وحده).
/// </summary>
public sealed record CentralFollowerRoute(
    XtraPOS.Api.Sync.SqlEndpointSettings Central,
    Guid DeviceId,
    Guid BusinessId,
    Guid BranchId,
    int PosNumber)
{
    public string ConnectionString { get; } = Central.BuildConnectionString(Central.DatabaseName);

    public string DatabaseName => Central.DatabaseName;

    /// <summary>
    /// إعدادات الفرع (SystemSettings) غير موجودة على المركز: فرع الحاسوب التابع ومنشأته من ربطه.
    /// null لأي مفتاح آخر أو خارج البيع من الحاسوب التابع.
    /// </summary>
    public static Guid? Setting(string key) => Current switch
    {
        null => null,
        var route when string.Equals(key, "BranchID", StringComparison.Ordinal) => route.BranchId,
        var route when string.Equals(key, "BusinessID", StringComparison.Ordinal) => route.BusinessId,
        _ => null,
    };

    private static readonly AsyncLocal<CentralFollowerRoute?> Active = new();

    public static CentralFollowerRoute? Current => Active.Value;

    public static void Set(CentralFollowerRoute? route) => Active.Value = route;

    /// <summary>أرقام فواتير النقطة التابعة: كتلة خاصة بها (النقطة 3: من 300000001)، فلا تتصادم مع أرقام الفرع التي تصل المركز.</summary>
    public const long SaleNumberBlock = 100_000_000;

    /// <summary>رقم محطة النقطة التابعة على المركز: بعيد عن أرقام محطات الفروع (1، 2، ...) التي تُنسخ للمركز.</summary>
    public const int StationNumberBase = 100_000;

    public static int StationNumber(int posNumber) => StationNumberBase + posNumber;

    public static (long First, long Last) SaleNumberRange(int posNumber) =>
        (posNumber * SaleNumberBlock + 1, (posNumber + 1) * SaleNumberBlock - 1);

    /// <summary>جزء SQL لرقم الفاتورة: تسلسل الفرع عادة، أو رقم النقطة التابعة المحسوب مسبقاً.</summary>
    public static string SaleNumberSql => Current is null ? "NEXT VALUE FOR dbo.SaleNumberSequence" : "@followerSaleNumber";

    /// <summary>
    /// أمر إدخال فاتورة يستعمل تسلسل الفرع: من الحاسوب التابع يُستبدل التسلسل (غير موجود على المركز) برقم النقطة.
    /// يُستدعى بعد ضبط معاملة الأمر.
    /// </summary>
    public static async Task ApplySaleNumberAsync(SqlCommand insert, Guid branchId, CancellationToken cancellationToken, long? preferredNumber = null)
    {
        if (Current is null) return;
        insert.CommandText = insert.CommandText.Replace("NEXT VALUE FOR dbo.SaleNumberSequence", "@followerSaleNumber", StringComparison.Ordinal);
        await AddSaleNumberAsync(insert, branchId, cancellationToken, preferredNumber);
    }

    /// <summary>
    /// يضيف @followerSaleNumber للأمر عند البيع من الحاسوب التابع: أكبر رقم في كتلة النقطة + 1.
    /// بيع دون اتصال (preferredNumber): الرقم المطبوع على فاتورته إن كان في كتلة النقطة وغير مستعمل.
    /// </summary>
    public static async Task AddSaleNumberAsync(SqlCommand insert, Guid branchId, CancellationToken cancellationToken, long? preferredNumber = null)
    {
        if (Current is not { } route) return;
        var (first, last) = SaleNumberRange(route.PosNumber);
        await using var next = new SqlCommand(
            """
            IF @preferred BETWEEN @first AND @last
               AND NOT EXISTS (SELECT 1 FROM dbo.Sales WITH (UPDLOCK, HOLDLOCK) WHERE BranchID = @branch AND SaleNumber = @preferred)
                SELECT @preferred;
            ELSE
                SELECT ISNULL(MAX(SaleNumber), @first - 1) + 1
                FROM dbo.Sales WITH (UPDLOCK, HOLDLOCK)
                WHERE BranchID = @branch AND SaleNumber BETWEEN @first AND @last;
            """,
            insert.Connection,
            insert.Transaction);
        next.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        next.Parameters.Add("@first", SqlDbType.BigInt).Value = first;
        next.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
        next.Parameters.Add("@preferred", SqlDbType.BigInt).Value = (object?)preferredNumber ?? DBNull.Value;
        var number = Convert.ToInt64(await next.ExecuteScalarAsync(cancellationToken));
        if (number > last) throw new InvalidOperationException("Follower point sale numbers are exhausted.");
        insert.Parameters.Add("@followerSaleNumber", SqlDbType.BigInt).Value = number;
    }

    /// <summary>
    /// الرقم التالي لفاتورة هذه النقطة التابعة (للقراءة فقط): يحفظه الحاسوب ليرقّم فواتيره دون اتصال بالترتيب نفسه.
    /// null خارج الحاسوب التابع.
    /// </summary>
    public static async Task<long?> NextSaleNumberAsync(Guid branchId, CancellationToken cancellationToken)
    {
        if (Current is not { } route) return null;
        var (first, _) = SaleNumberRange(route.PosNumber);
        await using var connection = new SqlConnection(route.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var next = new SqlCommand(
            """
            SELECT ISNULL(MAX(SaleNumber), @first - 1) + 1
            FROM dbo.Sales
            WHERE BranchID = @branch AND SaleNumber BETWEEN @first AND @last;
            """,
            connection);
        var (_, last) = SaleNumberRange(route.PosNumber);
        next.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        next.Parameters.Add("@first", SqlDbType.BigInt).Value = first;
        next.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
        return Convert.ToInt64(await next.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>
    /// مسارات البيع وحدها تُوجَّه إلى المركز. الجرد والنواقص والدخول وربط الجهاز لها مسارها الخاص بالمركز.
    /// </summary>
    public static bool IsSalePath(PathString path)
    {
        string[] prefixes =
        [
            "/api/pos/checkout",
            "/api/pos/cash-session",
            "/api/pos/held-sales",
            "/api/pricing",
            "/api/items",
            "/api/quick-items/current",
            "/api/customers",
            // القيم الأولية: تُقرأ وتُحفظ على المركز مباشرة (CentralPosDeviceSettings).
            "/api/device-settings",
            // «أجهزة الشركة» في شاشة الترخيص (المدير): سجل نقاط المركز مباشرة.
            "/api/device-admin",
            // تحويل البضاعة يعمل أصلاً على المركز: من الحاسوب التابع يُكتب عليه مباشرة (13 ديسمبر 2026).
            "/api/transfers",
            // ديسمبر 2026 (المالك: «اجعل كل هذه متاحة»): ما يكتب على المركز مباشرة بالشكل الذي تصل به عمليات الفروع.
            "/api/quick-items",
            "/api/cash-errors",
            "/api/users",
            "/api/finance",
            "/api/pos/wifi",
            "/api/ai",
            // الجرار: العدّ والقرار وفئات النقد وتحويل المال والنفقات والميزانية (تُكتب على المركز مُرحَّلة).
            "/api/cash-drawer",
            "/api/cash-transfers",
            "/api/cash-expenses",
            "/api/cash-budgets",
            // «تقييم الموظفين»: الفحوص والاعتماد على المركز أصلاً.
            "/api/staff-audit",
            // «الدوام»: دخول الموظف وخروجه على المركز (الترحيل 092).
            "/api/attendance",
            // «مهامي اليومية»: على المركز (الترحيل 099).
            "/api/daily-tasks",
            // «الرواتب والمستحقات» و«مستحقاتي»: على المركز (الترحيل 103).
            "/api/payroll",
            // «أهداف البائعين» و«ملاحظات الزبائن»: على المركز أصلاً (الترحيل 088).
            "/api/seller-targets",
            // «العروض والحزم»: على المركز (الترحيل 096).
            "/api/offers",
            // «طباعة الباركود»: أصناف المركز وأسعاره، وسجل الطباعة عليه (الترحيل 110).
            "/api/labels",
            "/api/customer-feedback",
            // الدين: البيع بالآجل والتحصيل وعكس الدين، يُحجز ويُثبَّت على المركز مرة واحدة.
            "/api/pos/credit-sales",
            "/api/pos/credit-collections",
            "/api/pos/credit-reversals",
            "/api/pos/credit-debt-reversals",
            // المشتريات: الفواتير على المركز (الترحيل 066)، والكمية على رصيد المركز فوراً، ودفعات التجار على المركز أصلاً.
            "/api/purchases",
            // التحقق من العضوية بالـQR أثناء البيع: الطلب على مركز الشركة، وصفحة الزبون تكمله عليه.
            "/api/pos/membership-verifications",
            "/api/pos/membership-counter",
            // دخول الزبون برسالة واتساب: البحث عنه وربط رقمه على مركز الشركة.
            "/api/pos/whatsapp-entry",
            // «تحديث الأسعار»: الحاسوب التابع يقرأ أسعار المركز مباشرة، فلا شيء يُسحب (جواب فوري).
            "/api/central/refresh-prices",
        ];
        return prefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// مسارات خاصة بالموقع نفسه (الدخول، ربط الجهاز، الترخيص، التحديث...): لا تُوجَّه للمركز.
    /// </summary>
    /// <summary>طابعة جهاز الكاشير ودرجه عبر برنامج الفرع (/api/local-printer).</summary>
    public static bool IsLocalPrinterPath(PathString path) =>
        path.StartsWithSegments("/api/local-printer", StringComparison.OrdinalIgnoreCase);

    public const string BrowserPrintMessage =
        "النقطة التابعة تعمل من المتصفح بلا برنامج الفرع: يُطبع الوصل من نافذة طباعة المتصفح، ويُفتح الدرج بالمنفذ التسلسلي أو مع طباعة الوصل.";

    /// <summary>
    /// جواب /api/local-printer للحاسوب التابع: «غير مدعوم» بدل 403، فتطبع الشاشة الوصل من المتصفح
    /// (printReceipt) وتعرض سبب عدم ظهور الطابعات (listLocalPrinters).
    /// </summary>
    public static readonly object BrowserPrintAnswer = new
    {
        ok = false,
        unsupported = true,
        supported = false,
        printers = Array.Empty<object>(),
        message = BrowserPrintMessage,
    };

    public static bool IsSiteOwnPath(PathString path)
    {
        string[] prefixes =
        [
            "/api/central-host",
            "/api/setup",
            "/api/auth",
            "/api/passkey",
            "/api/license",
            "/api/license-gate",
            "/api/local-update",
            "/api/branch-agent",
            "/api/vendor",
            // «افتح محلك»: يقرأ منصة الموقع ومركز المحل بنفسه، من جهاز مربوط أو غير مربوط.
            "/api/cloud",
            "/api/diagnostics",
            "/api/bootstrap",
            "/api/membership",
            // الجرد والنواقص تقرأ المركز بنفسها للجهاز التابع (InventoryCountService).
            "/api/inventory",
            "/api/shortages",
        ];
        return prefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// قرار المالك (13 ديسمبر 2026): الحاسوب التابع يفتح تطبيق الفرع كاملاً، وكل بياناته من المركز مباشرة.
    /// القراءة (GET) لكل مسارات الفرع تُوجَّه للمركز. الكتابة تُوجَّه فقط لمسارات البيع التي بُنيت على المركز.
    /// </summary>
    public static bool RoutesToCentral(PathString path, string method)
    {
        if (!path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) || IsSiteOwnPath(path)) return false;
        if (IsSalePath(path)) return true;
        return !IsUnavailablePath(path, method);
    }

    /// <summary>
    /// ما لم يُبنَ بعد على المركز: كتابة الدين والصندوق والتحويلات والمشتريات وغيرها، وشؤون الجهاز المحلي
    /// (إعادة التهيئة، المزامنة، الطابعة المحلية). تُرفض برسالة واضحة بدل أن تكتب في قاعدة الموقع نفسه.
    /// </summary>
    public static bool IsUnavailablePath(PathString path, string method = "POST")
    {
        if (!path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) || IsSiteOwnPath(path) || IsSalePath(path)) return false;
        string[] deviceOnly = ["/api/device", "/api/devices", "/api/sync", "/api/local-printer"];
        if (deviceOnly.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))) return true;
        return !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method);
    }

    public const string Unavailable = "هذه الشاشة غير متاحة بعد على النقطة التابعة.";

    /// <summary>
    /// المحطة والجهاز على المركز (مرة لكل جهاز): الفاتورة وجلسة الصندوق مربوطتان بهما.
    /// اسم المحطة = اسم النقطة التابعة، ورقمها = StationNumberBase + رقم النقطة.
    /// </summary>
    public static async Task EnsureStationAsync(SqlConnection central, HostDevice device, CancellationToken cancellationToken)
    {
        var key = $"{central.DataSource}|{central.Database}|{device.DeviceId:N}|{device.DeviceName}";
        if (EnsuredStations.ContainsKey(key)) return;
        await using var command = new SqlCommand(
            """
            -- أول فتح للجهاز يرسل طلبات كثيرة معاً: واحد يُنشئ المحطة والبقية تنتظره.
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            IF NOT EXISTS (SELECT 1 FROM dbo.POSStations WITH (UPDLOCK, HOLDLOCK) WHERE StationID = @device)
                INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName, IsActive, CreatedAt)
                VALUES (@device, @branch, @number, @name, 1, SYSUTCDATETIME());
            ELSE
                UPDATE dbo.POSStations SET StationName = @name, IsActive = 1
                WHERE StationID = @device AND (StationName <> @name OR IsActive = 0);

            IF NOT EXISTS (SELECT 1 FROM dbo.Devices WHERE DeviceID = @device)
                INSERT INTO dbo.Devices (DeviceID, BranchID, StationID, DeviceName, DeviceType, IsActive, RegisteredAt, CreatedAt)
                VALUES (@device, @branch, @device, @name, N'POS', 1, SYSUTCDATETIME(), SYSUTCDATETIME());
            ELSE
                UPDATE dbo.Devices SET DeviceName = @name, IsActive = 1
                WHERE DeviceID = @device AND (DeviceName <> @name OR IsActive = 0);
            COMMIT;
            """,
            central);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = device.DeviceId;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = device.BranchId;
        command.Parameters.Add("@number", SqlDbType.Int).Value = StationNumber(device.PosNumber);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = device.DeviceName.Length > 100 ? device.DeviceName[..100] : device.DeviceName;
        await command.ExecuteNonQueryAsync(cancellationToken);
        EnsuredStations[key] = true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> EnsuredStations = new(StringComparer.Ordinal);
}
