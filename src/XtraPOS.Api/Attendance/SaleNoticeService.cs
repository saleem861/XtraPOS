using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Attendance;

/// <summary>
/// من بدأ البيع ولم يسجل حضوره اليوم (المالك 29 ديسمبر 2026): إشعار هادئ على شاشة البيع، ورنة إشعار على جواله،
/// و«سجّل حضوري» يفتح تأكيد البصمة على الجوال. للمقيدين بالدوام فقط، ولا يوقف البيع أبداً.
/// </summary>
public sealed class SaleNoticeService(AttendanceService attendance, IHttpClientFactory clients, ILogger<SaleNoticeService> logger)
{
    /// <summary>منشأة لا تستعمل «دوامي» أصلاً (مفعّل افتراضياً) لا يُنبَّه بائعوها.</summary>
    private const int UsedWithinDays = 30;
    private const int SendSeconds = 8;
    private static readonly TimeSpan ReminderLife = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PunchLife = TimeSpan.FromMinutes(3);

    public sealed record PushRequest(string? Endpoint, string? P256dh, string? Auth);

    private sealed record Attended(bool Required, DateOnly Day, DateTime? InAt, bool Present);

    /// <summary>بداية عملية بيع. show=false: لا شيء يُعرض، ولا يُسأل عنه ثانية اليوم.</summary>
    public async Task<object> StartAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        var state = await StateAsync(central, actor, cancellationToken);
        if (!state.Required || state.Present || !await UsesAttendanceAsync(central, actor, state.Day, cancellationToken)) return new { show = false };
        (string, object?)[] key = [("@business", actor.BusinessId), ("@employee", actor.UserId), ("@day", state.Day)];
        var first = await RunAsync(Command(central, null,
            """
            INSERT INTO dbo.StaffSaleNotices (BusinessID, EmployeeID, WorkDate)
            SELECT @business, @employee, @day
            WHERE NOT EXISTS (SELECT 1 FROM dbo.StaffSaleNotices WITH (UPDLOCK, HOLDLOCK) WHERE BusinessID = @business AND EmployeeID = @employee AND WorkDate = @day);
            """, key), cancellationToken) > 0;
        if (first)
        {
            await SendAsync(central, actor, "لم تسجّل حضورك اليوم", "بدأت البيع باسمك ودوامك غير مسجّل. اضغط لتسجيل حضورك الآن.", ReminderLife, cancellationToken);
            return new { show = true };
        }

