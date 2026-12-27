using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.CentralHost;

/// <summary>نقطة تابعة سابقة يستطيع الجهاز الذي يُربط الآن أن يعود إليها برقمها واسمها وحركاتها.</summary>
public sealed record PreviousPoint(
    Guid DeviceId,
    Guid BranchId,
    string BranchName,
    int PosNumber,
    string DeviceName,
    bool Computer,
    DateTime? LastSeenAt,
    string? LastUserName,
    bool Mine);

/// <summary>
/// «ما يعطي رقم جديد في حال إنه دخل على نقطة تابعة» (المالك 26 ديسمبر 2026): موبايل ضاع ربطه من المتصفح أُعيد إعداده
/// فصار «موبايل 6» بدل نقطته. الآن:
/// - كوكي الجهاز يعيد الربط وحده إن مُسح تخزين المتصفح وبقيت الكوكي.
/// - وإلا يختار من يربط الجهاز نقطته السابقة، فيبقى معرّف الجهاز نفسه: الرقم والاسم وكل الحركات كما هي.
/// رمز الجهاز يتبدل، فالجهاز الذي كان عليها قبله يخرج منها.
/// </summary>
public static class FollowerRelink
{
    public const string TakenBack = "لم تعد هذه النقطة متاحة. اختر نقطة أخرى أو «جهاز جديد».";

