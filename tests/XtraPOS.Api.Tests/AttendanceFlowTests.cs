using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«دوامي» و«إدارة الدوام» من جهاز تابع على مركز حقيقي. تحتاج SQL Server محلياً وإلا تُتخطى.</summary>
[Collection("MigrationGate")]
public sealed class AttendanceFlowTests
{
    private static readonly Guid Manager = Guid.Parse("50000000-0000-4000-8000-0000000000a1");
    private static readonly Guid Supervisor = Guid.Parse("50000000-0000-4000-8000-0000000000a2");
    private static readonly PosDeviceContext Employee = FollowerCentralDatabase.Actor;
    private static readonly PosDeviceContext ManagerActor = Employee with { UserId = Manager, DisplayName = "المدير" };
    private static readonly PosDeviceContext SupervisorActor = Employee with { UserId = Supervisor, DisplayName = "مشرف الفرع الثاني" };

    private sealed class Desk(FollowerCentralDatabase central, AttendanceService service)
    {
        public Task<JsonElement> RunAsync(Func<AttendanceService, Task<object>> action) => central.AsFollowerAsync(async () =>
            JsonDocument.Parse(JsonSerializer.Serialize(await action(service), new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement.Clone());

        public Task<JsonElement> PunchAsync(string action, Guid? key = null, string? previous = null, DateOnly? date = null, string? time = null) =>
            RunAsync(target => target.PunchAsync(Employee, new(action, key ?? Guid.NewGuid(), previous, date, time), CancellationToken.None));

        public Task<JsonElement> MineAsync() => RunAsync(target => target.MineAsync(Employee, null, null, CancellationToken.None));

        public Task<JsonElement> SaveAsync(params (string Key, bool On, string? Value)[] values) =>
            RunAsync(target => target.SaveSettingsAsync(ManagerActor, true, values.ToDictionary(entry => entry.Key, entry => new AttendanceSettingValue(entry.On, entry.Value)), null, null, null, CancellationToken.None));

        public async Task<AttendanceException> FailsAsync(Func<AttendanceService, Task<object>> action) => await Assert.ThrowsAsync<AttendanceException>(() => RunAsync(action));
    }

    private static async Task<(FollowerCentralDatabase, Desk)?> OpenAsync(string name)
    {
        var central = await FollowerCentralDatabase.CreateAsync(name);
        if (central is null) return null;
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
             VALUES ('{Manager}', N'mgr', N'MGR', N'المدير', N'x', 1, 0, SYSUTCDATETIME()), ('{Supervisor}', N'sup', N'SUP', N'مشرف الفرع الثاني', N'x', 1, 0, SYSUTCDATETIME());
             INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt)
             VALUES ('{Manager}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME()), ('{Supervisor}', '{FollowerCentralDatabase.OtherBranch}', 1, SYSUTCDATETIME());
             """);
        return (central, new Desk(central, new AttendanceService(central.Connections, FollowerCentralFlowTests.Endpoints(central), NullLogger<AttendanceService>.Instance)));
    }

    private static DateOnly LocalToday => AttendanceRules.LocalDay(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Hebron"));

    [Fact]
    public async Task Leaving_after_midnight_closes_the_same_shift_on_the_day_it_began()
    {
        if (await OpenAsync("AttendanceNight") is not var (central, desk)) return;
        await using var _ = central;
        await desk.PunchAsync("in");
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(HOUR, -11, InAt), OriginalIn = DATEADD(HOUR, -11, InAt), WorkDate = DATEADD(DAY, -1, WorkDate);");
        var night = await desk.MineAsync();
        Assert.Equal("working", night.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, night.GetProperty("previous").ValueKind);

        var today = await desk.RunAsync(service => service.ManageAsync(ManagerActor, true, null, null, CancellationToken.None));
        Assert.Equal(1, today.GetProperty("working").GetArrayLength());

        await desk.PunchAsync("out");
        var began = LocalToday.AddDays(-1);
        var day = await desk.RunAsync(service => service.ManageAsync(ManagerActor, true, began, began, CancellationToken.None));
        var period = Assert.Single(day.GetProperty("periods").EnumerateArray());
        Assert.Equal("Completed", period.GetProperty("state").GetString());
        Assert.InRange(period.GetProperty("minutes").GetInt32(), 660, 661);
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));
    }

    [Fact]
    public async Task Pay_is_for_the_manager_and_turns_the_attendance_into_wage_cost()
    {
        if (await OpenAsync("AttendancePay") is not var (central, desk)) return;
        await using var _ = central;
        await desk.PunchAsync("in");
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(HOUR, -8, InAt), WorkDate = DATEADD(DAY, -1, WorkDate), OutAt = InAt, OutSource = N'Punch';");
        var day = LocalToday.AddDays(-1);
        async Task<WageCost?> CostAsync()
        {
            await using var connection = new SqlConnection(central.ConnectionString);
            await connection.OpenAsync();
            return await AttendanceService.WageCostAsync(connection, Employee.BusinessId, day, day, CancellationToken.None);
        }

        Assert.Equal((0, 1), await CostAsync() is { } lacking ? (lacking.CoveredDays, lacking.Missing.Count) : default);
        AttendanceService.PayRequest hourly = new("Hourly", 15.5m, day);
        Assert.Equal(403, (await desk.FailsAsync(service => service.SavePayAsync(SupervisorActor, false, Employee.UserId, hourly, CancellationToken.None))).StatusCode);
        Assert.Equal(403, (await desk.FailsAsync(service => service.PayAsync(SupervisorActor, false, CancellationToken.None))).StatusCode);
        Assert.Equal(404, (await desk.FailsAsync(service => service.SavePayAsync(ManagerActor, true, Guid.NewGuid(), hourly, CancellationToken.None))).StatusCode);
        Assert.Single((await desk.RunAsync(service => service.PayAsync(ManagerActor, true, CancellationToken.None))).GetProperty("missing").EnumerateArray());
        var saved = await desk.RunAsync(service => service.SavePayAsync(ManagerActor, true, Employee.UserId, hourly, CancellationToken.None));
        Assert.Empty(saved.GetProperty("missing").EnumerateArray());
        Assert.Equal(15.5m, Assert.Single(saved.GetProperty("staff").EnumerateArray()).GetProperty("current").GetProperty("amount").GetDecimal());

        var cost = await CostAsync();
        Assert.Equal(1, cost!.CoveredDays);
        Assert.Equal(124m, Assert.Single(cost.Rows).Shares.Sum(share => share.Cost));
    }

    [Fact]
    public async Task A_punch_without_the_required_fingerprint_records_nothing()
    {
        if (await OpenAsync("AttendanceFingerprint") is not var (central, desk)) return;
        await using var _ = central;
        var asked = 0;
        Func<Task<bool>> confirm = () => { asked++; throw new AttendanceException("أكّد ببصمتك لتسجيل الدوام.", 403); };
        var key = Guid.NewGuid();
        Assert.Equal(403, (await desk.FailsAsync(service => service.PunchAsync(Employee, new("in", key, null, null, null), CancellationToken.None, new(null, confirm)))).StatusCode);
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));

        await desk.RunAsync(service => service.PunchAsync(Employee, new("in", key, null, null, null), CancellationToken.None, new(null, () => Task.FromResult(true))));
        // الحركة نفسها بعد انقطاع: سُجلت ببصمتها، فلا تُطلب ثانية ولا تتكرر.
        await desk.RunAsync(service => service.PunchAsync(Employee, new("in", key, null, null, null), CancellationToken.None, new(null, confirm)));
        Assert.Equal(1, asked);
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));

        // أوقفها المدير: السحب وحده.
        await desk.SaveAsync(("fingerprint", false, null));
        await desk.RunAsync(service => service.PunchAsync(Employee, new("out", Guid.NewGuid(), null, null, null), CancellationToken.None, new(null, confirm)));
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task Punching_is_one_press_never_duplicated_and_asks_about_a_forgotten_exit()
    {
        if (await OpenAsync("AttendancePunch") is not var (central, desk)) return;
        await using var _ = central;
        Assert.Equal("none", (await desk.MineAsync()).GetProperty("state").GetString());
        Assert.Equal(409, (await desk.FailsAsync(service => service.PunchAsync(Employee, new("out", Guid.NewGuid(), null, null, null), CancellationToken.None))).StatusCode);

        // نفس الضغطة أُرسلت ثلاث مرات (شبكة بطيئة): حضور واحد.
        var key = Guid.NewGuid();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => desk.PunchAsync("in", key)));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));
        Assert.Equal("working", (await desk.MineAsync()).GetProperty("state").GetString());

        // حضور من أمس بلا انصراف.
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(HOUR, -30, InAt), WorkDate = DATEADD(DAY, -1, WorkDate);");
        var stale = await desk.MineAsync();
        Assert.Equal("none", stale.GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Null, stale.GetProperty("previous").ValueKind);
        Assert.NotNull((await desk.FailsAsync(service => service.PunchAsync(Employee, new("in", Guid.NewGuid(), null, null, null), CancellationToken.None))).Details);

        // «ما زلت على رأس العمل» ثم حضور جديد مع إحالة السابق للمراجعة.
        Assert.Equal("working", (await desk.PunchAsync("in", previous: "stillWorking")).GetProperty("state").GetString());
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET ConfirmedOpenAt = NULL;");
        var fresh = await desk.PunchAsync("in", previous: "review");
        Assert.Equal("working", fresh.GetProperty("state").GetString());
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance WHERE NeedsReview = 1 AND OutAt IS NULL;"));

        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(MINUTE, -5, InAt) WHERE NeedsReview = 0;");
        Assert.Equal("done", (await desk.PunchAsync("out")).GetProperty("state").GetString());
        Assert.Equal(409, (await desk.FailsAsync(service => service.PunchAsync(Employee, new("in", Guid.NewGuid(), null, null, null), CancellationToken.None))).StatusCode);
        await desk.SaveAsync(("multiplePeriods", true, null));
        Assert.Equal("working", (await desk.PunchAsync("in")).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Corrections_need_another_person_keep_the_original_and_respect_branch_scope()
    {
        if (await OpenAsync("AttendanceRequests") is not var (central, desk)) return;
        await using var _ = central;
        var day = LocalToday.AddDays(-3);
        Task<JsonElement> Ask(string kind, DateOnly date, string? inTime, string? outTime, PosDeviceContext? who = null, Guid? id = null) =>
            desk.RunAsync(service => service.RequestAsync(who ?? Employee, new(kind, id, date, inTime, outTime, "نسيت"), CancellationToken.None));
        Task<JsonElement> Decide(PosDeviceContext who, bool all, Guid id, string action, string? inTime = null, string? note = null) =>
            desk.RunAsync(service => service.DecideAsync(who, all, id, new(action, null, inTime, null, note), CancellationToken.None));

        var asked = await Ask("Both", day, "08:00", "16:00");
        var request = asked.GetProperty("requests")[0].GetProperty("id").GetGuid();
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));
        await Assert.ThrowsAsync<AttendanceException>(() => Ask("Both", day, "09:00", "10:00"));
        Assert.Equal(403, (await Assert.ThrowsAsync<AttendanceException>(() => Decide(Employee, true, request, "approve"))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<AttendanceException>(() => Decide(SupervisorActor, false, request, "approve"))).StatusCode);
        await Assert.ThrowsAsync<AttendanceException>(() => Decide(ManagerActor, true, request, "reject"));

        // «التعديل والموافقة»، ثم لا يُبت فيه مرتين.
        await Decide(ManagerActor, true, request, "approve", "08:30");
        Assert.Equal(409, (await Assert.ThrowsAsync<AttendanceException>(() => Decide(ManagerActor, true, request, "approve"))).StatusCode);
        var mine = await desk.RunAsync(service => service.MineAsync(Employee, day, day, CancellationToken.None));
        var period = Assert.Single(mine.GetProperty("periods").EnumerateArray());
        Assert.Equal(450, period.GetProperty("minutes").GetInt32());
        Assert.Equal(1, mine.GetProperty("unseen").GetInt32());
        Assert.Equal(1, mine.GetProperty("summary").GetProperty("forgotten").GetInt32());

        // التداخل مرفوض، والتصحيح يبقي القيم السابقة في السجل.
        await Assert.ThrowsAsync<AttendanceException>(() => Ask("Both", day, "10:00", "11:00"));
        var fix = (await Ask("Fix", day, null, "17:00", id: period.GetProperty("id").GetGuid())).GetProperty("requests").EnumerateArray().First(entry => entry.GetProperty("status").GetString() == "Pending").GetProperty("id").GetGuid();
        await Decide(ManagerActor, true, fix, "approve");
        var log = await desk.RunAsync(service => service.LogAsync(ManagerActor, true, day, day, CancellationToken.None));
        Assert.Equal(["Update", "Create"], log.GetProperty("rows").EnumerateArray().Select(entry => entry.GetProperty("action").GetString()));
        Assert.Equal(TimeSpan.FromHours(1), log.GetProperty("rows")[0].GetProperty("newOut").GetDateTime() - log.GetProperty("rows")[0].GetProperty("oldOut").GetDateTime());

        // المشرف لا يرى فرعاً غير فرعه، والمدير يرى الكل.
        var narrow = await desk.RunAsync(service => service.ManageAsync(SupervisorActor, false, day, day, CancellationToken.None));
        Assert.Empty(narrow.GetProperty("periods").EnumerateArray());
        Assert.Single(narrow.GetProperty("branches").EnumerateArray());
        var wide = await desk.RunAsync(service => service.ManageAsync(ManagerActor, true, day, day, CancellationToken.None));
        Assert.Single(wide.GetProperty("periods").EnumerateArray());
        Assert.Equal(3, wide.GetProperty("employees").GetArrayLength());
        Assert.Equal(510, wide.GetProperty("periods")[0].GetProperty("minutes").GetInt32());
        // من سجّل خارج فروع المشرف يُعرف أنه سجّل فقط، ولا يظهر للمدير كذلك.
        Assert.Equal(FollowerCentralDatabase.User, narrow.GetProperty("elsewhere")[0].GetGuid());
        Assert.Empty(wide.GetProperty("elsewhere").EnumerateArray());

        // رفض بسبب، وإلغاء الموظف لطلبه.
        var other = (await Ask("Both", day.AddDays(-1), "08:00", "16:00")).GetProperty("requests").EnumerateArray().First(entry => entry.GetProperty("status").GetString() == "Pending").GetProperty("id").GetGuid();
        await Decide(ManagerActor, true, other, "reject", note: "لم تكن في الفرع");
        await Ask("Both", day.AddDays(-1), "09:00", "12:00");
        var pending = (await desk.MineAsync()).GetProperty("requests").EnumerateArray().First(entry => entry.GetProperty("status").GetString() == "Pending").GetProperty("id").GetGuid();
        await desk.RunAsync(service => service.CancelRequestAsync(Employee, pending, CancellationToken.None));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendanceRequests WHERE Status = N'Pending';"));
    }

    private static string LocalNow => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Hebron")).ToString("HH:mm");

    private static JsonElement PendingOf(JsonElement mine) => mine.GetProperty("requests").EnumerateArray().First(entry => entry.GetProperty("status").GetString() == "Pending");

    [Fact]
    public async Task A_forgotten_arrival_puts_the_employee_on_duty_until_it_is_decided()
    {
        if (await OpenAsync("AttendanceForgotIn") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(("multiplePeriods", true, null));
        // الوقت المطلوب قبل ثلاث ساعات، والطلب أُرسل قبل ساعتين.
        async Task<Guid> AskAsync()
        {
            var mine = await desk.RunAsync(service => service.RequestAsync(Employee, new("In", null, LocalToday, LocalNow, null, null), CancellationToken.None));
            Assert.Equal("working", mine.GetProperty("state").GetString());
            Assert.Equal("Requested", mine.GetProperty("current").GetProperty("inSource").GetString());
            await central.ExecuteAsync("""
                UPDATE dbo.StaffAttendance SET InAt = DATEADD(HOUR, -3, InAt) WHERE InSource = N'Requested';
                UPDATE dbo.StaffAttendanceRequests SET NewIn = DATEADD(HOUR, -3, NewIn), CreatedAt = DATEADD(HOUR, -2, CreatedAt) WHERE Status = N'Pending';
                """);
            return PendingOf(mine).GetProperty("id").GetGuid();
        }
        Task<JsonElement> Decide(Guid id, string action) => desk.RunAsync(service => service.DecideAsync(ManagerActor, true, id, new(action, null, null, null, "السبب"), CancellationToken.None));
        Task Clear() => central.ExecuteAsync("UPDATE dbo.StaffAttendance SET Voided = 1; UPDATE dbo.StaffAttendanceRequests SET Status = N'Cancelled' WHERE Status = N'Pending';");
        const string Live = "SELECT COUNT(*) FROM dbo.StaffAttendance WHERE Voided = 0 AND ";

        // انصرف قبل القرار: لا ساعات مكتملة، ثم الموافقة تعتمدها.
        var request = await AskAsync();
        var left = await desk.PunchAsync("out");
        Assert.Equal("done", left.GetProperty("state").GetString());
        Assert.Equal("Unapproved", left.GetProperty("finished")[0].GetProperty("state").GetString());
        Assert.Equal(0, left.GetProperty("summary").GetProperty("completedMinutes").GetInt32());
        await Decide(request, "approve");
        var approved = await desk.MineAsync();
        Assert.Equal("Completed", approved.GetProperty("finished")[0].GetProperty("state").GetString());
        Assert.InRange(approved.GetProperty("summary").GetProperty("completedMinutes").GetInt32(), 179, 182);
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));
        await Clear();

        // رُفض وهو على رأس العمل: يبقى مداوماً من وقت إرسال الطلب.
        await Decide(await AskAsync(), "reject");
        var refused = await desk.MineAsync();
        Assert.Equal("working", refused.GetProperty("state").GetString());
        Assert.InRange(refused.GetProperty("current").GetProperty("minutes").GetInt32(), 119, 121);
        Assert.Equal("Correction", refused.GetProperty("current").GetProperty("inSource").GetString());
        await Clear();

        // رُفض بعد انصرافه: يبقى الانصراف والساعات منذ إرسال الطلب.
        request = await AskAsync();
        await desk.PunchAsync("out");
        await Decide(request, "reject");
        Assert.Equal(1, await central.CountAsync(Live + "OutSource = N'Punch' AND InSource = N'Correction' AND DATEDIFF(MINUTE, InAt, OutAt) BETWEEN 119 AND 121;"));
        await Clear();

        // ألغى طلبه وهو على رأس العمل: يعود إلى تسجيل الحضور.
        request = await AskAsync();
        Assert.Equal("none", (await desk.RunAsync(service => service.CancelRequestAsync(Employee, request, CancellationToken.None))).GetProperty("state").GetString());

        // نسي الانصراف أيضاً: طلب واحد بالوقتين.
        request = await AskAsync();
        await desk.RunAsync(service => service.RequestAsync(Employee, new("Out", null, LocalToday, null, LocalNow, null), CancellationToken.None));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendanceRequests WHERE Status = N'Pending' AND Kind = N'Both' AND NewOut IS NOT NULL;"));
        await Decide(request, "approve");
        Assert.Equal("done", (await desk.MineAsync()).GetProperty("state").GetString());
        await Clear();

        // التسجيل يحتاج تحققاً: الطلب المرفوض لا يثبت حضوراً.
        await desk.SaveAsync(("multiplePeriods", true, null), ("network", true, "10.0.0.1"));
        await Decide(await AskAsync(), "reject");
        Assert.Equal("none", (await desk.MineAsync()).GetProperty("state").GetString());
        Assert.Equal(0, await central.CountAsync(Live + "1 = 1;"));
    }

    [Fact]
    public async Task An_earlier_arrival_requested_after_punching_in_corrects_that_shift()
    {
        if (await OpenAsync("AttendanceEarlier") is not var (central, desk)) return;
        await using var _ = central;
        await desk.PunchAsync("in");
        // طلب قديم غير مرتبط بالدوام (قبل هذا الإصدار)، وطلب جديد: كلاهما يصحح الدوام نفسه.
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(MINUTE, 5, InAt);");
        var request = PendingOf(await desk.RunAsync(service => service.RequestAsync(Employee, new("In", null, LocalToday, LocalNow, null, null), CancellationToken.None)));
        Assert.NotEqual(JsonValueKind.Null, request.GetProperty("attendanceId").ValueKind);
        await central.ExecuteAsync("UPDATE dbo.StaffAttendanceRequests SET AttendanceID = NULL;");
        await desk.RunAsync(service => service.DecideAsync(ManagerActor, true, request.GetProperty("id").GetGuid(), new("approve", null, null, null, null), CancellationToken.None));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance WHERE InSource = N'Correction' AND OutAt IS NULL AND InAt < OriginalIn;"));

        // حركة يدوية أبكر بلا انصراف وهو على رأس العمل: لا دوام ثانٍ.
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(MINUTE, 5, InAt);");
        AttendanceService.ManualRequest entry = new(null, FollowerCentralDatabase.User, FollowerCentralDatabase.OtherBranch, LocalToday, LocalNow, null, "نسي");
        Assert.Contains("دوام جارٍ", (await desk.FailsAsync(service => service.ManualAsync(ManagerActor, true, entry, CancellationToken.None))).Message);
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));
    }

    [Fact]
    public async Task Settings_gate_manual_entries_locked_periods_and_automatic_approval()
    {
        if (await OpenAsync("AttendanceSettings") is not var (central, desk)) return;
        await using var _ = central;
        var day = LocalToday.AddDays(-3);
        AttendanceService.ManualRequest Entry(DateOnly date, Guid? id = null) => new(id, FollowerCentralDatabase.User, FollowerCentralDatabase.OtherBranch, date, "08:00", "12:00", "عطل الهاتف");

        Assert.Equal(403, (await desk.FailsAsync(service => service.SaveSettingsAsync(SupervisorActor, false, [], null, null, null, CancellationToken.None))).StatusCode);
        Assert.Equal(403, (await desk.FailsAsync(service => service.ManualAsync(SupervisorActor, false, Entry(day), CancellationToken.None))).StatusCode);
        await desk.SaveAsync(("supervisorManual", true, null), ("requireApproval", false, null), ("lockPeriods", true, day.AddDays(-1).ToString("yyyy-MM-dd")));
        await desk.RunAsync(service => service.ManualAsync(SupervisorActor, false, Entry(day), CancellationToken.None));
        Assert.Equal(409, (await desk.FailsAsync(service => service.ManualAsync(SupervisorActor, false, Entry(day.AddDays(-1)), CancellationToken.None))).StatusCode);
        Assert.Equal(403, (await desk.FailsAsync(service => service.ManualAsync(ManagerActor, true, Entry(day) with { EmployeeId = Manager }, CancellationToken.None))).StatusCode);

        // بلا موافقة: الطلب يُطبَّق فوراً ويبقى محفوظاً.
        var mine = await desk.RunAsync(service => service.RequestAsync(Employee, new("Both", null, day.AddDays(1), "08:00", "15:00", null), CancellationToken.None));
        Assert.Equal("Approved", mine.GetProperty("requests")[0].GetProperty("status").GetString());
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));

        // الإلغاء للمدير فقط ولا يحذف الصف.
        var id = (Guid)(await central.ScalarAsync("SELECT TOP (1) AttendanceID FROM dbo.StaffAttendance ORDER BY InAt;"))!;
        Assert.Equal(403, (await desk.FailsAsync(service => service.VoidAsync(SupervisorActor, false, id, new("خطأ"), CancellationToken.None))).StatusCode);
        await desk.RunAsync(service => service.VoidAsync(ManagerActor, true, id, new("خطأ"), CancellationToken.None));
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance WHERE Voided = 0;"));

        await desk.SaveAsync(("enabled", false, null));
        Assert.False((await desk.MineAsync()).GetProperty("enabled").GetBoolean());
        Assert.Equal(409, (await desk.FailsAsync(service => service.PunchAsync(Employee, new("in", Guid.NewGuid(), null, null, null), CancellationToken.None))).StatusCode);
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendanceSettingsLog;"));
    }

    [Fact]
    public async Task Schedules_apply_by_scope_from_their_date_and_a_forgotten_shift_closes_as_an_estimate()
    {
        if (await OpenAsync("AttendancePolicies") is not var (central, desk)) return;
        await using var _ = central;
        var yesterday = LocalToday.AddDays(-1);
        await central.ExecuteAsync("UPDATE dbo.Users SET CreatedAt = DATEADD(DAY, -10, CreatedAt);");
        Task<JsonElement> Save(PosDeviceContext who, bool all, string scope, Guid? id, DateOnly? from, params (string Key, string? Value)[] on) => desk.RunAsync(service =>
            service.SaveSettingsAsync(who, all, on.ToDictionary(entry => entry.Key, entry => new AttendanceSettingValue(true, entry.Value)), scope, id, from, CancellationToken.None));
        Task<JsonElement> Manage(DateOnly day) => desk.RunAsync(service => service.ManageAsync(ManagerActor, true, day, day, CancellationToken.None));
        static JsonElement[] Of(JsonElement view, Guid employee) => view.GetProperty("days").EnumerateArray().Where(day => day.GetProperty("employeeId").GetGuid() == employee).ToArray();

        // اليوم فقط: أمس لا يتغير حتى يُطلب ذلك صراحة.
        await Save(ManagerActor, true, "General", null, null, ("dailyHours", "8"), ("absence", null));
        Assert.Empty(Of(await Manage(yesterday), FollowerCentralDatabase.User));
        await Save(ManagerActor, true, "General", null, yesterday, ("dailyHours", "8"), ("absence", null), ("supervisorSettings", null));
        var absent = await Manage(yesterday);
        Assert.True(Of(absent, FollowerCentralDatabase.User).Single().GetProperty("absent").GetBoolean());
        Assert.Contains("absence", absent.GetProperty("uses").EnumerateArray().Select(item => item.GetString()));

        // المشرف المفوَّض: فروعه وحدها، ومن اليوم فقط.
        await Save(SupervisorActor, false, "Branch", FollowerCentralDatabase.OtherBranch, null, ("dailyHours", "6"));
        await Assert.ThrowsAsync<AttendanceException>(() => Save(SupervisorActor, false, "Branch", FollowerCentralDatabase.Branch, null, ("dailyHours", "6")));
        await Assert.ThrowsAsync<AttendanceException>(() => Save(SupervisorActor, false, "Branch", FollowerCentralDatabase.OtherBranch, yesterday, ("dailyHours", "6")));
        await Assert.ThrowsAsync<AttendanceException>(() => Save(SupervisorActor, false, "General", null, null, ("dailyHours", "6")));

        // مجموعة: إنشاء ثم إعداداتها ثم إخفاؤها.
        var made = await desk.RunAsync(service => service.SaveGroupAsync(ManagerActor, true, new(null, "المناوبة المسائية", 1, [FollowerCentralDatabase.User]), CancellationToken.None));
        var team = made.GetProperty("id").GetGuid();
        Assert.Equal(1, made.GetProperty("groups")[0].GetProperty("members").GetArrayLength());
        await Save(ManagerActor, true, "Group", team, null, ("multiplePeriods", null));
        Assert.True((await desk.MineAsync()).GetProperty("settings").GetProperty("multiplePeriods").GetProperty("on").GetBoolean());
        await desk.RunAsync(service => service.RemoveGroupAsync(ManagerActor, true, team, CancellationToken.None));
        Assert.False((await desk.MineAsync()).GetProperty("settings").GetProperty("multiplePeriods").GetProperty("on").GetBoolean());

        // نسيان الانصراف مع «الإغلاق التلقائي»: وقت تقديري لا يدخل في المجموع حتى يعتمده المدير.
        await Save(ManagerActor, true, "General", null, null, ("autoClose", null), ("maxOpen", "10"));
        await desk.PunchAsync("in");
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET InAt = DATEADD(HOUR, -24, InAt), WorkDate = DATEADD(DAY, -1, WorkDate);");
        Assert.Equal("none", (await desk.MineAsync()).GetProperty("state").GetString());
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance WHERE OutSource = N'Auto' AND NeedsReview = 1 AND DATEDIFF(HOUR, InAt, OutAt) = 10;"));
        var estimate = (await Manage(LocalToday)).GetProperty("incomplete")[0];
        Assert.Equal("Estimated", estimate.GetProperty("state").GetString());
        await desk.RunAsync(service => service.ManualAsync(ManagerActor, true, new(estimate.GetProperty("id").GetGuid(), null, null, yesterday, "00:10", "08:10", "أكده الموظف"), CancellationToken.None));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.StaffAttendance WHERE NeedsReview = 1;"));
        Assert.Equal("working", (await desk.PunchAsync("in")).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_single_device_without_a_central_keeps_attendance_in_its_own_database()
    {
        // قاعدة فرع كاملة بترحيلات الفرع وحدها، بلا مركز محفوظ. الاتصال (الخادم والدخول) كقاعدة الاختبار الأخرى.
        if (await FollowerCentralDatabase.CreateAsync("AttendanceAlone") is not { } login) return;
        await using var _ = login;
        const string name = "XtraPOS_Branch_Test_Attendance";
        var builder = new SqlConnectionStringBuilder(login.ConnectionString);
        var drop = $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        await login.ExecuteAsync(drop);
        await login.ExecuteAsync($"CREATE DATABASE [{name}] COLLATE Arabic_CI_AS;");
        try
        {
            var own = new SqlConnectionFactory(Options.Create(new SqlServerOptions
            {
                Server = builder.DataSource,
                Database = name,
                User = string.IsNullOrEmpty(builder.UserID) ? null : builder.UserID,
                Password = string.IsNullOrEmpty(builder.Password) ? null : builder.Password,
                ConnectTimeoutSeconds = 15,
            }));
            await new MigrationRunner(own, NullLogger<MigrationRunner>.Instance).ApplyPendingAsync(CancellationToken.None);
            var protection = new EphemeralDataProtectionProvider();
            var endpoints = new SyncEndpointStore(own, protection, new CentralConnectionFileStore(protection, Path.GetTempPath()), new FollowerCentralFlowTests.TestHost());
            var service = new AttendanceService(own, endpoints, NullLogger<AttendanceService>.Instance);
            await service.PunchAsync(Employee, new("in", Guid.NewGuid(), null, null, null), CancellationToken.None);
            await service.ManageAsync(ManagerActor, true, null, null, CancellationToken.None);
            await using var connection = new SqlConnection(own.CreateBranchConnectionString());
            await connection.OpenAsync();
            await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.StaffAttendance WHERE OutAt IS NULL;", connection);
            Assert.Equal(1, (int)(await count.ExecuteScalarAsync())!);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await login.ExecuteAsync(drop);
        }
    }
}
