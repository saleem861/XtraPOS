using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.DailyTasks;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«سجل المهمات اليومية» من جهاز تابع على مركز حقيقي. تحتاج SQL Server محلياً وإلا تُتخطى.</summary>
[Collection("MigrationGate")]
public sealed class DailyTaskFlowTests
{
    private static readonly Guid Manager = Guid.Parse("50000000-0000-4000-8000-0000000000b1");
    private static readonly Guid Seller = Guid.Parse("50000000-0000-4000-8000-0000000000b2");
    private static readonly Guid Other = Guid.Parse("50000000-0000-4000-8000-0000000000b3");
    private static readonly PosDeviceContext ManagerActor = FollowerCentralDatabase.Actor with { UserId = Manager, DisplayName = "المدير" };
    private static readonly PosDeviceContext SellerActor = ManagerActor with { UserId = Seller, DisplayName = "سامي" };
    private static readonly PosDeviceContext OtherActor = ManagerActor with { UserId = Other, DisplayName = "ليث" };

    private sealed class Desk(FollowerCentralDatabase central, DailyTaskService service)
    {
        public DailyTaskService Service => service;

        public Task<JsonElement> RunAsync(Func<DailyTaskService, Task<object>> action) => central.AsFollowerAsync(async () =>
            JsonDocument.Parse(JsonSerializer.Serialize(await action(service), new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement.Clone());

        public async Task<JsonElement[]> TasksAsync(PosDeviceContext actor) => [.. (await RunAsync(target => target.MineAsync(actor, null, CancellationToken.None))).GetProperty("tasks").EnumerateArray()];

        public Task<JsonElement> ActAsync(PosDeviceContext actor, JsonElement task, string action, Dictionary<string, TaskFieldValue>? values = null, string? reason = null, Guid? key = null) =>
            RunAsync(target => target.ActAsync(actor, task.GetProperty("id").GetGuid(), new(action, key ?? Guid.NewGuid(), task.GetProperty("version").GetInt32(), values, reason), CancellationToken.None));

        public Task<JsonElement> SaveAsync(TaskDefinition definition, Guid? id = null, int version = 0, string name = "نموذج") =>
            RunAsync(target => target.SaveTemplateAsync(ManagerActor, true, new(id, name, definition, version), CancellationToken.None));

        public Task<JsonElement> DayAsync(PosDeviceContext actor, bool all) => RunAsync(target => target.DayAsync(actor, all, null, CancellationToken.None));

        public async Task<DailyTaskException> FailsAsync(Func<Task<JsonElement>> action) => await Assert.ThrowsAsync<DailyTaskException>(action);
    }

    private static async Task<(FollowerCentralDatabase, Desk)?> OpenAsync(string name, bool enable = true)
    {
        var central = await FollowerCentralDatabase.CreateAsync(name);
        if (central is null) return null;
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
             VALUES ('{Manager}', N'mgr', N'MGR', N'المدير', N'x', 1, 0, SYSUTCDATETIME()), ('{Seller}', N'sami', N'SAMI', N'سامي', N'x', 1, 0, SYSUTCDATETIME()), ('{Other}', N'laith', N'LAITH', N'ليث', N'x', 1, 0, SYSUTCDATETIME());
             INSERT INTO dbo.UserRoles (UserID, RoleID, AssignedAt) SELECT '{Manager}', RoleID, SYSUTCDATETIME() FROM dbo.Roles WHERE RoleCode = N'Admin';
             INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt)
             VALUES ('{Manager}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME()), ('{Seller}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME()), ('{Other}', '{FollowerCentralDatabase.OtherBranch}', 1, SYSUTCDATETIME());
             """);
        var desk = new Desk(central, new DailyTaskService(central.Connections, FollowerCentralFlowTests.Endpoints(central), NullLogger<DailyTaskService>.Instance));
        if (enable) await desk.RunAsync(service => service.SaveSettingsAsync(ManagerActor, true, new(true), CancellationToken.None));
        return (central, desk);
    }

    private static TaskLine Line(string title, params TaskField[] fields) => new(Guid.NewGuid(), null, title, null, 2, 1, false, new("daily"), new("day"), 0, [.. fields]);

    private static TaskDefinition For(TaskAudience audience, params TaskLine[] lines) => new(audience, [], [.. lines]);

    [Fact]
    public async Task Nothing_shows_or_is_created_until_the_manager_turns_it_on()
    {
        if (await OpenAsync("TasksOff", enable: false) is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each"), Line("تنظيف")));
        Assert.False((await desk.RunAsync(service => service.MineAsync(SellerActor, null, CancellationToken.None))).GetProperty("enabled").GetBoolean());
        Assert.Empty((await desk.DayAsync(ManagerActor, true)).GetProperty("tasks").EnumerateArray());
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems;"));
        Assert.Equal(403, (await desk.FailsAsync(() => desk.RunAsync(service => service.SetupAsync(SellerActor, false, CancellationToken.None)))).StatusCode);
    }

    [Fact]
    public async Task One_tap_finishes_a_task_once_and_only_its_owner_can()
    {
        if (await OpenAsync("TasksOnce") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each"), Line("تنظيف"), Line("ترتيب")));
        // فتح من جهازين معاً: لا نسخ إضافية.
        await Task.WhenAll(desk.TasksAsync(SellerActor), desk.TasksAsync(OtherActor), desk.TasksAsync(SellerActor));
        // سامي وليث، والمدير لا تصله المهام العامة (كاشير الاختبار دوره مدير أيضاً).
        Assert.Equal(4, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems;"));

        var task = (await desk.TasksAsync(SellerActor))[0];
        Assert.Equal(404, (await desk.FailsAsync(() => desk.ActAsync(OtherActor, task, "done"))).StatusCode);
        var key = Guid.NewGuid();
        await desk.ActAsync(SellerActor, task, "done", key: key);
        await desk.ActAsync(SellerActor, task, "done", key: key);
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskEvents WHERE Action = N'Done';"));
        Assert.Equal(409, (await desk.FailsAsync(() => desk.ActAsync(SellerActor, task, "done"))).StatusCode);

        var finished = (await desk.TasksAsync(SellerActor)).Single(entry => entry.GetProperty("status").GetString() == "Done");
        Assert.True(finished.GetProperty("canUndo").GetBoolean());
        await desk.ActAsync(SellerActor, finished, "undo");
        Assert.All(await desk.TasksAsync(SellerActor), entry => Assert.Equal("Pending", entry.GetProperty("status").GetString()));

        await central.ExecuteAsync("UPDATE dbo.DailyTaskItems SET Status = N'Done', DoneByID = EmployeeID, DoneByName = EmployeeName, FinishedAt = DATEADD(MINUTE, -11, SYSUTCDATETIME()), RecordVersion = 9 WHERE EmployeeName = N'سامي';");
        var old = (await desk.TasksAsync(SellerActor))[0];
        Assert.Equal(409, (await desk.FailsAsync(() => desk.ActAsync(SellerActor, old, "undo"))).StatusCode);
    }

    [Fact]
    public async Task A_shared_task_is_done_once_for_the_branch()
    {
        if (await OpenAsync("TasksShared") is not var (central, desk)) return;
        await using var _ = central;
        await central.ExecuteAsync($"INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES ('{Other}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME());");
        await desk.SaveAsync(For(new("Shared", [FollowerCentralDatabase.Branch]), Line("تنظيف الرصيف")));
        var seen = Assert.Single(await desk.TasksAsync(SellerActor));
        Assert.Single(await desk.TasksAsync(OtherActor));
        await desk.ActAsync(OtherActor, seen, "done");
        Assert.Contains("ليث", (await desk.FailsAsync(() => desk.ActAsync(SellerActor, seen, "done"))).Message);
        Assert.Equal("ليث", Assert.Single(await desk.TasksAsync(SellerActor)).GetProperty("doneBy").GetString());
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems;"));
    }

    [Fact]
    public async Task The_employee_sees_his_tasks_in_the_order_set_in_the_template()
    {
        if (await OpenAsync("TasksOrder") is not var (central, desk)) return;
        await using var _ = central;
        // الموعد والأهمية لا يغيران الترتيب: الأخيرة أبكر موعداً وأعلى أهمية.
        var (first, second, third) = (Line("ترتيب الرفوف") with { Timing = new("times", ["20:00"]), Priority = 3 }, Line("تنظيف"), Line("عد الصندوق") with { Timing = new("times", ["07:00"]), Priority = 1 });
        TaskAudience audience = new("Each", Employees: [Seller]);
        var id = (await desk.SaveAsync(For(audience, first, second, third))).GetProperty("saved").GetGuid();
        string[] Titles(JsonElement[] tasks) => [.. tasks.Select(task => task.GetProperty("title").GetString()!)];
        Assert.Equal(["ترتيب الرفوف", "تنظيف", "عد الصندوق"], Titles(await desk.TasksAsync(SellerActor)));

        // بعد إنجاز مهمة ثم تغيير الترتيب في النموذج: الكل بالترتيب الجديد.
        var tasks = await desk.TasksAsync(SellerActor);
        await desk.ActAsync(SellerActor, tasks[1], "done", new());
        await desk.SaveAsync(For(audience, third, second, first), id, 1);
        Assert.Equal(["عد الصندوق", "تنظيف", "ترتيب الرفوف"], Titles(await desk.TasksAsync(SellerActor)));
    }

    [Fact]
    public async Task Editing_a_template_changes_what_has_not_started_and_keeps_old_results()
    {
        if (await OpenAsync("TasksEdit") is not var (central, desk)) return;
        await using var _ = central;
        TaskField glass = new("g", "match", "الزجاج", true, AskReason: true);
        var (clean, check, extra) = (Line("تنظيف"), Line("تفقد الزجاج", glass), Line("ترتيب"));
        TaskAudience audience = new("Each", Employees: [Seller]);
        var saved = await desk.SaveAsync(For(audience, clean, check, extra));
        var id = saved.GetProperty("saved").GetGuid();
        var tasks = await desk.TasksAsync(SellerActor);
        var second = tasks.Single(task => task.GetProperty("title").GetString() == "تفقد الزجاج");
        Assert.Contains("السبب", (await desk.FailsAsync(() => desk.ActAsync(SellerActor, second, "done", new() { ["g"] = new("bad") }))).Message);
        await desk.ActAsync(SellerActor, second, "done", new() { ["g"] = new("bad", Reason: "كسر صغير") });

        Assert.Equal(409, (await desk.FailsAsync(() => desk.SaveAsync(For(audience, clean), id, 7))).StatusCode);
        await desk.SaveAsync(For(audience, clean with { Title = "تنظيف الأرضية" }, check with { Title = "فحص آخر", Fields = [] }), id, 1);
        tasks = await desk.TasksAsync(SellerActor);
        Assert.Equal(["تفقد الزجاج", "تنظيف الأرضية"], tasks.Select(task => task.GetProperty("title").GetString()!).Order());
        var kept = tasks.Single(task => task.GetProperty("status").GetString() == "Done");
        Assert.True(kept.GetProperty("issue").GetBoolean());
        Assert.Equal("كسر صغير", kept.GetProperty("values").GetProperty("g").GetProperty("reason").GetString());
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems WHERE Status = N'Void' AND Title = N'ترتيب';"));

        // إيقاف النموذج يلغي ما لم يبدأ فقط، وتشغيله يعيده بلا نسخة ثانية.
        await desk.RunAsync(service => service.SetStateAsync(ManagerActor, true, id, new("Stopped"), CancellationToken.None));
        Assert.Single(await desk.TasksAsync(SellerActor));
        await desk.RunAsync(service => service.SetStateAsync(ManagerActor, true, id, new("Active"), CancellationToken.None));
        Assert.Equal(2, (await desk.TasksAsync(SellerActor)).Length);
        Assert.Equal(3, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems;"));
    }

    [Fact]
    public async Task The_supervisor_sees_his_branches_and_the_reason_of_what_was_not_possible()
    {
        if (await OpenAsync("TasksFollow") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each"), Line("تشغيل المولد")));
        var task = Assert.Single(await desk.TasksAsync(SellerActor));
        Assert.Contains("سبب", (await desk.FailsAsync(() => desk.ActAsync(SellerActor, task, "unable"))).Message);
        await desk.ActAsync(SellerActor, task, "unable", reason: "لا يوجد وقود");

        Assert.Equal(2, (await desk.DayAsync(ManagerActor, true)).GetProperty("tasks").GetArrayLength());
        var branch = await desk.DayAsync(OtherActor, false);
        Assert.Equal("ليث", Assert.Single(branch.GetProperty("tasks").EnumerateArray()).GetProperty("employeeName").GetString());
        // ليث لم يسجل حضوره ولم يعمل شيئاً، وسامي عمل فلا يُعد غائباً.
        Assert.Equal(Other, Assert.Single((await desk.DayAsync(ManagerActor, true)).GetProperty("absent").EnumerateArray()).GetGuid());

        var id = task.GetProperty("id").GetGuid();
        var events = await desk.RunAsync(service => service.EventsAsync(ManagerActor, true, id, CancellationToken.None));
        Assert.Equal("لا يوجد وقود", Assert.Single(events.GetProperty("events").EnumerateArray()).GetProperty("after").GetString());
        Assert.Empty((await desk.RunAsync(service => service.EventsAsync(OtherActor, false, id, CancellationToken.None))).GetProperty("events").EnumerateArray());

        // نفّذها لاحقاً: تصير منجزة والتعذر باقٍ في السجل.
        await desk.ActAsync(SellerActor, Assert.Single(await desk.TasksAsync(SellerActor)), "done");
        Assert.Equal(2, await central.CountAsync($"SELECT COUNT(*) FROM dbo.DailyTaskEvents WHERE ItemID = '{id}';"));
    }

    [Fact]
    public async Task The_shift_comes_from_the_real_punch_and_preview_writes_nothing()
    {
        if (await OpenAsync("TasksShift") is not var (central, desk)) return;
        await using var _ = central;
        var evening = For(new("Each", Shift: "evening"), Line("إغلاق"));
        var preview = await desk.RunAsync(service => service.PreviewAsync(ManagerActor, true, new(null, "ن", evening, null), CancellationToken.None));
        Assert.True(preview.GetProperty("waitsForShift").GetBoolean());
        Assert.Empty(preview.GetProperty("people").EnumerateArray());
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskTemplates;"));

        var today = (await desk.SaveAsync(evening)).GetProperty("today").GetString()!;
        Assert.Empty(await desk.TasksAsync(SellerActor));
        // حضر الخامسة مساءً: ورديته مسائية فتظهر مهمتها. والغد لا يُعرف بعد.
        var arrived = TimeZoneInfo.ConvertTimeToUtc(DateTime.Parse($"{today}T17:00"), TimeZoneInfo.FindSystemTimeZoneById("Asia/Hebron"));
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.StaffAttendance (AttendanceID, BusinessID, EmployeeID, EmployeeName, BranchID, BranchName, WorkDate, InAt, OutAt, InSource, CreatedByID, CreatedByName)
             VALUES (NEWID(), '{FollowerCentralDatabase.Business}', '{Seller}', N'سامي', '{FollowerCentralDatabase.Branch}', N'Shop1', '{today}', '{arrived:s}', '{arrived.AddHours(1):s}', N'Punch', '{Seller}', N'سامي');
             """);
        Assert.Equal("إغلاق", Assert.Single(await desk.TasksAsync(SellerActor)).GetProperty("title").GetString());
        Assert.Empty(await desk.TasksAsync(OtherActor));

