using System.Collections.Concurrent;
using System.Data;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.CentralHost;

public sealed record HostUser(
    Guid UserId,
    string Username,
    string DisplayName,
    string? FullName,
    bool MustChangePassword);

public sealed record HostDevice(
    Guid DeviceId,
    Guid BusinessId,
    Guid BranchId,
    int PosNumber,
    string DeviceName,
    string Platform,
    DateTime RegisteredAt,
    string BranchName,
    string BranchType,
    string BusinessName,
    string? BusinessDisplayName);

public sealed class CentralHostException(string message, int status = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>طلبات ربط موبايل قصيرة العمر (10 دقائق) بعد دخول مدير على المركز.</summary>
public sealed class CentralHostPairings
{
    private readonly ConcurrentDictionary<string, (Guid UserId, bool Admin, Guid? CompanyId, bool PhoneOnly, DateTime ExpiresAt)> grants = new(StringComparer.Ordinal);

    /// <param name="companyId">الموقع العام: شركة المدير (من رمز الشركة)، فلا يُستعمل الرمز مع شركة أخرى.</param>
    /// <param name="phoneOnly">موظف أثبت رقم موبايله: يربط موبايلاً فقط.</param>
    public string Issue(Guid userId, bool admin, Guid? companyId = null, bool phoneOnly = false)
    {
        var now = DateTime.UtcNow;
        foreach (var stale in grants.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToList())
        {
            grants.TryRemove(stale, out _);
        }

        var token = CentralHostRules.NewToken(32);
        grants[token] = (userId, admin, companyId, phoneOnly, now.AddMinutes(CentralHostRules.PairingMinutes));
        return token;
    }

    public (Guid UserId, bool Admin, Guid? CompanyId, bool PhoneOnly)? Peek(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !grants.TryGetValue(token, out var grant)) return null;
        if (grant.ExpiresAt <= DateTime.UtcNow)
        {
            grants.TryRemove(token, out _);
            return null;
        }

        return (grant.UserId, grant.Admin, grant.CompanyId, grant.PhoneOnly);
    }

    public void Consume(string? token)
    {
        if (!string.IsNullOrWhiteSpace(token)) grants.TryRemove(token, out _);
    }
}

