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
    public static async Task ApplySaleNumberAsync(SqlCommand insert, Guid branchId, CancellationToken cancellationToken)
    {
        if (Current is null) return;
        insert.CommandText = insert.CommandText.Replace("NEXT VALUE FOR dbo.SaleNumberSequence", "@followerSaleNumber", StringComparison.Ordinal);
        await AddSaleNumberAsync(insert, branchId, cancellationToken);
    }

    /// <summary>يضيف @followerSaleNumber للأمر عند البيع من الحاسوب التابع: أكبر رقم في كتلة النقطة + 1.</summary>
    public static async Task AddSaleNumberAsync(SqlCommand insert, Guid branchId, CancellationToken cancellationToken)
    {
        if (Current is not { } route) return;
        var (first, last) = SaleNumberRange(route.PosNumber);
        await using var next = new SqlCommand(
            """
            SELECT ISNULL(MAX(SaleNumber), @first - 1) + 1
            FROM dbo.Sales WITH (UPDLOCK, HOLDLOCK)
            WHERE BranchID = @branch AND SaleNumber BETWEEN @first AND @last;
            """,
            insert.Connection,
            insert.Transaction);
        next.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        next.Parameters.Add("@first", SqlDbType.BigInt).Value = first;
        next.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
        var number = Convert.ToInt64(await next.ExecuteScalarAsync(cancellationToken));
        if (number > last) throw new InvalidOperationException("Follower point sale numbers are exhausted.");
        insert.Parameters.Add("@followerSaleNumber", SqlDbType.BigInt).Value = number;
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
            "/api/device-settings/current",
        ];
        return prefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// شاشات البيع التي لم تُبنَ بعد على المركز (الدين، الصندوق، التحويلات، المشتريات، الاستعلام...): تُرفض للحاسوب التابع
    /// برسالة واضحة، بدل أن تقرأ قاعدة الموقع نفسه.
    /// </summary>
    public static bool IsUnavailablePath(PathString path)
    {
        if (IsSalePath(path)) return false;
        string[] prefixes =
        [
            "/api/pos",
            "/api/cash-drawer",
            "/api/cash-errors",
            "/api/cash-transfers",
            "/api/purchases",
            "/api/central",
            "/api/quick-items",
            "/api/device-settings",
            "/api/local-printer",
            "/api/operations",
        ];
        return prefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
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
            IF NOT EXISTS (SELECT 1 FROM dbo.POSStations WHERE StationID = @device)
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