        await desk.SaveAsync(For(new("Each"), Line("تنظيف")));
        var count = await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems;");
        var tomorrow = await desk.RunAsync(service => service.MineAsync(SellerActor, DateOnly.Parse(today).AddDays(1), CancellationToken.None));
        Assert.Equal("تنظيف", Assert.Single(tomorrow.GetProperty("tasks").EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal(count, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems;"));
    }

    [Fact]
    public async Task A_video_arrives_in_parts_and_is_joined_once_all_are_there()
    {
        if (await OpenAsync("TasksParts") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each", Employees: [Seller]), Line("تصوير المحل", new TaskField("v", "video", "فيديو الواجهة", true))));
        var task = Assert.Single(await desk.TasksAsync(SellerActor));
        var id = task.GetProperty("id").GetGuid();
        byte[] bytes = [0, 0, 0, 24, .. "ftypmp42"u8, .. Enumerable.Range(0, 5000).Select(index => (byte)(index % 251))];
        var text = Convert.ToBase64String(bytes);
        string[] parts = [text[..2000], text[2000..4000], text[4000..]];
        var key = Guid.NewGuid();
        Task<JsonElement> PartAsync(PosDeviceContext actor, int part, string data, int count = 3) =>
            desk.RunAsync(service => service.UploadAsync(actor, id, new(key, "v", data, null, null, part, count), CancellationToken.None));

        Assert.False((await PartAsync(SellerActor, 0, parts[0])).GetProperty("done").GetBoolean());
        // إعادة الجزء بعد انقطاع لا تكرره، وجزء من غير صاحب المهمة مرفوض.
        Assert.False((await PartAsync(SellerActor, 0, parts[0])).GetProperty("done").GetBoolean());
        Assert.Equal(404, (await desk.FailsAsync(() => PartAsync(OtherActor, 1, parts[1]))).StatusCode);
        Assert.Equal(400, (await desk.FailsAsync(() => PartAsync(SellerActor, 3, parts[1]))).StatusCode);
        Assert.Equal(400, (await desk.FailsAsync(() => PartAsync(SellerActor, 1, "<script>"))).StatusCode);
        Assert.False((await PartAsync(SellerActor, 2, parts[2])).GetProperty("done").GetBoolean());
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskFiles;"));
        Assert.True((await PartAsync(SellerActor, 1, parts[1])).GetProperty("done").GetBoolean());
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.DailyTaskFiles WHERE FileID = '{key}' AND ContentType = N'video/mp4' AND Size = {bytes.Length};"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskFileParts;"));
        var saved = await central.AsFollowerAsync(() => desk.Service.FileAsync(SellerActor, null, key, false, CancellationToken.None));
        Assert.Equal(bytes, saved.Bytes);
        // إعادة آخر جزء بعد اكتمال الملف: تم، بلا نسخة ثانية.
        Assert.True((await PartAsync(SellerActor, 1, parts[1])).GetProperty("done").GetBoolean());
        await desk.ActAsync(SellerActor, task, "done", new() { ["v"] = new(List: [key.ToString()]) });
    }

    private static string Photo(byte seed) => Convert.ToBase64String([0xFF, 0xD8, 0xFF, .. Enumerable.Repeat(seed, 40)]);

    private static Task<JsonElement> DecideAsync(Desk desk, PosDeviceContext actor, bool all, JsonElement task, string action, string? note = null, Guid? employee = null, string? time = null) =>
        desk.RunAsync(service => service.ManageAsync(actor, all, task.GetProperty("id").GetGuid(), new(action, Guid.NewGuid(), task.GetProperty("version").GetInt32(), note, employee, time), CancellationToken.None));

    [Fact]
    public async Task A_required_photo_must_arrive_and_is_private_and_a_returned_attempt_is_kept()
    {
        if (await OpenAsync("TasksPhoto") is not var (central, desk)) return;
        await using var _ = central;
        TaskField photo = new("p", "photo", "صورة الواجهة", true, Min: 1, Max: 2);
        await desk.SaveAsync(For(new("Each", Employees: [Seller]), Line("تصوير المحل", photo) with { Review = "all" }, Line("تصوير الخزائن", photo)));
        var tasks = await desk.TasksAsync(SellerActor);
        var (task, second) = (tasks.Single(entry => entry.GetProperty("title").GetString() == "تصوير المحل"), tasks.Single(entry => entry.GetProperty("title").GetString() == "تصوير الخزائن"));
        var id = task.GetProperty("id").GetGuid();
        Task<JsonElement> UploadAsync(PosDeviceContext actor, Guid item, Guid key, string data) => desk.RunAsync(service => service.UploadAsync(actor, item, new(key, "p", data), CancellationToken.None));
        Dictionary<string, TaskFieldValue> With(Guid file) => new() { ["p"] = new(List: [file.ToString()]) };

        Assert.Contains("الصورة مطلوبة", (await desk.FailsAsync(() => desk.ActAsync(SellerActor, task, "done"))).Message);
        var first = Guid.NewGuid();
        // صورة لم تصل بعد: التسليم مرفوض، فلا يُحتسب إرسال ناقص.
        Assert.Equal(409, (await desk.FailsAsync(() => desk.ActAsync(SellerActor, task, "done", With(first)))).StatusCode);
        Assert.Equal(400, (await desk.FailsAsync(() => UploadAsync(SellerActor, id, first, Convert.ToBase64String("<script>alert(1)</script>"u8.ToArray())))).StatusCode);
        Assert.Equal(404, (await desk.FailsAsync(() => UploadAsync(OtherActor, id, first, Photo(1)))).StatusCode);
        await UploadAsync(SellerActor, id, first, Photo(1));
        await UploadAsync(SellerActor, id, first, Photo(1));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskFiles;"));
        await desk.ActAsync(SellerActor, task, "done", With(first));

        Task<DailyTaskService.FileContent> FileAsync(PosDeviceContext actor, bool? all) => central.AsFollowerAsync(() => desk.Service.FileAsync(actor, all, first, false, CancellationToken.None));
        Assert.Equal("image/jpeg", (await FileAsync(SellerActor, null)).Type);
        await FileAsync(ManagerActor, true);
        await Assert.ThrowsAsync<DailyTaskException>(() => FileAsync(OtherActor, null));
        await Assert.ThrowsAsync<DailyTaskException>(() => FileAsync(OtherActor, false));
        Assert.Equal(409, (await desk.FailsAsync(() => UploadAsync(SellerActor, id, Guid.NewGuid(), Photo(2)))).StatusCode);

        JsonElement Followed(JsonElement day, Guid item) => day.GetProperty("tasks").EnumerateArray().Single(entry => entry.GetProperty("id").GetGuid() == item);
        var waiting = Followed(await desk.DayAsync(ManagerActor, true), id);
        Assert.Equal("Waiting", waiting.GetProperty("review").GetString());
        Assert.Contains("السبب", (await desk.FailsAsync(() => DecideAsync(desk, ManagerActor, true, waiting, "return"))).Message);
        await DecideAsync(desk, ManagerActor, true, waiting, "return", "الصورة غير واضحة");
        var returned = (await desk.TasksAsync(SellerActor)).Single(entry => entry.GetProperty("id").GetGuid() == id);
        Assert.Equal(("Draft", "Returned", "الصورة غير واضحة"), (returned.GetProperty("status").GetString(), returned.GetProperty("review").GetString(), returned.GetProperty("reviewNote").GetString()));
        var better = Guid.NewGuid();
        await UploadAsync(SellerActor, id, better, Photo(3));
        await desk.ActAsync(SellerActor, returned, "done", With(better));
        var approved = Followed(await DecideAsync(desk, ManagerActor, true, Followed(await desk.DayAsync(ManagerActor, true), id), "approve"), id);
        Assert.Equal("Approved", approved.GetProperty("review").GetString());
        Assert.False((await desk.TasksAsync(SellerActor)).Single(entry => entry.GetProperty("id").GetGuid() == id).GetProperty("canUndo").GetBoolean());
        var events = (await desk.RunAsync(service => service.EventsAsync(ManagerActor, true, id, CancellationToken.None))).GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(["Done", "Return", "Done", "Approve"], events.Select(entry => entry.GetProperty("action").GetString()!));
        Assert.Equal(first, Assert.Single(events[0].GetProperty("files").EnumerateArray()).GetGuid());

        // الصورة نفسها لمهمة أخرى: تُقبل ويُنبَّه المراجع.
        var again = Guid.NewGuid();
        await UploadAsync(SellerActor, second.GetProperty("id").GetGuid(), again, Photo(1));
        await desk.ActAsync(SellerActor, second, "done", With(again));
        var reused = Followed(await desk.DayAsync(ManagerActor, true), second.GetProperty("id").GetGuid());
        Assert.True(reused.GetProperty("issue").GetBoolean());
        Assert.True(Assert.Single(reused.GetProperty("files").EnumerateArray()).GetProperty("repeated").GetBoolean());
    }

    [Fact]
    public async Task Exempting_postponing_and_reassigning_hold_against_the_template_and_the_supervisor_cannot_decide_his_own()
    {
        if (await OpenAsync("TasksDecide") is not var (central, desk)) return;
        await using var _ = central;
        await central.ExecuteAsync($"INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES ('{Other}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME());");
        await desk.SaveAsync(For(new("Each", Employees: [Seller]), Line("نقل"), Line("إعفاء")));
        async Task<JsonElement> FindAsync(string title) => (await desk.DayAsync(ManagerActor, true)).GetProperty("tasks").EnumerateArray().Single(entry => entry.GetProperty("title").GetString() == title);
        await desk.DayAsync(ManagerActor, true);

        await DecideAsync(desk, OtherActor, false, await FindAsync("نقل"), "reassign", "سامي في إجازة", Other);
        Assert.Equal("نقل", Assert.Single(await desk.TasksAsync(OtherActor)).GetProperty("title").GetString());
        Assert.Equal("إعفاء", Assert.Single(await desk.TasksAsync(SellerActor)).GetProperty("title").GetString());
        Assert.Equal(403, (await desk.FailsAsync(async () => await DecideAsync(desk, OtherActor, false, await FindAsync("نقل"), "exempt", "لنفسي"))).StatusCode);

        await DecideAsync(desk, ManagerActor, true, await FindAsync("إعفاء"), "exempt", "انقطاع الماء");
        Assert.Equal(409, (await desk.FailsAsync(async () => await desk.ActAsync(SellerActor, await FindAsync("إعفاء"), "done"))).StatusCode);
        await DecideAsync(desk, ManagerActor, true, await FindAsync("إعفاء"), "unexempt");
        await desk.ActAsync(SellerActor, await FindAsync("إعفاء"), "done");
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems;"));
    }

    [Fact]
    public async Task An_urgent_task_is_created_once_and_never_listed_as_a_template()
    {
        if (await OpenAsync("TasksUrgent") is not var (central, desk)) return;
        await using var _ = central;
        DailyTaskService.UrgentRequest request = new(Guid.NewGuid(), "إصلاح التسريب", EmployeeId: Seller, Photo: true);
        await desk.RunAsync(service => service.UrgentAsync(ManagerActor, true, request, CancellationToken.None));
        await desk.RunAsync(service => service.UrgentAsync(ManagerActor, true, request, CancellationToken.None));
        var task = Assert.Single(await desk.TasksAsync(SellerActor));
        Assert.Equal("photo", Assert.Single(task.GetProperty("fields").EnumerateArray()).GetProperty("kind").GetString());
        Assert.Empty((await desk.RunAsync(service => service.SetupAsync(ManagerActor, true, CancellationToken.None))).GetProperty("templates").EnumerateArray());
        // ليث مشرف الفرع الآخر وحده: لا يكلّف موظفاً من غير فروعه.
        await desk.FailsAsync(() => desk.RunAsync(service => service.UrgentAsync(OtherActor, false, request with { Key = Guid.NewGuid() }, CancellationToken.None)));
    }

    [Fact]
    public async Task Excluding_an_employee_after_the_tasks_exist_clears_what_he_did_not_start_and_including_him_brings_it_back()
    {
        if (await OpenAsync("TasksExclude") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each", Employees: [Seller, Other]), Line("تنظيف"), Line("ترتيب"), Line("جرد")));
        await desk.ActAsync(SellerActor, (await desk.TasksAsync(SellerActor))[0], "done");
        Task<JsonElement> ExcludeAsync(Guid employee, bool excluded) => desk.RunAsync(service => service.ExcludeAsync(ManagerActor, true, new(employee, excluded), CancellationToken.None));

        var setup = await ExcludeAsync(Seller, true);
        Assert.Equal(Seller, Assert.Single(setup.GetProperty("excluded").EnumerateArray()).GetGuid());
        Assert.Contains(setup.GetProperty("covered").EnumerateArray(), id => id.GetGuid() == Seller);
        Assert.Equal("Done", Assert.Single(await desk.TasksAsync(SellerActor)).GetProperty("status").GetString());
        await ExcludeAsync(Other, true);
        // لم يبدأ شيئاً: لا تظهر له البطاقة.
        var hidden = await desk.RunAsync(service => service.MineAsync(OtherActor, null, CancellationToken.None));
        Assert.False(hidden.GetProperty("enabled").GetBoolean());
        // والسجل شغّال لغيره: مشرف مستثنى يبقى يتابع.
        Assert.True(hidden.GetProperty("running").GetBoolean());

        // حفظ الإعدادات العامة لا يمس المستثنين، وإلغاء الاستثناء يعيد مهام اليوم.
        setup = await desk.RunAsync(service => service.SaveSettingsAsync(ManagerActor, true, new(true), CancellationToken.None));
        Assert.Equal(2, setup.GetProperty("excluded").GetArrayLength());
        await ExcludeAsync(Seller, false);
        Assert.Equal(3, (await desk.TasksAsync(SellerActor)).Length);
        Assert.Equal(403, (await desk.FailsAsync(() => desk.RunAsync(service => service.ExcludeAsync(OtherActor, false, new(Seller, true), CancellationToken.None)))).StatusCode);
    }

    [Fact]
    public async Task An_absent_employees_tasks_move_together_once_and_say_whose_they_were()
    {
        if (await OpenAsync("TasksAbsent") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each", Employees: [Seller]), Line("تنظيف"), Line("ترتيب"), Line("جرد")));
        await desk.ActAsync(SellerActor, (await desk.TasksAsync(SellerActor))[0], "done");
        DailyTaskService.AbsentRequest request = new(Guid.NewGuid(), Seller, Other, "مريض");
        for (var times = 0; times < 2; times++) await desk.RunAsync(service => service.AbsentAsync(ManagerActor, true, request, CancellationToken.None));
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskEvents WHERE Action = N'Reassign';"));
        Assert.Single(await desk.TasksAsync(SellerActor));
        var moved = await desk.TasksAsync(OtherActor);
        Assert.Equal(2, moved.Length);
        Assert.All(moved, task => Assert.Equal("سامي", task.GetProperty("insteadOf").GetString()));
        // ليث لا يعفي نفسه، ومشرف فرع آخر لا يصل إلى مهام غير فرعه.
        Assert.Equal(403, (await desk.FailsAsync(() => desk.RunAsync(service => service.AbsentAsync(OtherActor, false, new(Guid.NewGuid(), Other), CancellationToken.None)))).StatusCode);
        await desk.RunAsync(service => service.AbsentAsync(ManagerActor, true, new(Guid.NewGuid(), Other), CancellationToken.None));
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskItems WHERE Status = N'Exempt';"));
    }

    [Fact]
    public async Task A_shift_summary_is_returned_answered_approved_and_flags_a_later_change()
    {
        if (await OpenAsync("TasksReview") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each", Employees: [Seller]), Line("تنظيف"), Line("ترتيب")));
        await desk.ActAsync(SellerActor, (await desk.TasksAsync(SellerActor))[0], "done");
        var day = DateOnly.Parse((await desk.DayAsync(ManagerActor, true)).GetProperty("day").GetString()!);
        Task<JsonElement> ReviewAsync(string action, int version, string? note = null, PosDeviceContext? actor = null, bool all = true) =>
            desk.RunAsync(service => service.ReviewShiftAsync(actor ?? ManagerActor, all, new(Guid.NewGuid(), Seller, day, action, version, note), CancellationToken.None));

        // ما زال على رأس عمله: الملخص لا يُراجع قبل خروجه.
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.StaffAttendance (AttendanceID, BusinessID, EmployeeID, EmployeeName, BranchID, BranchName, WorkDate, InAt, InSource, CreatedByID, CreatedByName)
             VALUES (NEWID(), '{FollowerCentralDatabase.Business}', '{Seller}', N'سامي', '{FollowerCentralDatabase.Branch}', N'Shop1', '{day:yyyy-MM-dd}', DATEADD(HOUR, -2, SYSUTCDATETIME()), N'Punch', '{Seller}', N'سامي');
             """);
        Assert.Equal(409, (await desk.FailsAsync(() => ReviewAsync("approve", 0))).StatusCode);
        await central.ExecuteAsync("UPDATE dbo.StaffAttendance SET OutAt = DATEADD(MINUTE, -1, SYSUTCDATETIME());");
        Assert.Equal(Seller, Assert.Single((await desk.DayAsync(ManagerActor, true)).GetProperty("left").EnumerateArray()).GetProperty("id").GetGuid());

        await desk.FailsAsync(() => ReviewAsync("return", 0));
        Assert.Equal(403, (await desk.FailsAsync(() => ReviewAsync("approve", 0, actor: SellerActor, all: false))).StatusCode);
        Assert.Equal(404, (await desk.FailsAsync(() => ReviewAsync("approve", 0, actor: OtherActor, all: false))).StatusCode);
        await ReviewAsync("return", 0, "أكمل الترتيب");
        Assert.Equal(409, (await desk.FailsAsync(() => ReviewAsync("approve", 0))).StatusCode);

        async Task<JsonElement> MineAsync() => (await desk.RunAsync(service => service.MineAsync(SellerActor, null, CancellationToken.None))).GetProperty("shift");
        Assert.Equal("أكمل الترتيب", (await MineAsync()).GetProperty("note").GetString());
        await desk.RunAsync(service => service.AnswerShiftAsync(SellerActor, new(Guid.NewGuid(), day), CancellationToken.None));
        Assert.Equal(JsonValueKind.Null, (await MineAsync()).ValueKind);

        static JsonElement Shift(JsonElement view) => Assert.Single(view.GetProperty("shifts").EnumerateArray());
        Assert.Equal("Answered", Shift(await desk.DayAsync(ManagerActor, true)).GetProperty("state").GetString());
        Assert.False(Shift(await ReviewAsync("approve", 2)).GetProperty("changed").GetBoolean());
        await desk.ActAsync(SellerActor, (await desk.TasksAsync(SellerActor)).Single(task => task.GetProperty("status").GetString() == "Pending"), "done");
        Assert.True(Shift(await desk.DayAsync(ManagerActor, true)).GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task The_lead_is_alerted_about_overdue_and_waiting_tasks()
    {
        if (await OpenAsync("TasksAlerts") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each", Employees: [Seller]), Line("تنظيف"), Line("ترتيب") with { Review = "all" }));
        await desk.ActAsync(SellerActor, (await desk.TasksAsync(SellerActor)).Single(task => task.GetProperty("title").GetString() == "ترتيب"), "done");
        Task<JsonElement> AlertsAsync(PosDeviceContext actor, bool all) => desk.RunAsync(service => service.AlertsAsync(actor, all, CancellationToken.None));
        var alerts = await AlertsAsync(ManagerActor, true);
        Assert.Equal((1, 0), (alerts.GetProperty("waiting").GetInt32(), alerts.GetProperty("late").GetArrayLength()));
        await central.ExecuteAsync("UPDATE dbo.DailyTaskItems SET DueAt = DATEADD(MINUTE, -31, SYSUTCDATETIME()), Held = 1 WHERE Status = N'Pending';");
        Assert.Equal("سامي", Assert.Single((await AlertsAsync(ManagerActor, true)).GetProperty("late").EnumerateArray()).GetProperty("name").GetString());
        var elsewhere = await AlertsAsync(OtherActor, false);
        Assert.Equal((0, 0), (elsewhere.GetProperty("waiting").GetInt32(), elsewhere.GetProperty("late").GetArrayLength()));
        // بلا تصعيد: لا تصل المتأخرات. والبديل يُحفظ لمن هو على رأس عمله فقط.
        await desk.RunAsync(service => service.SaveSettingsAsync(ManagerActor, true, new(true, EscalateMinutes: 0, Substitutes: new() { [Seller] = Other, [Other] = Guid.NewGuid() }), CancellationToken.None));
        Assert.Equal(0, (await AlertsAsync(ManagerActor, true)).GetProperty("late").GetArrayLength());
        var saved = (await desk.RunAsync(service => service.SetupAsync(ManagerActor, true, CancellationToken.None))).GetProperty("settings");
        Assert.Equal(Other, Assert.Single(saved.GetProperty("substitutes").EnumerateObject()).Value.GetGuid());
    }

    [Fact]
    public async Task Work_done_without_a_connection_keeps_the_device_time_and_the_arrival_time()
    {
        if (await OpenAsync("TasksOffline") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each", Employees: [Seller]), Line("تنظيف")));
        var task = Assert.Single(await desk.TasksAsync(SellerActor));
        DailyTaskService.ActRequest request = new("done", Guid.NewGuid(), task.GetProperty("version").GetInt32(), AgoSeconds: 3600);
        for (var times = 0; times < 2; times++) await desk.RunAsync(service => service.ActAsync(SellerActor, task.GetProperty("id").GetGuid(), request, CancellationToken.None));
        var done = Assert.Single(await desk.TasksAsync(SellerActor));
        Assert.InRange((done.GetProperty("sentAt").GetDateTime() - done.GetProperty("finishedAt").GetDateTime()).TotalSeconds, 3590, 3610);
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.DailyTaskEvents WHERE Action = N'Done';"));
    }

    [Fact]
    public async Task The_report_counts_a_period_for_the_leads_branches_and_lists_rows_for_export()
    {
        if (await OpenAsync("TasksReport") is not var (central, desk)) return;
        await using var _ = central;
        await desk.SaveAsync(For(new("Each", Employees: [Seller, Other]), Line("تنظيف"), Line("ترتيب") with { Review = "all" }));
        var mine = await desk.TasksAsync(SellerActor);
        await desk.TasksAsync(OtherActor);
        await desk.ActAsync(SellerActor, mine.Single(task => task.GetProperty("title").GetString() == "تنظيف"), "done");
        await desk.ActAsync(SellerActor, mine.Single(task => task.GetProperty("title").GetString() == "ترتيب"), "done");
        Task<JsonElement> ReportAsync(PosDeviceContext actor, bool all, Guid? employee = null, bool detail = false, DateOnly? from = null) =>
            desk.RunAsync(service => service.ReportAsync(actor, all, from, null, null, employee, null, null, detail, CancellationToken.None));

        var report = await ReportAsync(ManagerActor, true, detail: true);
        var totals = report.GetProperty("totals");
        // ليث لم يداوم ولم يعمل شيئاً: مهامه خارج الأرقام، ويُذكر عددها، وتبقى في التصدير.
        Assert.Equal((2, 1, 1, 0, 2), (totals.GetProperty("due").GetInt32(), totals.GetProperty("done").GetInt32(), totals.GetProperty("waiting").GetInt32(), totals.GetProperty("missed").GetInt32(), report.GetProperty("away").GetInt32()));
        Assert.Equal(50m, totals.GetProperty("completion").GetDecimal());
        Assert.Equal(JsonValueKind.Null, totals.GetProperty("quality").ValueKind);
        Assert.Equal(2, report.GetProperty("rows").EnumerateArray().Count(row => row.GetProperty("away").GetBoolean()));
        Assert.Equal("سامي", Assert.Single(report.GetProperty("people").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(2, report.GetProperty("tasks").GetArrayLength());

        // بدأ ليث العمل: صارت مهامه محسوبة عليه، وهو الأقل إنجازاً فيأتي أولاً.
        await desk.ActAsync(OtherActor, (await desk.TasksAsync(OtherActor)).First(task => task.GetProperty("title").GetString() == "تنظيف"), "unable", reason: "لا ماء");
        var both = await ReportAsync(ManagerActor, true);
        Assert.Equal(["ليث", "سامي"], both.GetProperty("people").EnumerateArray().Select(person => person.GetProperty("name").GetString()));
        Assert.Equal((4, 25m, 1), (both.GetProperty("totals").GetProperty("due").GetInt32(), both.GetProperty("totals").GetProperty("completion").GetDecimal(), both.GetProperty("totals").GetProperty("unable").GetInt32()));
        Assert.Equal(JsonValueKind.Null, both.GetProperty("rows").ValueKind);
        Assert.Equal(2, (await ReportAsync(ManagerActor, true, Seller)).GetProperty("totals").GetProperty("due").GetInt32());
        // المشرف يرى فروعه فقط.
        Assert.Equal("ليث", Assert.Single((await ReportAsync(OtherActor, false)).GetProperty("people").EnumerateArray()).GetProperty("name").GetString());
        Assert.Contains("92", (await desk.FailsAsync(() => ReportAsync(ManagerActor, true, from: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-200)))).Message);
    }

    [Fact]
    public async Task A_single_device_without_a_central_keeps_the_tasks_in_its_own_database()
    {
        if (await FollowerCentralDatabase.CreateAsync("TasksAlone") is not { } login) return;
        await using var _ = login;
        const string name = "XtraPOS_Branch_Test_Tasks";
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
            await using (var connection = new SqlConnection(own.CreateBranchConnectionString()))
            {
                await connection.OpenAsync();
                await using var seed = new SqlCommand(
                    $"""
                     INSERT INTO dbo.Businesses (BusinessID, BusinessName, IsActive, CreatedAt) VALUES ('{SellerActor.BusinessId}', N'محل واحد', 1, SYSUTCDATETIME());
                     INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType, IsActive, CreatedAt) VALUES ('{SellerActor.BranchId}', '{SellerActor.BusinessId}', N'01', N'المحل', N'Retail', 1, SYSUTCDATETIME());
                     INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt) VALUES ('{Seller}', N'sami', N'SAMI', N'سامي', N'x', 1, 0, SYSUTCDATETIME());
                     INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES ('{Seller}', '{SellerActor.BranchId}', 1, SYSUTCDATETIME());
                     """, connection);
                await seed.ExecuteNonQueryAsync();
            }

            var protection = new EphemeralDataProtectionProvider();
            var endpoints = new SyncEndpointStore(own, protection, new CentralConnectionFileStore(protection, Path.GetTempPath()), new FollowerCentralFlowTests.TestHost());
            var service = new DailyTaskService(own, endpoints, NullLogger<DailyTaskService>.Instance);
            await service.SaveSettingsAsync(ManagerActor, true, new(true, "مهام المحل"), CancellationToken.None);
            await service.SaveTemplateAsync(ManagerActor, true, new(null, "يومي", For(new("Each"), Line("تنظيف"))), CancellationToken.None);
            async Task<JsonElement> MineAsync() => JsonDocument.Parse(JsonSerializer.Serialize(await service.MineAsync(SellerActor, null, CancellationToken.None), new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement.Clone();
            var mine = await MineAsync();
            Assert.Equal("مهام المحل", mine.GetProperty("title").GetString());
            var task = Assert.Single(mine.GetProperty("tasks").EnumerateArray());
            await service.ActAsync(SellerActor, task.GetProperty("id").GetGuid(), new("done", Guid.NewGuid(), task.GetProperty("version").GetInt32()), CancellationToken.None);
            Assert.Equal("Done", Assert.Single((await MineAsync()).GetProperty("tasks").EnumerateArray()).GetProperty("status").GetString());
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await login.ExecuteAsync(drop);
        }
    }
}