        var dismissed = await ListAsync(Command(central, null, "SELECT 1 FROM dbo.StaffSaleNotices WHERE BusinessID = @business AND EmployeeID = @employee AND WorkDate = @day AND DismissedAt IS NOT NULL;", key), _ => true, cancellationToken);
        return new { show = dismissed.Count == 0 };
    }

    /// <summary>تسأل شاشة البيع وهي تنتظر البصمة من الجوال.</summary>
    public async Task<object> CheckAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        var state = await StateAsync(central, actor, cancellationToken);
        return new { present = state.Present, inAt = state.InAt };
    }

    public async Task<object> DismissAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        var state = await StateAsync(central, actor, cancellationToken);
        await RunAsync(Command(central, null,
            "UPDATE dbo.StaffSaleNotices SET DismissedAt = SYSUTCDATETIME() WHERE BusinessID = @business AND EmployeeID = @employee AND WorkDate = @day AND DismissedAt IS NULL;",
            ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@day", state.Day)), cancellationToken);
        return new { dismissed = true };
    }

    /// <summary>«سجّل حضوري» من شاشة البيع: إشعار على جوال الموظف نفسه يفتح تأكيد البصمة. phones: كم جوالاً وصله.</summary>
    public async Task<object> AskPhoneAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        return new { phones = await SendAsync(central, actor, "ابصم لتسجيل حضورك", "طلبت تسجيل حضورك من شاشة البيع. اضغط هنا ثم ابصم.", PunchLife, cancellationToken) };
    }

    public async Task<object> KeyAsync(CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        using var key = await SigningKeyAsync(central, cancellationToken);
        return new { key = WebPush.Encode(WebPush.Point(key.ExportParameters(false))) };
    }

    public async Task<object> SubscribeAsync(PosDeviceContext actor, PushRequest request, CancellationToken cancellationToken)
    {
        var (point, auth) = (WebPush.Decode(request.P256dh), WebPush.Decode(request.Auth));
        if (!WebPush.IsPushService(request.Endpoint) || !WebPush.IsPoint(point) || auth is not { Length: 16 }) throw new AttendanceException("تعذر تفعيل التنبيه على هذا المتصفح.");
        await using var central = await OpenAsync(cancellationToken);
        await RunAsync(Command(central, null,
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE dbo.StaffPushTokens WITH (UPDLOCK, HOLDLOCK)
            SET BusinessID = @business, EmployeeID = @employee, DeviceID = @device, P256dh = @point, Auth = @auth, SeenAt = SYSUTCDATETIME()
            WHERE EndpointHash = @hash;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.StaffPushTokens (EndpointHash, BusinessID, EmployeeID, DeviceID, Endpoint, P256dh, Auth)
                VALUES (@hash, @business, @employee, @device, @endpoint, @point, @auth);
            COMMIT;
            """,
            ("@hash", Hash(request.Endpoint!)), ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@device", actor.DeviceId), ("@endpoint", request.Endpoint), ("@point", point), ("@auth", auth)), cancellationToken);
        return new { saved = true };
    }

    private static byte[] Hash(string endpoint) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(endpoint));

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var central = await attendance.OpenDatabaseAsync(cancellationToken);
        if ((await ListAsync(Command(central, null, "SELECT 1 WHERE OBJECT_ID(N'dbo.StaffSaleNotices', N'U') IS NOT NULL;"), _ => true, cancellationToken)).Count == 1) return central;
        await central.DisposeAsync();
        throw new AttendanceException(AttendanceService.MigrationMissing, StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// حاضر: له دوام مسجّل في يوم العمل هذا (ولو انتهى)، أو دوام من أمس ما زال جارياً، أو طلب «نسيت الحضور» ينتظر المسؤول.
    /// يوم العمل يبدأ عند «بداية يوم الدوام الجديد»: من باع بعد منتصف الليل ما زال في دوام أمس.
    /// </summary>
    private static async Task<Attended> StateAsync(SqlConnection central, PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var now = await NowAsync(central, null, cancellationToken);
        var today = AttendanceRules.LocalDay(now, Zone);
        var policy = await LoadPolicyAsync(central, null, actor.BusinessId, cancellationToken);
        var settings = policy.On(today, actor.UserId, actor.BranchId);
        var day = settings.Shifts.NewDay is (int hour, _) ? AttendanceRules.LocalDay(now.AddHours(-hour), Zone) : today;
        (string, object?)[] range = [("@business", actor.BusinessId), ("@employee", actor.UserId), ("@day", day), ("@today", today)];
        var periods = await PeriodsAsync(central, null, "period.BusinessID = @business AND period.EmployeeID = @employee AND (period.WorkDate BETWEEN @day AND @today OR (period.OutAt IS NULL AND period.NeedsReview = 0))",
            now, settings.Shifts, cancellationToken, range);
        var current = periods.Where(period => period.State == AttendanceRules.Working || (period.WorkDate >= day && period.WorkDate <= today)).MaxBy(period => period.InAt);
        var waiting = current is null && (await RequestsAsync(central, null,
            "request.BusinessID = @business AND request.EmployeeID = @employee AND request.WorkDate BETWEEN @day AND @today AND request.Status = N'Pending' AND request.Kind IN (N'In', N'Both')", cancellationToken, range)).Count > 0;
        return new(settings.On("enabled") && settings.On(AttendanceSettings.MustPunch) && settings.On(AttendanceSettings.SaleNotice), day, current?.InAt, current is not null || waiting);
    }

    private static async Task<bool> UsesAttendanceAsync(SqlConnection central, PosDeviceContext actor, DateOnly day, CancellationToken cancellationToken) =>
        (await ListAsync(Command(central, null, "SELECT TOP (1) 1 FROM dbo.StaffAttendance WHERE BusinessID = @business AND WorkDate >= @since AND Voided = 0;",
            ("@business", actor.BusinessId), ("@since", day.AddDays(-UsedWithinDays))), _ => true, cancellationToken)).Count > 0;

    /// <summary>إلى جوالات الموظف، عدا الجهاز الذي يبيع عليه الآن: التنبيه ظاهر أمامه. تعذر الإرسال لا يوقف شيئاً.</summary>
    private async Task<int> SendAsync(SqlConnection central, PosDeviceContext actor, string title, string body, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var targets = await ListAsync(
            Command(central, null, "SELECT Endpoint, P256dh, Auth FROM dbo.StaffPushTokens WHERE BusinessID = @business AND EmployeeID = @employee AND DeviceID <> @device;",
                ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@device", actor.DeviceId)),
            reader => new WebPush.Target(reader.GetString(0), (byte[])reader[1], (byte[])reader[2]), cancellationToken);
        if (targets.Count == 0) return 0;
        using var key = await SigningKeyAsync(central, cancellationToken);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(SendSeconds));
        var http = clients.CreateClient(WebPush.HttpClientName);
        var sent = 0;
        foreach (var target in targets)
        {
            try
            {
                var result = await WebPush.SendAsync(http, key, target, new { title, body, expires = DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeMilliseconds() }, lifetime, limit.Token);
                if (result == true) sent++;
                else if (result is null) await RunAsync(Command(central, null, "DELETE FROM dbo.StaffPushTokens WHERE EndpointHash = @hash;", ("@hash", Hash(target.Endpoint))), cancellationToken);
                else logger.LogWarning("The push service refused an attendance notification.");
            }
            catch (Exception exception) when (exception is HttpRequestException or CryptographicException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                logger.LogWarning(exception, "An attendance notification was not sent.");
            }
        }

        return sent;
    }

    private static async Task<ECDsa> SigningKeyAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        using var fresh = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using var command = Command(central, null,
            """
            INSERT INTO dbo.StaffPushSecrets (KeyID, SecretKey)
            SELECT 1, @new WHERE NOT EXISTS (SELECT 1 FROM dbo.StaffPushSecrets WITH (UPDLOCK, HOLDLOCK) WHERE KeyID = 1);
            SELECT SecretKey FROM dbo.StaffPushSecrets WHERE KeyID = 1;
            """, ("@new", fresh.ExportPkcs8PrivateKey()));
        var saved = (byte[])(await command.ExecuteScalarAsync(cancellationToken))!;
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(saved, out _);
        return key;
    }
}
