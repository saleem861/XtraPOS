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