/// <summary>
/// الهوية على خادم المركز: المستخدمون وأدوارهم وصلاحياتهم ووصولهم للفروع من XtraPOS_Central (المركز مرجع المستخدمين)،
/// والموبايلات من dbo.CentralMobileDevices (ترحيل المركز 048). لا شيء يُنسخ إلى الموبايل.
/// </summary>
public sealed class CentralHostIdentity(
    SyncEndpointStore endpoints,
    PasswordService passwords,
    IHttpContextAccessor httpContext,
    CentralHostMode? centralHostMode = null,
    XtraPOS.Api.Platform.CompanyCentralResolver? companies = null)
{
    public const string CentralUnavailable = "تعذر الاتصال بقاعدة المركز. حاول بعد قليل.";
    public const string InvalidCredentials = AuthService.InvalidCredentialsMessage;

    /// <summary>
    /// الجهاز التابع (حاسوب أو موبايل) يرسل هذا الرأس مع كل طلب. على الموقع العام (app.vellpos.com) تُعامل
    /// طلباته وحدها بهوية المركز، وباقي الأجهزة كما هي. على خادم المركز وحده: كل الطلبات.
    /// </summary>
    public const string FollowerHeader = "X-Device-Kind";
    public const string FollowerValue = "Follower";

    public bool Handles(HttpContext? http) =>
        centralHostMode is not null
        || (http is not null && string.Equals(http.Request.Headers[FollowerHeader], FollowerValue, StringComparison.Ordinal));

    public bool HandlesCurrent() => Handles(httpContext.HttpContext);

    /// <summary>موبايل جديد على الموقع العام: رمز الشركة يحدد مركزها قبل أن يُربط الجهاز.</summary>
    public const string CompanyJoinHeader = "X-Company-Join";

    private XtraPOS.Api.Platform.CompanyCentral? company;
    private bool companyResolved;

    /// <summary>
    /// الخطوة 3: على الموقع العام مركز الطلب هو مركز شركة الجهاز (المنصّة): رمز الشركة لموبايل جديد،
    /// أو رقم الجهاز لموبايل مربوط. جهاز غير مسجّل في المنصّة يبقى مؤقتاً على المركز الثابت للموقع.
    /// خادم مركز مستقل: مركزه هو ما أُعدّ عليه.
    /// </summary>
    public async Task<SqlEndpointSettings?> ReadSettingsAsync(CancellationToken cancellationToken) =>
        (await CurrentCompanyAsync(cancellationToken))?.Central
        ?? await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);

    /// <summary>شركة هذا الطلب من المنصّة (مرة واحدة لكل طلب). null خارج الموقع العام أو لجهاز غير مسجّل.</summary>
    public async Task<XtraPOS.Api.Platform.CompanyCentral?> CurrentCompanyAsync(CancellationToken cancellationToken)
    {
        if (companyResolved) return company;
        if (centralHostMode is null && companies is { Enabled: true } && httpContext.HttpContext?.Request is { } request)
        {
            var joinCode = request.Headers[CompanyJoinHeader].ToString();
            if (!string.IsNullOrWhiteSpace(joinCode))
            {
                company = await companies.ForJoinCodeAsync(joinCode, cancellationToken);
            }
            else if (Guid.TryParse(request.Headers["X-Device-Id"], out var deviceId))
            {
                company = await companies.ForDeviceAsync(deviceId, cancellationToken);
            }
        }

        companyResolved = true;
        return company;
    }

    /// <summary>الموقع العام مع منصّة مُعدّة: موبايل جديد لا يُربط إلا برمز شركته.</summary>
    public bool RequiresJoinCode => centralHostMode is null && companies is { Enabled: true };
    private const string CacheKey = "XtraPOS.CentralHost.Session";

    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var settings = await ReadSettingsAsync(cancellationToken)
            ?? throw new CentralHostException("لم يُربط الموقع بالإدارة المركزية بعد.", StatusCodes.Status503ServiceUnavailable);
        var connection = new SqlConnection(settings.BuildConnectionString(settings.DatabaseName));
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException)
        {
            await connection.DisposeAsync();
            throw new CentralHostException(CentralUnavailable, StatusCodes.Status503ServiceUnavailable);
        }
    }

    // ------------------------------------------------------------------
    // المستخدمون
    // ------------------------------------------------------------------

    /// <summary>يتحقق من اسم المستخدم وكلمة المرور على المركز. null عند الخطأ (رسالة واحدة لكل الحالات).</summary>
    public async Task<HostUser?> VerifyAsync(SqlConnection central, string? username, string? password, CancellationToken cancellationToken)
    {
        var name = (username ?? "").Trim();
        if (name.Length == 0 || string.IsNullOrEmpty(password) || name.Length > AccountIdentity.UsernameMaxLength) return null;
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) UserID, Username, DisplayName, FullName, PasswordHash, IsActive, MustChangePassword
            FROM dbo.Users
            WHERE NormalizedUsername = @name OR EmployeeNumber = @number
            ORDER BY CASE WHEN NormalizedUsername = @name THEN 0 ELSE 1 END;
            """,
            central);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = AccountIdentity.NormalizeUsername(name);
        command.Parameters.Add("@number", SqlDbType.NVarChar, 50).Value = name.Length > 50 ? name[..50] : name;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var user = new HostUser(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetBoolean(6));
        var hash = reader.GetString(4);
        if (!reader.GetBoolean(5)) return null;
        var check = passwords.Verify(new AppUser { UserId = user.UserId, Username = user.Username }, hash, password);
        return check == PasswordVerificationResult.Failed ? null : user;
    }

    /// <summary>
    /// قائمة الاقتراحات في شاشة دخول الجهاز التابع: النشطون الذين يُقبل دخولهم على فرعه (كشرط HasBranchAccessAsync)،
    /// لجهاز مربوط فقط. من لا رقم له يظهر باسم المستخدم. null عند تعذر المركز أو جهاز غير مربوط.
    /// </summary>
    public async Task<IReadOnlyList<LoginEmployee>?> ListLoginEmployeesAsync(HttpContext http, CancellationToken cancellationToken)
    {
        try
        {
            await using var central = await OpenAsync(cancellationToken);
            var device = await ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null) return null;
            await using var command = new SqlCommand(
                """
                SELECT COALESCE(NULLIF(LTRIM(RTRIM(u.EmployeeNumber)), N''), u.Username), u.DisplayName, u.FullName
                FROM dbo.Users AS u
                WHERE u.IsActive = 1
                  AND (EXISTS (
                        SELECT 1
                        FROM dbo.UserBranchAccess AS access
                        JOIN dbo.Branches AS granted ON granted.BranchID = access.BranchID
                        JOIN dbo.Branches AS device ON device.BranchID = @branch
                        WHERE access.UserID = u.UserID AND access.IsActive = 1
                          AND (access.BranchID = @branch
                               OR (granted.BranchName = device.BranchName AND granted.BusinessID = device.BusinessID)))
                       OR EXISTS (
                        SELECT 1
                        FROM dbo.UserRoles AS userRole
                        JOIN dbo.Roles AS role ON role.RoleID = userRole.RoleID AND role.IsActive = 1
                        WHERE userRole.UserID = u.UserID AND role.RoleCode = @admin));
                """,
                central);
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = device.BranchId;
            command.Parameters.Add("@admin", SqlDbType.NVarChar, 50).Value = RoleCodes.Admin;
            var rows = new List<(string Number, string? DisplayName, string? FullName)>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }

            return LoginEmployeeList.Build(rows);
        }
        catch (Exception error) when (error is CentralHostException or SqlException)
        {
            return null;
        }
    }

    public static async Task<HostUser?> ReadUserAsync(SqlConnection central, Guid userId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT UserID, Username, DisplayName, FullName, MustChangePassword FROM dbo.Users WHERE UserID = @id AND IsActive = 1;",
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = userId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new HostUser(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetBoolean(4));
    }

    public static async Task<IReadOnlyList<string>> PermissionsAsync(SqlConnection central, Guid userId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(EffectivePermissions.Sql, central);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        var codes = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) codes.Add(reader.GetString(0));
        return codes;
    }

    private static async Task<IReadOnlyList<RoleInfo>> RolesAsync(SqlConnection central, Guid userId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT role.RoleCode, role.RoleName
            FROM dbo.UserRoles AS userRole
            JOIN dbo.Roles AS role ON role.RoleID = userRole.RoleID AND role.IsActive = 1
            WHERE userRole.UserID = @user;
            """,
            central);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        var roles = new List<RoleInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) roles.Add(new RoleInfo(reader.GetString(0), reader.GetString(1)));
        return roles;
    }

    /// <summary>
    /// وصول المستخدم لفرع الموبايل. الفرع المكرر على المركز (نفس الاسم ونفس المنشأة) يُعدّ فرعاً واحداً،
    /// كما في «تقرير الجرد». صاحب System.Administer يصل لكل الفروع.
    /// </summary>
    public static async Task<bool> HasBranchAccessAsync(SqlConnection central, Guid userId, Guid branchId, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken)
    {
        if (permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)) return true;
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS (
                SELECT 1
                FROM dbo.UserBranchAccess AS access
                JOIN dbo.Branches AS granted ON granted.BranchID = access.BranchID
                JOIN dbo.Branches AS device ON device.BranchID = @branch
                WHERE access.UserID = @user AND access.IsActive = 1
                  AND (access.BranchID = @branch
                       OR (granted.BranchName = device.BranchName AND granted.BusinessID = device.BusinessID))
            ) THEN 1 ELSE 0 END;
            """,
            central);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    // ------------------------------------------------------------------
    // الموبايلات
    // ------------------------------------------------------------------

    public static async Task<HostDevice?> ReadDeviceAsync(SqlConnection central, HttpRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.Headers["X-Device-Id"], out var deviceId)) return null;
        return await ReadDeviceAsync(central, deviceId, request.Headers["X-Device-Token"].ToString(), cancellationToken);
    }

    public static async Task<HostDevice?> ReadDeviceAsync(SqlConnection central, Guid deviceId, string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        if (!await TableExistsAsync(central, "dbo.CentralMobileDevices", cancellationToken)) return null;
        await using var command = new SqlCommand(
            """
            SELECT device.DeviceID, device.BusinessID, device.BranchID, device.PosNumber, device.DeviceName, device.Platform,
                   device.RegisteredAt, branch.BranchName, branch.BranchType, business.BusinessName, business.BusinessDisplayName,
                   device.DeviceTokenHash,
                   CASE WHEN device.IsActive = 1 AND branch.IsActive = 1 AND ISNULL(registry.Status, N'Active') = N'Active' THEN 1 ELSE 0 END
            FROM dbo.CentralMobileDevices AS device
            JOIN dbo.Branches AS branch ON branch.BranchID = device.BranchID
            JOIN dbo.Businesses AS business ON business.BusinessID = branch.BusinessID
            LEFT JOIN dbo.CentralPosRegistry AS registry ON registry.PosNumber = device.PosNumber AND registry.DeviceID = device.DeviceID
            WHERE device.DeviceID = @id;
            """,
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = deviceId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var hash = (byte[])reader.GetValue(11);
        if (reader.GetInt32(12) != 1 || !DeviceTokenService.Matches(hash, token)) return null;
        return new HostDevice(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetInt32(3),
            reader.GetString(4),
            reader.GetString(5),
            DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10));
    }

    public const string StoppedByAdmin = "أوقف المدير هذا الجهاز من «أجهزة الشركة» في شاشة الترخيص. تواصل مع المدير ليعيد تشغيله.";

    /// <summary>
    /// جهاز تابع رمزه صحيح لكن المدير أوقفه (نقطته Stopped): يُعرض له سبب واضح بدل شاشة الربط،
    /// ولا يُمسح ربطه من الجهاز، فيعود للعمل إن أعاد المدير تشغيله.
    /// </summary>
    public static async Task<bool> IsStoppedAsync(SqlConnection central, HttpRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.Headers["X-Device-Id"], out var deviceId)) return false;
        var token = request.Headers["X-Device-Token"].ToString();
        if (string.IsNullOrWhiteSpace(token)) return false;
        if (!await TableExistsAsync(central, "dbo.CentralMobileDevices", cancellationToken)) return false;
        await using var command = new SqlCommand(
            """
            SELECT device.DeviceTokenHash
            FROM dbo.CentralMobileDevices AS device
            JOIN dbo.CentralPosRegistry AS registry ON registry.PosNumber = device.PosNumber AND registry.DeviceID = device.DeviceID
            WHERE device.DeviceID = @id AND registry.Status = N'Stopped';
            """,
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = deviceId;
        return await command.ExecuteScalarAsync(cancellationToken) is byte[] hash && DeviceTokenService.Matches(hash, token);
    }

    public static async Task<bool> TableExistsAsync(SqlConnection central, string name, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(@name, N'U') IS NULL THEN 0 ELSE 1 END;", central);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 256).Value = name;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    /// <summary>
    /// «أجهزة الشركة» في شاشة الترخيص: آخر موظف دخل على هذا الجهاز التابع (الترحيل 074).
    /// لا يمنع الدخول إن لم تُحدَّث القاعدة بعد.
    /// </summary>
    public static async Task RecordLoginAsync(SqlConnection central, Guid deviceId, Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand(
                """
                IF COL_LENGTH(N'dbo.CentralMobileDevices', N'LastUserID') IS NOT NULL
                    EXEC sys.sp_executesql
                        N'UPDATE dbo.CentralMobileDevices SET LastUserID = @user, LastLoginAt = SYSUTCDATETIME(), LastSeenAt = SYSUTCDATETIME() WHERE DeviceID = @id;',
                        N'@user uniqueidentifier, @id uniqueidentifier',
                        @user = @user, @id = @id;
                """,
                central);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = deviceId;
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException)
        {
        }
    }

    public static async Task TouchAsync(SqlConnection central, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("UPDATE dbo.CentralMobileDevices SET LastSeenAt = SYSUTCDATETIME() WHERE DeviceID = @id;", central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = deviceId;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>الفروع التي يختار منها المدير «الفرع الأصيل»: الفعالة غير المخازن، بلا تكرار أسماء.</summary>
    public static async Task<IReadOnlyList<HostBranch>> BranchesForAsync(SqlConnection central, Guid userId, bool admin, CancellationToken cancellationToken)
    {
        var withStatus = await TableExistsAsync(central, "dbo.BranchSnapshotStatus", cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT branch.BranchID, branch.BranchName, branch.BranchType, branch.BusinessID, business.BusinessName, business.BusinessDisplayName,
                   {(withStatus ? "status.LastPushAt" : "CAST(NULL AS datetime2(0))")}
            FROM dbo.Branches AS branch
            JOIN dbo.Businesses AS business ON business.BusinessID = branch.BusinessID
            {(withStatus ? "LEFT JOIN dbo.BranchSnapshotStatus AS status ON status.BranchID = branch.BranchID" : "")}
            WHERE branch.IsActive = 1 AND ISNULL(branch.BranchType, N'') <> N'Warehouse'
              AND (@admin = 1 OR EXISTS (
                    SELECT 1 FROM dbo.UserBranchAccess AS access
                    JOIN dbo.Branches AS granted ON granted.BranchID = access.BranchID
                    WHERE access.UserID = @user AND access.IsActive = 1
                      AND (access.BranchID = branch.BranchID
                           OR (granted.BranchName = branch.BranchName AND granted.BusinessID = branch.BusinessID))));
            """,
            central);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@admin", SqlDbType.Bit).Value = admin;
        var rows = new List<HostBranch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new HostBranch(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetGuid(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)));
        }

        return CentralHostRules.DistinctBranches(rows);
    }

    public static async Task<int> SuggestPosNumberAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
        {
            await PointNumberCleanup.FreeUnusedAsync(central, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return PosNumberAllocator.SuggestNext(await UsedPointNumbersAsync(central, null, cancellationToken));
    }

    /// <summary>
    /// الأرقام المستعملة: سجل نقاط المركز، ونقاط البيع (POSStations) وصناديق الفروع التي وصلت المركز،
    /// فلا يأخذ كاونتر جديد رقم نقطة حاسوب الفرع الرئيسي (المركز يرفض تكرار رقم النقطة أو الصندوق في الفرع).
    /// وأرقام الموبايلات حتى الملغاة التي عليها عمليات (غيرها يحرّره PointNumberCleanup): الفهرس UX_CentralMobileDevices_PosNumber فريد،
    /// فإعادة ربط موبايل بعد إعادة التهيئة كانت تأخذ رقمه القديم وتفشل بـ«تعذر الاتصال بقاعدة المركز» (17 ديسمبر 2026).
    /// </summary>
    private static async Task<List<int>> UsedPointNumbersAsync(SqlConnection central, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var used = new List<int>();
        await using var command = new SqlCommand(
            $"""
            SELECT PosNumber FROM dbo.CentralPosRegistry{(transaction is null ? "" : " WITH (UPDLOCK, HOLDLOCK)")};
            IF OBJECT_ID(N'dbo.POSStations', N'U') IS NOT NULL SELECT StationNumber FROM dbo.POSStations;
            IF OBJECT_ID(N'dbo.Cashboxes', N'U') IS NOT NULL SELECT CashboxNumber FROM dbo.Cashboxes;
            IF OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NOT NULL SELECT PosNumber FROM dbo.CentralMobileDevices;
            """,
            central,
            transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        do
        {
            while (await reader.ReadAsync(cancellationToken)) used.Add(reader.GetInt32(0));
        }
        while (await reader.NextResultAsync(cancellationToken));
        return used;
    }

    /// <summary>
    /// كاونتر بقاعدة خاصة: يحجز رقم نقطة جديداً للفرع في سجل نقاط المركز (بلا جهاز بعد؛ يربطه الإعداد بجهاز الحاسوب).
    /// إعادة المحاولة بنفس الرقم لنفس الفرع قبل اكتمال الإعداد تأخذ نفس الحجز.
    /// </summary>
    public static async Task<int> ReserveCounterPointAsync(SqlConnection central, Guid branchId, int? requestedNumber, string posName, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            if (requestedNumber is int retry and > 0)
            {
                await using var pending = new SqlCommand(
                    "SELECT COUNT(*) FROM dbo.CentralPosRegistry WHERE PosNumber = @number AND BranchID = @branch AND DeviceID IS NULL;",
                    central,
                    transaction);
                pending.Parameters.Add("@number", SqlDbType.Int).Value = retry;
                pending.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
                if (Convert.ToInt32(await pending.ExecuteScalarAsync(cancellationToken)) > 0)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return retry;
                }
            }

            await PointNumberCleanup.FreeUnusedAsync(central, transaction, cancellationToken);
            var used = await UsedPointNumbersAsync(central, transaction, cancellationToken);
            if (CentralHostRules.PointNumberProblem(requestedNumber, used) is { } numberProblem)
            {
                throw new CentralHostException(numberProblem, StatusCodes.Status409Conflict);
            }

            var number = requestedNumber ?? PosNumberAllocator.SuggestNext(used);
            await using (var insert = new SqlCommand(
                """
                INSERT INTO dbo.CentralPosRegistry (PosNumber, BranchID, PosName, Status)
                VALUES (@number, @branch, @name, N'Active');
                """,
                central,
                transaction))
            {
                insert.Parameters.Add("@number", SqlDbType.Int).Value = number;
                insert.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
                insert.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = posName;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return number;
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>إلغاء ربط نقطة تابعة: الجهاز غير فعّال، ورقمها يُحرَّر من سجل النقاط (يمكن استعماله لنقطة جديدة).</summary>
    public static async Task ReleaseAsync(SqlConnection central, HostDevice device, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            UPDATE dbo.CentralMobileDevices SET IsActive = 0 WHERE DeviceID = @device;
            DELETE FROM dbo.CentralPosRegistry WHERE DeviceID = @device AND PosNumber = @number;
            """,
            central);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = device.DeviceId;
        command.Parameters.Add("@number", SqlDbType.Int).Value = device.PosNumber;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>مدير قاعدة الكاونتر: المدير الذي ربط الجهاز إن كان مديراً، وإلا أول مدير فعّال في المركز (ربط QR).</summary>
    public static async Task<Guid?> CounterAdminAsync(SqlConnection central, Guid preferredUserId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) u.UserID
            FROM dbo.Users AS u
            INNER JOIN dbo.UserRoles AS ur ON ur.UserID = u.UserID
            INNER JOIN dbo.Roles AS r ON r.RoleID = ur.RoleID AND r.RoleCode = N'Admin'
            WHERE u.IsActive = 1
            ORDER BY CASE WHEN u.UserID = @preferred THEN 0 ELSE 1 END, u.Username;
            """,
            central);
        command.Parameters.Add("@preferred", SqlDbType.UniqueIdentifier).Value = preferredUserId;
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public static async Task<string?> BranchCodeAsync(SqlConnection central, Guid branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT BranchCode FROM dbo.Branches WHERE BranchID = @branch;", central);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// يسجّل الموبايل نقطة جديدة للفرع الأصيل: رقم جديد من سجل النقاط المركزي (لا يتكرر مع أي نقطة بيع)،
    /// واسم جديد، ورمز جهاز يُعطى مرة واحدة. معاملة واحدة، ولا نسخ بيانات.
    /// </summary>
    public static async Task<(HostDevice Device, string Token)> RegisterAsync(
        SqlConnection central,
        HostBranch branch,
        string? deviceName,
        string platform,
        Guid registeredBy,
        CancellationToken cancellationToken,
        int? requestedNumber = null)
    {
        if (!await TableExistsAsync(central, "dbo.CentralMobileDevices", cancellationToken))
        {
            throw new CentralHostException("قاعدة المركز لم تُحدَّث بعد للموبايل (الترحيل 048). أعد تشغيل خادم المركز.", StatusCodes.Status503ServiceUnavailable);
        }

        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            // مثل الكاونتر: سجل النقاط + نقاط البيع وصناديق الفروع. كان الموبايل يقرأ السجل وحده فأخذ رقم 1
            // وهو رقم «جرار المخزن الرئيسي» (حاسوب فرع لا سطر له في السجل)، فصارا نقطة واحدة (17 ديسمبر 2026).
            await PointNumberCleanup.FreeUnusedAsync(central, transaction, cancellationToken);
            var used = await UsedPointNumbersAsync(central, transaction, cancellationToken);

            if (CentralHostRules.PointNumberProblem(requestedNumber, used) is { } numberProblem)
            {
                throw new CentralHostException(numberProblem, StatusCodes.Status409Conflict);
            }

            var number = requestedNumber ?? PosNumberAllocator.SuggestNext(used);
            var name = CentralHostRules.NormalizeDeviceName(deviceName, number)
                ?? throw new CentralHostException("اسم الجهاز طويل جداً.");
            var deviceId = Guid.NewGuid();
            var token = DeviceTokenService.Generate();
            await using (var insert = new SqlCommand(
                """
                INSERT INTO dbo.CentralPosRegistry (PosNumber, BranchID, DeviceID, PosName, Status)
                VALUES (@number, @branch, @device, @name, N'Active');
                INSERT INTO dbo.CentralMobileDevices
                    (DeviceID, BusinessID, BranchID, PosNumber, DeviceName, Platform, DeviceTokenHash, IsActive, RegisteredByUserID, RegisteredAt)
                VALUES (@device, @business, @branch, @number, @name, @platform, @hash, 1, @by, SYSUTCDATETIME());
                """,
                central,
                transaction))
            {
                insert.Parameters.Add("@number", SqlDbType.Int).Value = number;
                insert.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branch.BranchId;
                insert.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = branch.BusinessId;
                insert.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
                insert.Parameters.Add("@name", SqlDbType.NVarChar, CentralHostRules.MaxDeviceName).Value = name;
                insert.Parameters.Add("@platform", SqlDbType.NVarChar, 20).Value = platform;
                insert.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = DeviceTokenService.Hash(token);
                insert.Parameters.Add("@by", SqlDbType.UniqueIdentifier).Value = registeredBy;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            var device = new HostDevice(
                deviceId, branch.BusinessId, branch.BranchId, number, name, platform, DateTime.UtcNow,
                branch.BranchName, branch.BranchType, branch.BusinessName, branch.BusinessDisplayName);
            return (device, token);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    // ------------------------------------------------------------------
    // الجلسة (الكوكي + رأسا الجهاز) — تُستعمل من AuthService وPermissionService في وضع خادم المركز
    // ------------------------------------------------------------------

    public async Task SignInAsync(HttpContext http, HostUser user, HostDevice device)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(AuthClaimTypes.UserId, user.UserId.ToString()),
                new Claim(AuthClaimTypes.Username, user.Username),
                new Claim(AuthClaimTypes.DeviceId, device.DeviceId.ToString()),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme));
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, CentralHostRules.SignInProperties(device.Platform, DateTimeOffset.UtcNow));
    }

    private sealed record Session(HostUser User, HostDevice Device, IReadOnlyList<string> Permissions);

    private async Task<Session?> SessionAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (http.Items.TryGetValue(CacheKey, out var cached)) return cached as Session;
        Session? session = null;
        var principal = http.User;
        if (principal.Identity?.IsAuthenticated == true
            && Guid.TryParse(principal.FindFirstValue(AuthClaimTypes.UserId), out var userId)
            && Guid.TryParse(principal.FindFirstValue(AuthClaimTypes.DeviceId), out var claimedDevice))
        {
            await using var central = await OpenAsync(cancellationToken);
            var device = await ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is not null && device.DeviceId == claimedDevice)
            {
                var user = await ReadUserAsync(central, userId, cancellationToken);
                if (user is not null)
                {
                    var permissions = await PermissionsAsync(central, user.UserId, cancellationToken);
                    if (await HasBranchAccessAsync(central, user.UserId, device.BranchId, permissions, cancellationToken))
                    {
                        session = new Session(user, device, permissions);
                    }
                }
            }
        }

        http.Items[CacheKey] = session;
        return session;
    }

    public async Task<CurrentUserResponse?> GetCurrentAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var session = await SessionAsync(http, cancellationToken);
        if (session is null) return null;
        await using var central = await OpenAsync(cancellationToken);
        return await ProfileAsync(central, session.User, session.Device, session.Permissions, cancellationToken);
    }

    public static async Task<CurrentUserResponse> ProfileAsync(SqlConnection central, HostUser user, HostDevice device, IReadOnlyList<string> permissions, CancellationToken cancellationToken) =>
        new()
        {
            UserId = user.UserId,
            Username = user.Username,
            DisplayName = user.DisplayName,
            FullName = user.FullName,
            Roles = await RolesAsync(central, user.UserId, cancellationToken),
            Permissions = permissions,
            BusinessName = device.BusinessName,
            BusinessDisplayName = device.BusinessDisplayName,
            BranchName = device.BranchName,
            StationName = device.DeviceName,
            DeviceName = device.DeviceName,
            MustChangePassword = user.MustChangePassword,
        };

    /// <summary>
    /// تغيير كلمة المرور من الجهاز التابع: المستخدم على المركز (مرجع المستخدمين)، فتُحدَّث كلمة مروره هناك
    /// مباشرة كما ترفعها الفروع (UserAdministrationService.PublishPasswordChangeAsync)، ثم تنسخها الفروع.
    /// </summary>
    public async Task<LoginResult?> ChangePasswordAsync(HttpContext http, string currentPassword, string newPassword, CancellationToken cancellationToken)
    {
        var session = await SessionAsync(http, cancellationToken);
        if (session is null) return null;
        await using var central = await OpenAsync(cancellationToken);
        string? hash;
        await using (var read = new SqlCommand("SELECT PasswordHash FROM dbo.Users WHERE UserID = @id AND IsActive = 1;", central))
        {
            read.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = session.User.UserId;
            hash = await read.ExecuteScalarAsync(cancellationToken) as string;
        }

        var account = new AppUser { UserId = session.User.UserId, Username = session.User.Username };
        if (hash is null || passwords.Verify(account, hash, currentPassword) == PasswordVerificationResult.Failed)
        {
            return LoginResult.Fail(InvalidCredentials);
        }

        await using (var write = new SqlCommand(
            """
            UPDATE dbo.Users
            SET PasswordHash = @hash, MustChangePassword = 0, FailedLoginCount = 0, LockoutEndAt = NULL, UpdatedAt = SYSUTCDATETIME()
            WHERE UserID = @id;
            """,
            central))
        {
            write.Parameters.Add("@hash", SqlDbType.NVarChar, -1).Value = passwords.Hash(account, newPassword);
            write.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = session.User.UserId;
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        var user = session.User with { MustChangePassword = false };
        http.Items.Remove(CacheKey);
        return LoginResult.Ok(await ProfileAsync(central, user, session.Device, session.Permissions, cancellationToken));
    }

    public async Task<PosDeviceContext?> GetPosDeviceContextAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var session = await SessionAsync(http, cancellationToken);
        return session is null
            ? null
            : new PosDeviceContext(session.User.UserId, session.User.DisplayName, session.Device.BusinessId, session.Device.BranchId, session.Device.DeviceId, session.Device.DeviceId);
    }

    /// <summary>صلاحيات المستخدم. داخل طلب مُصادق تُقرأ من الذاكرة المؤقتة للطلب.</summary>
    public async Task<IReadOnlyList<string>> GetPermissionCodesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var http = httpContext.HttpContext;
        if (http is not null && http.Items.TryGetValue(CacheKey, out var cached) && cached is Session session && session.User.UserId == userId)
        {
            return session.Permissions;
        }

        await using var central = await OpenAsync(cancellationToken);
        return await PermissionsAsync(central, userId, cancellationToken);
    }
}
