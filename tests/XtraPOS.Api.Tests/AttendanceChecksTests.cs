using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«التحقق والرقابة» والاستراحات والتسجيل دون اتصال والموافقات. ما يحتاج SQL Server يُتخطى بدونه.</summary>
[Collection("MigrationGate")]
public sealed class AttendanceChecksTests
{
    private static readonly Guid Manager = Guid.Parse("50000000-0000-4000-8000-0000000000b1");
    private static readonly Guid Supervisor = Guid.Parse("50000000-0000-4000-8000-0000000000b2");
    private static readonly PosDeviceContext Employee = FollowerCentralDatabase.Actor;
    private static readonly PosDeviceContext ManagerActor = Employee with { UserId = Manager, DisplayName = "المدير" };
    private static readonly PosDeviceContext SupervisorActor = Employee with { UserId = Supervisor, DisplayName = "المشرف" };
    private static readonly string Photo = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, .. new byte[40]]);

    [Fact]
    public void Distance_counts_accuracy_for_the_employee()
    {
        var meters = AttendanceProofRules.Distance(31.500000m, 35.000000m, 31.503000m, 35.000000m);
        Assert.InRange(meters, 330, 337);
        Assert.True(AttendanceProofRules.Outside(meters, 150, 20));
        Assert.False(AttendanceProofRules.Outside(290, 150, 300));
    }

    [Fact]
    public void A_shop_code_expires_and_cannot_be_changed_to_another_branch()
    {
        var secret = new byte[32];
        var (branch, other) = (Guid.NewGuid(), Guid.NewGuid());
        var now = new DateTime(2026, 12, 23, 8, 0, 5, DateTimeKind.Utc);
        var (code, expires) = AttendanceProofRules.Qr(secret, branch, now);
        Assert.InRange(expires, 1, 20);
        Assert.Equal(branch, AttendanceProofRules.ReadQr(secret, code, now.AddSeconds(45)));
        Assert.Null(AttendanceProofRules.ReadQr(secret, code, now.AddMinutes(2)));
        Assert.Null(AttendanceProofRules.ReadQr(secret, code.Replace(branch.ToString("N"), other.ToString("N")), now));
        Assert.Null(AttendanceProofRules.ReadQr([.. secret[..31], 1], code, now));
        Assert.Null(AttendanceProofRules.ReadQr(secret, "XTA1.x", now));
    }

    [Fact]
    public void Only_the_listed_address_or_the_shop_network_passes()
    {
        var settings = new AttendanceSettings(new Dictionary<string, AttendanceSettingValue> { ["network"] = new(true, "203.0.113.7") });
        Assert.True(AttendanceProofRules.OnBranchNetwork(settings, IPAddress.Parse("::ffff:203.0.113.7")));
        Assert.True(AttendanceProofRules.OnBranchNetwork(settings, IPAddress.Parse("192.168.1.20")));
        Assert.False(AttendanceProofRules.OnBranchNetwork(settings, IPAddress.Parse("203.0.113.8")));
        Assert.False(AttendanceProofRules.OnBranchNetwork(settings, null));
    }

    [Fact]
    public void Pictures_are_recognized_by_content_not_name()
    {
        Assert.Equal("image/jpeg", AttendanceProofRules.Image(Photo)!.Value.Type);
        Assert.Null(AttendanceProofRules.Image(Convert.ToBase64String("<script>alert(1)</script>"u8.ToArray())));
        Assert.Null(AttendanceProofRules.Image("not base64"));
        Assert.Null(AttendanceProofRules.Image(null));
        Assert.True(AttendanceProofRules.ValidPin("1234"));
        Assert.False(AttendanceProofRules.ValidPin("12a4"));
    }

    private sealed class Desk(FollowerCentralDatabase central, AttendanceService service) : IAsyncDisposable
    {
        public FollowerCentralDatabase Central => central;

        public Task<JsonElement> RunAsync(Func<AttendanceService, Task<object>> action) => central.AsFollowerAsync(async () =>
            JsonDocument.Parse(JsonSerializer.Serialize(await action(service), new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement.Clone());

        public Task<JsonElement> PunchAsync(string action, AttendanceProof? proof = null, int? ago = null, bool auto = false, AttendanceService.PunchContext? context = null, Guid? key = null) =>
            RunAsync(target => target.PunchAsync(Employee, new(action, key ?? Guid.NewGuid(), null, null, null, null, proof, ago, auto), CancellationToken.None, context));

        public async Task<AttendanceException> RefusedAsync(string action, AttendanceProof? proof = null, int? ago = null, bool auto = false, AttendanceService.PunchContext? context = null) =>
            await Assert.ThrowsAnyAsync<AttendanceException>(() => PunchAsync(action, proof, ago, auto, context));

        public Task<JsonElement> SaveAsync(params (string Key, string? Value)[] on) =>
            RunAsync(target => target.SaveSettingsAsync(ManagerActor, true, on.ToDictionary(entry => entry.Key, entry => new AttendanceSettingValue(true, entry.Value)), null, null, null, CancellationToken.None));

        public Task<JsonElement> ManageAsync(PosDeviceContext? actor = null) => RunAsync(target => target.ManageAsync(actor ?? ManagerActor, actor is null, null, null, CancellationToken.None));

        public Task<JsonElement> AlertsAsync() => RunAsync(target => target.AlertsAsync(ManagerActor, true, CancellationToken.None));

        public Task<int> CountAsync(string table, string where = "1 = 1") => central.CountAsync($"SELECT COUNT(*) FROM dbo.{table} WHERE {where};");

        public ValueTask DisposeAsync() => central.DisposeAsync();
    }

    private static async Task<Desk?> OpenAsync(string name)
    {
        var central = await FollowerCentralDatabase.CreateAsync(name);
        if (central is null) return null;
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
             VALUES ('{Manager}', N'mgr', N'MGR', N'المدير', N'x', 1, 0, SYSUTCDATETIME()), ('{Supervisor}', N'sup', N'SUP', N'المشرف', N'x', 1, 0, SYSUTCDATETIME());
             INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt)
             VALUES ('{Manager}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME()), ('{Supervisor}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME());
             """);
        return new Desk(central, new AttendanceService(central.Connections, FollowerCentralFlowTests.Endpoints(central), NullLogger<AttendanceService>.Instance));
    }

    [Fact]
    public async Task By_default_nothing_is_collected()
    {
        if (await OpenAsync("AttendanceQuiet") is not { } desk) return;
        await using var _ = desk;
        await desk.PunchAsync("in", new(null, 31.5m, 35m, 10, null, Photo, "1234", null, "Android"));
        Assert.Equal(0, await desk.CountAsync("StaffAttendanceChecks"));
        Assert.Equal(409, (await desk.RefusedAsync("break")).StatusCode);
        Assert.Equal(409, (await desk.RefusedAsync("out", ago: 600)).StatusCode);
        Assert.Equal(409, (await desk.RefusedAsync("out", auto: true)).StatusCode);
        Assert.Equal(0, (await desk.AlertsAsync()).GetProperty("alerts").GetArrayLength());
    }

    [Fact]
    public async Task Location_marks_or_blocks_a_punch_away_from_the_branch()
    {
        if (await OpenAsync("AttendancePlace") is not { } desk) return;
        await using var _ = desk;
        await desk.SaveAsync(("location", "150"), ("outsideAlert", null));
        // بلا موقع للفرع: لا حكم.
        Assert.Equal(JsonValueKind.Null, (await desk.PunchAsync("in", new(null, 31.6m, 35m, 10))).GetProperty("outsideMeters").ValueKind);
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceChecks", "OutsideBranch = 0 AND Latitude IS NULL"));
        await desk.RunAsync(target => target.SetLocationAsync(ManagerActor, true, FollowerCentralDatabase.Branch, 31.5m, 35m, CancellationToken.None));
        await desk.SaveAsync(("location", "150"), ("outsideAlert", null), ("multiplePeriods", null), ("blockOutside", null), ("exceptions", null));
        var place = (await desk.RunAsync(target => target.SettingsAsync(ManagerActor, true, null, null, CancellationToken.None))).GetProperty("branches").EnumerateArray().Single(branch => branch.GetProperty("hasLocation").GetBoolean());
        Assert.Equal((31.5m, 35m), (place.GetProperty("latitude").GetDecimal(), place.GetProperty("longitude").GetDecimal()));
        var refused = await desk.RefusedAsync("out", new(null, 31.6m, 35m, 10));
        Assert.Equal(403, refused.StatusCode);
        Assert.Contains("\"canAsk\":true", JsonSerializer.Serialize(refused.Details));
        Assert.Equal(403, (await desk.RefusedAsync("out")).StatusCode);
        await desk.SaveAsync(("location", "150"), ("outsideAlert", null), ("multiplePeriods", null));
        var key = Guid.NewGuid();
        Assert.True((await desk.PunchAsync("out", new(null, 31.6m, 35m, 10), key: key)).GetProperty("outsideMeters").GetInt32() > 10000);
        // إعادة الإرسال نفسه بعد انقطاع: التنبيه نفسه بلا حركة جديدة.
        Assert.True((await desk.PunchAsync("out", key: key)).GetProperty("outsideMeters").GetInt32() > 10000);
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceChecks", "OutsideBranch = 1 AND Side = N'Out' AND DistanceMeters > 10000"));
        Assert.Equal("outsideAlert", Assert.Single((await desk.AlertsAsync()).GetProperty("alerts").EnumerateArray()).GetProperty("key").GetString());
        Assert.Equal(2, (await desk.ManageAsync()).GetProperty("checks").GetArrayLength());

        // بعد مدة الاحتفاظ يُمحى الموقع وتبقى الحركة.
        await desk.Central.ExecuteAsync("UPDATE dbo.StaffAttendanceChecks SET PunchedAt = DATEADD(DAY, -91, PunchedAt);");
        await desk.ManageAsync();
        Assert.Equal(0, await desk.CountAsync("StaffAttendanceChecks", "Latitude IS NOT NULL"));
        Assert.Equal(2, await desk.CountAsync("StaffAttendanceChecks"));
    }

    [Fact]
    public async Task Code_photo_device_and_network_are_each_required_when_enabled()
    {
        if (await OpenAsync("AttendanceProofs") is not { } desk) return;
        await using var _ = desk;
        await desk.SaveAsync(("qr", null), ("photo", null), ("network", "203.0.113.7"), ("devices", Employee.DeviceId.ToString()));
        var shop = new AttendanceService.PunchContext(IPAddress.Parse("203.0.113.7"));
        Assert.Equal(403, (await desk.RefusedAsync("in", new(Photo: Photo), context: shop)).StatusCode);
        var code = (await desk.RunAsync(target => target.QrAsync(ManagerActor, true, null, CancellationToken.None))).GetProperty("code").GetString();
        Assert.Equal(400, (await desk.RefusedAsync("in", new(Qr: code), context: shop)).StatusCode);
        Assert.Equal(403, (await desk.RefusedAsync("in", new(Qr: code, Photo: Photo), context: new(IPAddress.Parse("198.51.100.1")))).StatusCode);
        Assert.Equal(0, await desk.CountAsync("StaffAttendance"));
        await desk.PunchAsync("in", new(Qr: code, Photo: Photo), context: shop);
        var check = Assert.Single((await desk.ManageAsync()).GetProperty("checks").EnumerateArray());
        Assert.Equal("qr,network,device,photo", check.GetProperty("methods").GetString());
        await desk.RunAsync(async target =>
        {
            var (bytes, type) = await target.ImageAsync(SupervisorActor, false, check.GetProperty("id").GetGuid(), evidence: false, CancellationToken.None);
            Assert.Equal(("image/jpeg", 44), (type, bytes.Length));
            return new { };
        });
    }

    [Fact]
    public async Task A_personal_code_is_chosen_once_and_locks_after_five_wrong_tries()
    {
        if (await OpenAsync("AttendancePin") is not { } desk) return;
        await using var _ = desk;
        await desk.SaveAsync(("pin", null));
        Assert.Contains("newPin", JsonSerializer.Serialize((await desk.RefusedAsync("in")).Details));
        await desk.PunchAsync("in", new(NewPin: "2468"));
        Assert.Equal(0, await desk.CountAsync("StaffAttendancePins", "PinHash LIKE N'%2468%'"));
        for (var i = 0; i < 5; i++) Assert.Equal(403, (await desk.RefusedAsync("out", new(Pin: "1111"))).StatusCode);
        Assert.Equal(429, (await desk.RefusedAsync("out", new(Pin: "2468"))).StatusCode);
        await desk.Central.ExecuteAsync("UPDATE dbo.StaffAttendancePins SET LockedUntil = DATEADD(MINUTE, -1, SYSUTCDATETIME());");
        Assert.Equal("done", (await desk.PunchAsync("out", new(Pin: "2468"))).GetProperty("state").GetString());
        await desk.RunAsync(target => target.ResetPinAsync(ManagerActor, true, Employee.UserId, CancellationToken.None));
        Assert.Equal(0, await desk.CountAsync("StaffAttendancePins"));
    }

    [Fact]
    public async Task Breaks_are_recorded_and_leaving_ends_an_open_one()
    {
        if (await OpenAsync("AttendanceBreaks") is not { } desk) return;
        await using var _ = desk;
        await desk.SaveAsync(("breaks", null), ("breakDeduct", "30"));
        Assert.Equal(409, (await desk.RefusedAsync("break")).StatusCode);
        await desk.PunchAsync("in");
        await desk.Central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(HOUR, -4, InAt);");
        var key = Guid.NewGuid();
        await desk.PunchAsync("break", key: key);
        var paused = await desk.PunchAsync("break", key: key);
        Assert.NotEqual(JsonValueKind.Null, paused.GetProperty("current").GetProperty("breakSince").ValueKind);
        await desk.Central.ExecuteAsync("UPDATE dbo.StaffAttendanceBreaks SET StartAt = DATEADD(MINUTE, -45, StartAt);");
        await desk.PunchAsync("resume");
        await desk.PunchAsync("break");
        await desk.PunchAsync("out");
        Assert.Equal(0, await desk.CountAsync("StaffAttendanceBreaks", "EndAt IS NULL"));
        Assert.Equal(2, await desk.CountAsync("StaffAttendanceBreaks"));
        // قد يكون الحضور المؤخَّر أربع ساعات في يوم سابق محلياً، فيُقرأ الناتج من الفترة نفسها.
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceBreaks", "DATEDIFF(MINUTE, StartAt, EndAt) BETWEEN 45 AND 46"));
    }

    [Fact]
    public async Task Offline_punches_arrive_as_one_request_that_always_needs_approval()
    {
        if (await OpenAsync("AttendanceOffline") is not { } desk) return;
        await using var _ = desk;
        await desk.RunAsync(target => target.SaveSettingsAsync(ManagerActor, true, new() { ["offline"] = new(true, null), ["overnight"] = new(true, null), ["requireApproval"] = new(false, null) }, null, null, null, CancellationToken.None));
        // يومان: الحركتان طلب واحد بلا فترة مسجّلة.
        var key = Guid.NewGuid();
        await desk.PunchAsync("in", ago: 48 * 3600, key: key);
        await desk.PunchAsync("in", ago: 48 * 3600, key: key);
        await desk.PunchAsync("out", ago: 47 * 3600);
        Assert.Equal(0, await desk.CountAsync("StaffAttendance"));
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceRequests", "Kind = N'Both' AND Status = N'Pending' AND DATEDIFF(MINUTE, NewIn, NewOut) BETWEEN 59 AND 61"));
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceRequests"));
        var request = Assert.Single((await desk.ManageAsync()).GetProperty("requests").EnumerateArray()).GetProperty("id").GetGuid();
        await desk.RunAsync(target => target.DecideAsync(ManagerActor, true, request, new("approve", null, null, null, null), CancellationToken.None));
        Assert.Equal(1, await desk.CountAsync("StaffAttendance", "OutAt IS NOT NULL"));
        Assert.Equal(409, (await desk.RefusedAsync("in", ago: 5 * 86400)).StatusCode);

        // تأخر قصير: حضور عادي بوقت الخادم.
        await desk.PunchAsync("in", ago: 30);
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceRequests"));
        await desk.Central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(MINUTE, -30, InAt) WHERE OutAt IS NULL;");
        await desk.PunchAsync("out", ago: 600);
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceRequests", "Kind = N'Out' AND Status = N'Pending'"));
    }

    [Fact]
    public async Task Automatic_punches_skip_the_fingerprint_only_when_enabled()
    {
        if (await OpenAsync("AttendanceAuto") is not { } desk) return;
        await using var _ = desk;
        var ask = new AttendanceService.PunchContext(null, () => throw new AttendanceException("أكّد ببصمتك.", 403));
        await desk.SaveAsync(("autoIn", null));
        Assert.Equal("working", (await desk.PunchAsync("in", auto: true, context: ask)).GetProperty("state").GetString());
        Assert.Equal(409, (await desk.RefusedAsync("out", auto: true, context: ask)).StatusCode);
        Assert.Equal(403, (await desk.RefusedAsync("out", context: ask)).StatusCode);
    }

    [Fact]
    public async Task Small_fixes_pass_alone_and_others_need_evidence_and_both_approvals()
    {
        if (await OpenAsync("AttendanceApproval") is not { } desk) return;
        await using var _ = desk;
        await desk.PunchAsync("in");
        await desk.Central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = '2026-12-01T06:00:00', OutAt = '2026-12-01T14:00:00', WorkDate = '2026-12-01';");
        await desk.SaveAsync(("autoApprove", "10"), ("requireEvidence", null), ("managerApproval", null), ("requestAlert", null), ("approvers", Supervisor.ToString()));
        Task<JsonElement> Ask(string time, string? evidence) =>
            desk.RunAsync(target => target.RequestAsync(Employee, new("Fix", null, new(2026, 12, 1), time, null, "خطأ", evidence), CancellationToken.None));
        await Assert.ThrowsAnyAsync<AttendanceException>(() => Ask("08:05", null));
        await Ask("08:05", Photo);
        Assert.Equal(1, await desk.CountAsync("StaffAttendanceRequests", "Status = N'Approved' AND DATALENGTH(Evidence) = 44"));
        Assert.Equal(1, await desk.CountAsync("StaffAttendance", "InAt = '2026-12-01T06:05:00'"));

        await Ask("07:00", Photo);
        Assert.Equal("requestAlert", Assert.Single((await desk.AlertsAsync()).GetProperty("alerts").EnumerateArray()).GetProperty("key").GetString());
        Assert.True((await desk.RunAsync(async target => new { yes = await target.IsApproverAsync(SupervisorActor, CancellationToken.None) })).GetProperty("yes").GetBoolean());
        var seen = await desk.RunAsync(target => target.ManageAsync(SupervisorActor, false, null, null, CancellationToken.None, onlyRequests: true));
        Assert.Equal(0, seen.GetProperty("periods").GetArrayLength());
        var id = seen.GetProperty("requests").EnumerateArray().Single(entry => entry.GetProperty("status").GetString() == "Pending").GetProperty("id").GetGuid();
        await desk.RunAsync(target => target.DecideAsync(SupervisorActor, false, id, new("approve", null, null, null, null), CancellationToken.None));
        Assert.Equal(1, await desk.CountAsync("StaffAttendance", "InAt = '2026-12-01T06:05:00'"));
        await desk.RunAsync(target => target.DecideAsync(ManagerActor, true, id, new("approve", null, null, null, null), CancellationToken.None));
        Assert.Equal(1, await desk.CountAsync("StaffAttendance", "InAt = '2026-12-01T05:00:00'"));
    }
}
