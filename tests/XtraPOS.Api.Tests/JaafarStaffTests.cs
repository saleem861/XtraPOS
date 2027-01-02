using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using XtraPOS.Api.Ai;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«جعفر» للموظفين: التفعيل والرصيد والمدة، وحصر ما يقرؤه الموظف ويطلبه.</summary>
public sealed class JaafarStaffRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 27);
    private static readonly JaafarStaff Cashier = new(Guid.NewGuid(), "الأول", false, [PermissionCodes.PosSell]);

    [Theory]
    [InlineData(false, 0, 0, null, "off")]
    [InlineData(true, 0, 1, null, "waiting")]
    [InlineData(true, 0, 0, 0, "active")]
    [InlineData(true, 0, -5, -1, "expired")]
    [InlineData(true, 4.99, -5, null, "active")]
    [InlineData(true, 5, -5, null, "spent")]
    public void State_FollowsSwitchPeriodAndBalance(bool enabled, double spent, int starts, int? ends, string state)
    {
        var grant = new JaafarGrant(enabled, 5m, Today.AddDays(starts), ends is { } last ? Today.AddDays(last) : null, false);
        Assert.Equal(state, JaafarAccess.State(grant, (decimal)spent, Today));
        Assert.Equal(state == "active", JaafarAccess.Blocked(state, grant) is null);
    }

    [Fact]
    public void NoGrant_IsOff() => Assert.Equal("off", JaafarAccess.State(null, 0m, Today));

    [Theory]
    [InlineData(5, 0, true)]
    [InlineData(0.1, 0, false)]
    [InlineData(101, 0, false)]
    [InlineData(5, -1, false)]
    public void Check_LimitsTheBalanceAndPeriod(double limit, int ends, bool accepted) =>
        Assert.Equal(accepted, JaafarAccess.Check(new(true, (decimal)limit, Today, Today.AddDays(ends), false), 100m) is null);

    [Fact]
    public void Tools_FollowPermissions_AndNeverIncludeFreeQueries()
    {
        string[] Names(JaafarStaff staff) => JaafarStaffTools.For(staff).Select(tool => tool.Name).ToArray();
        Assert.Equal(["item_info", "branch_sales", "my_attendance", "my_tasks"], Names(Cashier));
        Assert.Equal(["item_info", "branch_sales", "my_attendance", "my_tasks", "propose_quantity", "propose_price"], Names(Cashier with { CanCommand = true }));
        var lead = Names(new(Guid.NewGuid(), "الأول", true, [PermissionCodes.PosSell, PermissionCodes.ItemsView, PermissionCodes.CustomersView, PermissionCodes.CreditView, "Transfers.Manage", PermissionCodes.SalesViewProfit]));
        Assert.Contains("propose_credit_limit", lead);
        Assert.DoesNotContain("staff_tasks", lead);
        Assert.Contains("staff_tasks", Names(Cashier with { Lead = false }));
        foreach (var hidden in new[] { "run_select", "describe_table", "sales_totals", "item_stock", "propose_reverse", "propose_task" }) Assert.DoesNotContain(hidden, lead);
    }

    [Fact]
    public void Prompts_ReadBeforeAnswering_AndSayWhatIsHidden()
    {
        var caller = new AiCaller(Guid.NewGuid(), "طارق", Guid.NewGuid());
        var staff = JaafarService.StaffPrompt(caller, Cashier, []);
        Assert.Contains("اقرأ بالأداة قبل كل جواب", staff);
        Assert.Contains("قل إنك لا تراه", staff);
        Assert.DoesNotContain("staff_tasks", staff);
        Assert.Contains("staff_tasks", JaafarService.StaffPrompt(caller, Cashier with { Lead = false }, []));
        Assert.Contains("اقرأ بالأداة قبل كل جواب", JaafarService.SystemPrompt(caller, []));
    }

    [Fact]
    public void FullData_ReadsLikeTheManager_ButOrdersStayLimited()
    {
        var full = Cashier with { CanCommand = true, FullData = true };
        Assert.Equal(["item_info", "item_stock", "sales_totals", "staff_hours", "purchase_plan", "briefing", "staff_tasks", "describe_table", "run_select", "propose_quantity", "propose_price"], JaafarStaffTools.For(full).Select(tool => tool.Name));
        Assert.DoesNotContain(JaafarStaffTools.For(full with { CanCommand = false }), tool => tool.Name.StartsWith(JaafarTools.Prefix, StringComparison.Ordinal));
        var caller = new AiCaller(Guid.NewGuid(), "طارق", Guid.NewGuid());
        var prompt = JaafarService.StaffPrompt(caller, full, []);
        Assert.Contains(caller.BusinessId.ToString(), prompt);
        Assert.Contains("ولا تحله إلى المدير", prompt);
        Assert.DoesNotContain("ويسأل المدير", prompt);
        Assert.Contains("ويسأل المدير", JaafarService.StaffPrompt(caller, Cashier, []));
    }

    [Fact]
    public void Hours_AreSummedHere_AndOpenShiftsAreNamed()
    {
        var employee = Guid.NewGuid();
        AttendancePeriod Shift(int day, string from, string? to) => AttendanceRules.Evaluate(
            new() { Id = Guid.NewGuid(), EmployeeId = employee, EmployeeName = "محمد", BranchName = "الأول", WorkDate = new(2026, 12, day), InAt = At(day, from), OutAt = to is null ? null : At(day, to) },
            At(31, "12:00"), new(2026, 12, 31), true);
        static DateTime At(int day, string time) => new DateOnly(2026, 12, day).ToDateTime(TimeOnly.Parse(time), DateTimeKind.Utc);

        var days = JaafarHours.Days([Shift(24, "06:36", "20:07"), Shift(23, "06:30", "15:00"), Shift(30, "06:00", null)], new([], []), At(31, "12:00"));
        var daily = JaafarHours.Text(new(2026, 12, 23), new(2026, 12, 31), true, days, TimeZoneInfo.Utc);
        Assert.Contains("2026-12-23|06:30 إلى 15:00 الأول|8:30|8.50|", daily);
        Assert.Contains("2026-12-30|06:00 إلى ؟ الأول|||بلا خروج، غير محسوب", daily);
        Assert.Contains("المجموع (2 يوم)||22:01|22.02|أيام فيها دوام غير محسوب: 1", daily);
        Assert.EndsWith("محمد|2|22:01|22.02|1", JaafarHours.Text(new(2026, 12, 23), new(2026, 12, 31), false, days, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Orders_StayInTheBranch()
    {
        var other = Guid.NewGuid();
        Cashier.CheckOrder(new(JaafarKinds.Quantity) { BranchId = Cashier.BranchId });
        Cashier.CheckOrder(new(JaafarKinds.Transfer) { BranchId = other, ToBranchId = Cashier.BranchId });
        Assert.Throws<AiAssistantException>(() => Cashier.CheckOrder(new(JaafarKinds.Quantity) { BranchId = other }));
        Assert.Throws<AiAssistantException>(() => Cashier.CheckOrder(new(JaafarKinds.Transfer) { BranchId = other, ToBranchId = Guid.NewGuid() }));
    }
}

/// <summary>على قاعدة مركز حقيقية (تُتخطى بلا SQL Server).</summary>
public sealed class JaafarStaffStoreTests
{
    private static readonly Guid Item = Guid.Parse("60000000-0000-4000-8000-0000000000b1");
    private static readonly Guid Employee = Guid.Parse("50000000-0000-4000-8000-0000000000b1");
    private static readonly AiCaller Manager = new(FollowerCentralDatabase.User, "المدير", FollowerCentralDatabase.Business);
    private static readonly AiCaller Staff = new(Employee, "أحمد", FollowerCentralDatabase.Business);
    private static readonly JaafarStaff Cashier = new(FollowerCentralDatabase.Branch, "Shop1", true, [PermissionCodes.PosSell, PermissionCodes.ItemsView, "Transfers.Manage"]);
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task Grant_IsSavedForStaffOnly_AndSpendingIsTheirs()
    {
        await using var database = await OpenAsync("JaafarGrant");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var today = JaafarAccess.Today();

        var before = Assert.Single(await JaafarAccess.ListAsync(central, Manager.BusinessId, None));
        Assert.Equal((Employee, "off", "Shop1", (decimal?)null), (before.UserId, before.State, before.Branches, before.LimitUsd));
        Assert.Null(await JaafarAccess.ReadAsync(central, Staff, None));

        var grant = new JaafarGrant(true, 5m, today, today.AddDays(30), true, true);
        Assert.False(await JaafarAccess.SaveAsync(central, Manager, Manager.UserId, grant, None));
        Assert.True(await JaafarAccess.SaveAsync(central, Manager, Employee, grant with { LimitUsd = 3m, EndsOn = null }, None));
        Assert.True(await JaafarAccess.SaveAsync(central, Manager, Employee, grant, None));
        Assert.Equal(grant, await JaafarAccess.ReadAsync(central, Staff, None));

        await AiAssistantEndpoints.LogAsync(central, Staff, "Jaafar", null, null, null, null, new AiUsage(1, 1, 5.25m), None);
        await AiAssistantEndpoints.LogAsync(central, Staff, "AskOriginal", null, null, null, null, new AiUsage(1, 1, 2m), None);
        await AiAssistantEndpoints.LogAsync(central, Manager, "Jaafar", null, null, null, null, new AiUsage(1, 1, 7m), None);
        Assert.Equal(5.25m, await JaafarAccess.SpentAsync(central, Staff, None));
        var after = Assert.Single(await JaafarAccess.ListAsync(central, Manager.BusinessId, None));
        Assert.Equal(("spent", 5.25m, true), (after.State, after.SpentUsd, after.CanCommand));
        Assert.Equal(14.25m, (await JaafarStore.SpendingAsync(central, Manager.BusinessId, None)).SpentUsd);
    }

    [Fact]
    public async Task Hours_CoverEveryBranch()
    {
        await using var database = await OpenAsync("JaafarHours");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.StaffAttendance (AttendanceID, BusinessID, EmployeeID, EmployeeName, BranchID, BranchName, WorkDate, InAt, OutAt, InSource, Voided, CreatedByID, CreatedByName)
            VALUES (NEWID(), @business, NEWID(), N'محمد حسين', NEWID(), N'الثاني', '2026-12-28', '2026-12-28T06:30:00', '2026-12-28T15:00:00', N'Punch', 0, NEWID(), N'Test'),
                   (NEWID(), @business, NEWID(), N'محمد حسين', NEWID(), N'الثاني', '2026-12-28', '2026-12-28T05:00:00', '2026-12-28T06:00:00', N'Punch', 1, NEWID(), N'Test');
            """, central))
        {
            insert.Parameters.AddWithValue("@business", Staff.BusinessId);
            await insert.ExecuteNonQueryAsync();
        }

        var hours = await JaafarHours.RunAsync(central, Staff, Fields(new { from = "2026-12-28", to = "2026-12-28", employee = "حسين" }), None);
        Assert.Contains("2026-12-28|08:30 إلى 17:00 الثاني|8:30|8.50|", hours);
        Assert.EndsWith("المجموع (1 يوم)||8:30|8.50|", hours);
        Assert.Contains("لا دوام مسجل", await JaafarHours.RunAsync(central, Staff, Fields(new { from = "2026-12-28", to = "2026-12-28", employee = "سمير" }), None));
    }

    [Fact]
    public async Task Tools_ReadOnlyTheirBranch_AndThemselves()
    {
        await using var database = await OpenAsync("JaafarStaffTools");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var today = JaafarAccess.Today().ToString("yyyy-MM-dd");
        Task<string> Run(string tool, object input) => JaafarStaffTools.RunAsync(central, Staff, Cashier, tool, Fields(input), None);

        Assert.Equal("ItemNumber|ItemName|Price|Quantity\n1300|معسل كيلو|180|10", await Run("item_info", new { item = "1300" }));
        Assert.Contains("1300|معسل كيلو|180|10", await Run("item_info", new { item = "معسل" }));

        // فرعه باع 2 بـ360، والفرع الآخر 5 بـ900.
        Assert.EndsWith("المجموع|1|360", await Run("branch_sales", new { from = today, to = today, by = "total" }));
        Assert.Contains($"{today}|1|360", await Run("branch_sales", new { from = today, to = today, by = "day" }));
        Assert.Equal("Item|Invoices|Quantity|Sales\nمعسل كيلو (1300)|1|2|360", await Run("branch_sales", new { from = today, to = today, by = "item", item = "معسل" }));
        Assert.Equal("Employee|Invoices|Sales\nأحمد|1|360", await Run("branch_sales", new { from = today, to = today, by = "employee" }));
        Assert.Contains("(لا شيء)", await Run("branch_transfers", new { from = today, to = today }));
        await Assert.ThrowsAsync<AiAssistantException>(() => Run("branch_sales", new { from = "2020-01-01", to = today, by = "total" }));
        await Assert.ThrowsAsync<AiAssistantException>(() => Run("run_select", new { sql = "SELECT 1" }));

        await database.ExecuteAsync(
            $"""
             INSERT INTO dbo.StaffAttendance (AttendanceID, BusinessID, EmployeeID, EmployeeName, BranchID, BranchName, WorkDate, InAt, InSource, CreatedByID, CreatedByName)
             VALUES (NEWID(), '{Staff.BusinessId}', '{Employee}', N'أحمد', '{FollowerCentralDatabase.Branch}', N'Shop1', '{today}', SYSUTCDATETIME(), N'Phone', '{Employee}', N'أحمد'),
                    (NEWID(), '{Staff.BusinessId}', '{Manager.UserId}', N'زميله', '{FollowerCentralDatabase.Branch}', N'Shop1', '{today}', SYSUTCDATETIME(), N'Phone', '{Employee}', N'أحمد');
             """);
        Assert.Equal(2, (await Run("my_attendance", new { from = today, to = today })).Split('\n').Length);
        Assert.Contains("مهام زملائه، إن وُجدت، لا تظهر هنا", await Run("my_tasks", new { day = today }));
    }

    [Fact]
    public async Task Supervisor_ReadsTasksOfTheBranchesTheyFollow_AndNoOther()
    {
        await using var database = await OpenAsync("JaafarStaffTasks");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var today = JaafarAccess.Today().ToString("yyyy-MM-dd");
        Task<string> Run(JaafarStaff staff, object input) => JaafarStaffTools.RunAsync(central, Staff, staff, "staff_tasks", Fields(input), None);
        await database.ExecuteAsync(
            $"""
             DECLARE @template uniqueidentifier = NEWID(), @version uniqueidentifier = NEWID();
             INSERT INTO dbo.DailyTaskTemplates (TemplateID, BusinessID, TemplateName, LastVersion, CreatedByID, CreatedByName) VALUES (@template, '{Staff.BusinessId}', N'يومي', 1, '{Employee}', N'أحمد');
             INSERT INTO dbo.DailyTaskVersions (VersionID, TemplateID, VersionNumber, EffectiveFrom, Definition, CreatedByID, CreatedByName) VALUES (@version, @template, 1, '{today}', N'-', '{Employee}', N'أحمد');
             INSERT INTO dbo.DailyTaskItems (ItemID, BusinessID, WorkDate, TemplateID, VersionID, TaskKey, Slot, OwnerID, EmployeeID, EmployeeName, BranchID, BranchName, Title, Priority, Weight, SortOrder, DueKind, GraceMinutes, Status)
             SELECT NEWID(), '{Staff.BusinessId}', '{today}', @template, @version, NEWID(), 0, task.who, task.who, task.name, task.branch, task.place, task.title, 1, 1, task.sort, N'Day', 0, task.state
             FROM (VALUES ('{Manager.UserId}', N'زميله', '{FollowerCentralDatabase.Branch}', N'Shop1', N'فتح المحل', 1, N'Done'),
                          ('{Manager.UserId}', N'زميله', '{FollowerCentralDatabase.Branch}', N'Shop1', N'ترتيب الرفوف', 2, N'Pending'),
                          ('{Manager.UserId}', N'زميله', '{FollowerCentralDatabase.Branch}', N'Shop1', N'ملغاة', 3, N'Void'),
                          ('{Manager.UserId}', N'بعيد', '{FollowerCentralDatabase.OtherBranch}', N'Shop2', N'جرد', 1, N'Pending')) AS task (who, name, branch, place, title, sort, state);
             """);

        // جهازه على فرع آخر: النطاق فروعه المفعّلة لا فرع الجهاز.
        var supervisor = Cashier with { BranchId = Guid.NewGuid(), Lead = false };
        Assert.Equal("Branch|Employee|Attended|Tasks|Done|DoneLate|Unable|NotDone\nShop1|زميله|لا|2|1|0|0|1", await Run(supervisor, new { day = today }));
        var one = await Run(supervisor, new { day = today, employee = "زميله", branch = "Shop1" });
        Assert.Contains("فتح المحل|Done", one);
        Assert.Contains("ترتيب الرفوف|Pending", one);
        Assert.DoesNotContain("ملغاة", one);
        Assert.StartsWith("لا مهام مسجلة", await Run(supervisor, new { day = today, branch = "Shop2" }));
        Assert.Contains("Shop2|بعيد", await Run(Cashier with { Lead = true }, new { day = today }));
        await Assert.ThrowsAsync<AiAssistantException>(() => Run(Cashier, new { day = today }));
    }

    [Fact]
    public async Task Request_WaitsForTheManager_WhoExecutesIt()
    {
        await using var database = await OpenAsync("JaafarRequest");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var conversation = await JaafarStore.CreateConversationAsync(central, Staff, "طلب", None);
        async Task<Guid> AskAsync(decimal quantity)
        {
            var ids = new List<Guid>();
            await JaafarTools.ProposeAsync(central, Staff, conversation, "propose_quantity", Fields(new { item = "1300", branch = "Shop1", quantity }), ids.Add, None, Cashier);
            var message = await JaafarStore.AddMessageAsync(central, conversation, "jaafar", "وصل الطلب للمدير.", None);
            await JaafarCommands.AttachAsync(central, Staff, ids, message, None);
            return ids[0];
        }

        await Assert.ThrowsAsync<AiAssistantException>(() => JaafarTools.ProposeAsync(central, Staff, conversation, "propose_quantity", Fields(new { item = "1300", branch = "Shop2", quantity = 3 }), _ => { }, None, Cashier));
        var id = await AskAsync(12m);
        Assert.Equal(1, await JaafarCommands.WaitingAsync(central, Manager.BusinessId, None));
        Assert.Equal("أحمد", Assert.Single(await JaafarCommands.ManagerLogAsync(central, Manager, None)).RequestedBy);
        // من ليس مديراً ولا صاحبها لا يجدها.
        Assert.Null(await JaafarCommands.FindAsync(central, Manager, id, None));

        var stored = (await JaafarCommands.FindForManagerAsync(central, Manager, id, None))!;
        var services = new ServiceCollection().AddLogging().AddSingleton(database.Connections).AddSingleton(FollowerCentralFlowTests.Endpoints(database))
            .AddSingleton<StockPostingService>().AddSingleton<InventoryFinalizeSignal>().AddSingleton<InventoryCountService>().AddSingleton<InventoryReviewService>().BuildServiceProvider();
        var hand = new JaafarHand(services, FollowerCentralDatabase.Actor, new CatalogCaller(Manager.UserId, FollowerCentralDatabase.Branch, true, true, true, true));
        var decision = await database.AsFollowerAsync(() => JaafarExecutor.ConfirmAsync(hand, central, Manager, stored, None));
        Assert.True(decision.Ok, decision.Message);
        Assert.Equal(12, await database.CountAsync($"SELECT CAST(OnHandQuantity AS int) FROM dbo.BranchStockSnapshots WHERE BranchID = '{FollowerCentralDatabase.Branch}' AND ItemID = '{Item}';"));
        // الموظف يرى أن طلبه نُفّذ، والسجل باسم المدير ومعه من طلب.
        Assert.Equal("Done", Assert.Single(await JaafarCommands.OfConversationAsync(central, Staff, conversation, None)).Status);
        Assert.Equal(1, await database.CountAsync($"SELECT COUNT(*) FROM dbo.AiActivityLog WHERE Kind = N'Command' AND UserID = '{Manager.UserId}' AND Detail LIKE N'%طلب أحمد%';"));

        await AskAsync(20m);
        Assert.Equal("Pending", (await JaafarCommands.ManagerLogAsync(central, Manager, None))[0].Status);
        await JaafarStore.DeleteConversationAsync(central, Staff, conversation, None);
        Assert.Equal(0, await JaafarCommands.WaitingAsync(central, Manager.BusinessId, None));
    }

    private static Dictionary<string, JsonElement> Fields(object input) =>
        JsonSerializer.SerializeToElement(input).EnumerateObject().ToDictionary(field => field.Name, field => field.Value);

    private static async Task<FollowerCentralDatabase?> OpenAsync(string suffix)
    {
        var database = await FollowerCentralDatabase.CreateAsync(suffix);
        if (database is null) return null;
        await database.ExecuteAsync(
            $"""
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
             VALUES ('{Employee}', N'ahmad', N'AHMAD', N'أحمد', N'x', 1, 0, SYSUTCDATETIME());
             INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES ('{Employee}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME());
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES ('{Item}', N'1300', N'معسل كيلو', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt)
             SELECT NEWID(), '{Item}', PriceTypeID, NULL, 180, 1, SYSUTCDATETIME(), SYSUTCDATETIME() FROM dbo.PriceTypes WHERE PriceCode = N'Price0';
             INSERT INTO dbo.BranchStockSnapshots (BranchID, ItemID, ItemNumber, OnHandQuantity, IsQuantityInitialized, BalanceUpdatedAt)
             VALUES ('{FollowerCentralDatabase.Branch}', '{Item}', N'1300', 10, 1, SYSUTCDATETIME()), ('{FollowerCentralDatabase.OtherBranch}', '{Item}', N'1300', 77, 1, SYSUTCDATETIME());
             INSERT INTO dbo.BranchStockBalances (BranchID, ItemID, OnHandQuantity, IsQuantityInitialized, UnitCost) VALUES ('{FollowerCentralDatabase.Branch}', '{Item}', 10, 1, 20);
             DECLARE @here uniqueidentifier = NEWID(), @there uniqueidentifier = NEWID(), @station uniqueidentifier = (SELECT TOP (1) StationID FROM dbo.POSStations), @device uniqueidentifier = (SELECT TOP (1) DeviceID FROM dbo.Devices);
             INSERT INTO dbo.Sales (SaleID, BusinessID, BranchID, POSStationID, DeviceID, CartID, CashierUserID, SaleNumber, Status, Subtotal, Total, CompletedAt)
             VALUES (@here, '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.Branch}', @station, @device, NEWID(), '{Employee}', 1, N'Completed', 360, 360, SYSUTCDATETIME()),
                    (@there, '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.OtherBranch}', @station, @device, NEWID(), '{Employee}', 2, N'Completed', 900, 900, SYSUTCDATETIME());
             INSERT INTO dbo.SaleItems (SaleItemID, SaleID, LineNumber, PricingMode, ItemID, ItemNumberSnapshot, ItemNameSnapshot, Quantity, UnitPrice, ResolvedUnitPrice, LineTotal, PriceSource, ResolvedPriceSource, PricingResolvedAt, StockOwnerItemID, StockOwnerItemNumberSnapshot, StockOwnerConversionFactor, StockOwnerQuantity, CreatedAt)
             VALUES (NEWID(), @here, 1, N'Fixed', '{Item}', N'1300', N'معسل كيلو', 2, 180, 180, 360, N'Test', N'Test', SYSUTCDATETIME(), '{Item}', N'1300', 1, 2, SYSUTCDATETIME()), (NEWID(), @there, 1, N'Fixed', '{Item}', N'1300', N'معسل كيلو', 5, 180, 180, 900, N'Test', N'Test', SYSUTCDATETIME(), '{Item}', N'1300', 1, 5, SYSUTCDATETIME());
             """);
        return database;
    }
}