    /// <summary>
    /// النقاط التابعة التي يجوز الرجوع إليها. موظف ربط برقم موبايله يرى ما كان هو آخر من دخل عليه فقط؛ المدير (أو QR المدير) يرى الكل.
    /// لا تظهر نقطة أوقفها المدير، ولا رقم حرّره PointNumberCleanup.
    /// </summary>
    public static async Task<IReadOnlyList<PreviousPoint>> ListAsync(
        SqlConnection central, IReadOnlyCollection<HostBranch> branches, Guid userId, bool ownOnly, CancellationToken cancellationToken)
    {
        await using var ready = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.CentralMobileDevices', N'LastUserID') IS NULL THEN 0 ELSE 1 END;", central);
        if (Convert.ToInt32(await ready.ExecuteScalarAsync(cancellationToken)) == 0) return [];
        await using var command = new SqlCommand(
            """
            SELECT device.DeviceID, device.BranchID, branch.BranchName, device.PosNumber, device.DeviceName, device.Platform,
                   device.LastSeenAt, lastUser.DisplayName,
                   CASE WHEN device.LastUserID = @user THEN 1 ELSE 0 END
            FROM dbo.CentralMobileDevices AS device
            JOIN dbo.Branches AS branch ON branch.BranchID = device.BranchID AND branch.IsActive = 1
            LEFT JOIN dbo.CentralPosRegistry AS registry ON registry.PosNumber = device.PosNumber
            LEFT JOIN dbo.Users AS lastUser ON lastUser.UserID = device.LastUserID
            WHERE device.PosNumber < @archive
              AND (registry.PosNumber IS NULL OR (registry.DeviceID = device.DeviceID AND registry.Status = N'Active'))
              AND (@own = 0 OR device.LastUserID = @user)
            ORDER BY CASE WHEN device.LastUserID = @user THEN 0 ELSE 1 END, device.LastSeenAt DESC, device.PosNumber;
            """,
            central);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@own", SqlDbType.Bit).Value = ownOnly;
        command.Parameters.Add("@archive", SqlDbType.Int).Value = PointNumberCleanup.ArchiveBase;
        var found = new List<PreviousPoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var branchName = reader.GetString(2);
            // الفروع المكررة على المركز تظهر مرة واحدة (DistinctBranches)، فتُقارن بالاسم أيضاً.
            if (!branches.Any(branch => branch.BranchId == reader.GetGuid(1) || string.Equals(branch.BranchName.Trim(), branchName.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            found.Add(new PreviousPoint(
                reader.GetGuid(0),
                reader.GetGuid(1),
                branchName,
                reader.GetInt32(3),
                reader.GetString(4),
                CentralHostRules.IsComputer(reader.GetString(5)),
                reader.IsDBNull(6) ? null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetInt32(8) == 1));
        }

        return found;
    }

    public static object[] View(IEnumerable<PreviousPoint> points) => points.Select(point => (object)new
    {
        deviceId = point.DeviceId,
        branchId = point.BranchId,
        branchName = point.BranchName,
        posNumber = point.PosNumber,
        deviceName = point.DeviceName,
        computer = point.Computer,
        lastSeenAt = point.LastSeenAt,
        lastUserName = point.LastUserName,
        mine = point.Mine,
    }).ToArray();

    /// <summary>يعيد الجهاز إلى نقطته السابقة: نفس المعرّف والرقم والاسم، ورمز جهاز جديد.</summary>
    public static async Task<(HostDevice Device, string Token)> ReturnAsync(
        SqlConnection central, IReadOnlyCollection<HostBranch> branches, Guid deviceId, Guid userId, bool ownOnly, string platform, CancellationToken cancellationToken)
    {
        // نفس شروط القائمة، فلا يُؤخذ جهاز لم يُعرض على هذا المستخدم.
        var point = (await ListAsync(central, branches, userId, ownOnly, cancellationToken)).FirstOrDefault(item => item.DeviceId == deviceId);
        if (point is null || point.Computer != CentralHostRules.IsComputer(platform)) throw new CentralHostException(TakenBack, StatusCodes.Status409Conflict);

        var token = DeviceTokenService.Generate();
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            await using (var update = new SqlCommand(
                """
                IF EXISTS (SELECT 1 FROM dbo.CentralPosRegistry WITH (UPDLOCK, HOLDLOCK)
                           WHERE PosNumber = @number AND (DeviceID IS NULL OR DeviceID <> @device OR Status <> N'Active'))
                    SELECT 0;
                ELSE
                BEGIN
                    UPDATE dbo.CentralMobileDevices
                    SET DeviceTokenHash = @hash, Platform = @platform, IsActive = 1, LastSeenAt = SYSUTCDATETIME()
                    WHERE DeviceID = @device AND PosNumber = @number;
                    DECLARE @updated int = @@ROWCOUNT;
                    -- «إعادة تهيئة النقطة» تحذف سطر السجل: يعود بنفس الرقم والاسم.
                    IF @updated = 1 AND NOT EXISTS (SELECT 1 FROM dbo.CentralPosRegistry WHERE PosNumber = @number)
                        INSERT INTO dbo.CentralPosRegistry (PosNumber, BranchID, DeviceID, PosName, Status)
                        SELECT PosNumber, BranchID, DeviceID, DeviceName, N'Active' FROM dbo.CentralMobileDevices WHERE DeviceID = @device;
                    SELECT @updated;
                END;
                """,
                central,
                transaction))
            {
                update.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
                update.Parameters.Add("@number", SqlDbType.Int).Value = point.PosNumber;
                update.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = DeviceTokenService.Hash(token);
                update.Parameters.Add("@platform", SqlDbType.NVarChar, 20).Value = platform;
                if (Convert.ToInt32(await update.ExecuteScalarAsync(cancellationToken)) != 1) throw new CentralHostException(TakenBack, StatusCodes.Status409Conflict);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        var device = await CentralHostIdentity.ReadDeviceAsync(central, deviceId, token, cancellationToken)
            ?? throw new CentralHostException(TakenBack, StatusCodes.Status409Conflict);
        return (device, token);
    }
}

/// <summary>
/// كوكي ربط الجهاز (HttpOnly ومشفّرة): نسخة ثانية من رمز الجهاز المحفوظ في تخزين الصفحة. iPhone وبعض المتصفحات تمسح
/// تخزين الصفحة وحده بعد أيام بلا استعمال، فيعود الجهاز لنقطته بلا إعداد. رمز بُدّل أو أُلغي لا يعيد شيئاً.
/// </summary>
public static class FollowerDeviceCookie
{
    public const string Name = "XtraPOS.Point";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(400);

    private sealed record Link(Guid DeviceId, string Token);

    public static string Protect(IDataProtectionProvider provider, Guid deviceId, string token) =>
        Protector(provider).Protect(JsonSerializer.Serialize(new Link(deviceId, token)));

    public static (Guid DeviceId, string Token)? Unprotect(IDataProtectionProvider provider, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            return JsonSerializer.Deserialize<Link>(Protector(provider).Unprotect(value)) is { Token.Length: > 0 } link ? (link.DeviceId, link.Token) : null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    public static void Save(HttpContext http, Guid deviceId, string token) =>
        http.Response.Cookies.Append(Name, Protect(http.RequestServices.GetRequiredService<IDataProtectionProvider>(), deviceId, token), Options(http, Lifetime));

    public static (Guid DeviceId, string Token)? Read(HttpContext http) =>
        Unprotect(http.RequestServices.GetRequiredService<IDataProtectionProvider>(), http.Request.Cookies[Name]);

    public static void Clear(HttpContext http) => http.Response.Cookies.Delete(Name, Options(http, null));

    private static CookieOptions Options(HttpContext http, TimeSpan? maxAge) => new()
    {
        Path = "/api/central-host",
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = http.Request.IsHttps,
        MaxAge = maxAge,
    };

    private static IDataProtector Protector(IDataProtectionProvider provider) => provider.CreateProtector("XtraPOS.FollowerDevice.v1");
}
