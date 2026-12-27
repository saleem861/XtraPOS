using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using XtraPOS.Api.Ai;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Credit;
using XtraPOS.Api.Customers;
using XtraPOS.Api.DailyTasks;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Sync;
using XtraPOS.Api.Transfers;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>أوامر «جعفر» الستة من الاقتراح إلى التنفيذ والتراجع، عبر خدمات الشاشات الحقيقية على قاعدة مركز (تُتخطى بلا SQL Server).</summary>
public sealed class JaafarCommandTests
{
    private static readonly Guid Item = Guid.Parse("60000000-0000-4000-8000-0000000000a1");
    private static readonly Guid Box = Guid.Parse("60000000-0000-4000-8000-0000000000a2");
    private static readonly Guid Customer = Guid.Parse("70000000-0000-4000-8000-0000000000a1");
    private static readonly AiCaller Caller = new(FollowerCentralDatabase.User, "المدير", FollowerCentralDatabase.Business);
    private const string Branch = "الأول";
    private const string Other = "الثاني";

    [Theory]
    [InlineData(JaafarKinds.Price, true)]
    [InlineData(JaafarKinds.SpecialPrice, true)]
    [InlineData(JaafarKinds.CreditLimit, true)]
    [InlineData(JaafarKinds.Reverse, true)]
    [InlineData(JaafarKinds.Quantity, false)]
    [InlineData(JaafarKinds.Transfer, false)]
    [InlineData(JaafarKinds.Task, false)]
    public void MoneyNeedsProof(string kind, bool needed) => Assert.Equal(needed, JaafarKinds.NeedsProof(kind));

    [Fact]
    public void Proof_StopsAfterFiveWrongPasswords()
    {
        var user = Guid.NewGuid();
        for (var attempt = 0; attempt < 4; attempt++) JaafarProof.Failed(user);
        Assert.False(JaafarProof.Blocked(user));
        JaafarProof.Failed(user);
        Assert.True(JaafarProof.Blocked(user));
        Assert.False(JaafarProof.Blocked(Guid.NewGuid()));
    }

    [Fact]
    public async Task Quantity_NeedsApproval_StopsWhenStockMoved_AndUndoKeepsLaterSales()
    {
        await using var desk = await Desk.OpenAsync("JaafarQty");
        if (desk is null) return;
        var card = await desk.ProposeAsync("propose_quantity", new { item = "1300", branch = Branch, quantity = 12 });
        Assert.Equal(("Pending", false, "10", "12"), (card.Status, card.NeedsProof, card.Rows[0].Before, card.Rows[0].After));
        Assert.Equal(10m, await desk.StockAsync());

        // بيعت قطعة قبل الموافقة: لا تنفيذ، والبطاقة بالرقم الجديد.
        await desk.Central.ExecuteAsync($"UPDATE dbo.BranchStockSnapshots SET OnHandQuantity = 9 WHERE ItemID = '{Item}'; UPDATE dbo.BranchStockBalances SET OnHandQuantity = 9 WHERE ItemID = '{Item}';");
        var (stopped, revised) = await desk.ConfirmAsync(card.Id);
        Assert.Equal((false, true, "Pending", "9"), (stopped.Ok, stopped.Changed, revised.Status, revised.Rows[0].Before));
        Assert.Equal(9m, await desk.StockAsync());

        var (done, after) = await desk.ConfirmAsync(card.Id);
        Assert.True(done.Ok, done.Message);
        Assert.Equal(("Done", true), (after.Status, after.CanUndo));
        Assert.Equal(12m, await desk.StockAsync());
        Assert.False((await desk.ConfirmAsync(card.Id)).Decision.Ok);

        // بيع 2 بعد التصحيح: التراجع يعكس فرق التصحيح (3) فقط.
        await desk.Central.ExecuteAsync($"UPDATE dbo.BranchStockSnapshots SET OnHandQuantity = 10 WHERE ItemID = '{Item}'; UPDATE dbo.BranchStockBalances SET OnHandQuantity = 10 WHERE ItemID = '{Item}';");
        var (undone, last) = await desk.UndoAsync(card.Id);
        Assert.True(undone.Ok, undone.Message);
        Assert.Equal(("Undone", false), (last.Status, last.CanUndo));
        Assert.Equal(7m, await desk.StockAsync());
        Assert.Equal(2, await desk.Central.CountAsync("SELECT COUNT(*) FROM dbo.AiActivityLog WHERE Kind LIKE N'Command%';"));

        // فرع غير فرع الجهاز، ولم يُعدّ فيه الصنف من قبل: يُنفَّذ بلا زر تراجع.
        var other = await desk.ProposeAsync("propose_quantity", new { item = "1300", branch = Other, quantity = 4 });
        Assert.Equal("غير معروفة", other.Rows[0].Before);
        var (first, card2) = await desk.ConfirmAsync(other.Id);
        Assert.True(first.Ok, first.Message);
        Assert.False(card2.CanUndo);
        Assert.Equal(4, await desk.Central.CountAsync($"SELECT CAST(OnHandQuantity AS int) FROM dbo.BranchStockSnapshots WHERE BranchID = '{FollowerCentralDatabase.OtherBranch}' AND ItemID = '{Item}';"));
    }

    [Fact]
    public async Task Price_ChangesForAllBranches_AndUndoRefusesALaterChange()
    {
        await using var desk = await Desk.OpenAsync("JaafarPrice");
        if (desk is null) return;
        var card = await desk.ProposeAsync("propose_price", new { item = "معسل كيلو", price = 200 });
        Assert.Equal(("180 ₪", "200 ₪", true), (card.Rows[0].Before, card.Rows[0].After, card.NeedsProof));
        // بطاقة أحدث للصنف نفسه تلغي التي قبلها.
        var newer = await desk.ProposeAsync("propose_price", new { item = "معسل كيلو", price = 190 });
        Assert.False((await desk.ConfirmAsync(card.Id)).Decision.Ok);
        await desk.DoAsync(newer.Id);
        Assert.Equal(190m, await desk.PriceAsync());
        Assert.Equal(1, await desk.Central.CountAsync("SELECT COUNT(*) FROM dbo.SyncChangeLog WHERE EntityType = N'ItemPrices';"));

        await desk.Central.ExecuteAsync($"UPDATE dbo.ItemPrices SET Price = 195 WHERE ItemID = '{Item}';");
        Assert.False((await desk.UndoAsync(newer.Id)).Decision.Ok);
        await desk.Central.ExecuteAsync($"UPDATE dbo.ItemPrices SET Price = 190 WHERE ItemID = '{Item}';");
        Assert.True((await desk.UndoAsync(newer.Id)).Decision.Ok);
        Assert.Equal(180m, await desk.PriceAsync());
    }

    [Fact]
    public async Task Transfer_IsADraftOnly_AndUndoDeletesIt()
    {
        await using var desk = await Desk.OpenAsync("JaafarMove");
        if (desk is null) return;
        var card = await desk.ProposeAsync("propose_transfer", new { from = Branch, to = Other, lines = new[] { new { item = "1300", quantity = 3 }, new { item = "1360", quantity = 2 } } });
        Assert.Equal(2, card.Rows.Count);
        await desk.DoAsync(card.Id);
        Assert.Equal(1, await desk.Central.CountAsync($"SELECT COUNT(*) FROM dbo.StockTransfers WHERE TransferID = '{card.Id}' AND Status = N'Draft';"));
        Assert.Equal(10m, await desk.StockAsync());
        var (undone, _) = await desk.UndoAsync(card.Id);
        Assert.True(undone.Ok, undone.Message);
        Assert.Equal(0, await desk.Central.CountAsync($"SELECT COUNT(*) FROM dbo.StockTransferLines WHERE TransferID = '{card.Id}';"));
    }

    [Fact]
    public async Task CustomerPriceAndLimit_AreSaved_AndGoBack()
    {
        await using var desk = await Desk.OpenAsync("JaafarCust");
        if (desk is null) return;
        const string active = "SELECT COUNT(*) FROM dbo.CustomerItemSpecialPrices WHERE IsActive = 1 AND SpecialPrice = {0};";
        var first = await desk.ProposeAsync("propose_special_price", new { customer = "ابو احمد", item = "1300", unit_price = 170 });
        await desk.DoAsync(first.Id);
        Assert.Equal(1, await desk.Central.CountAsync(string.Format(active, 170)));
        var second = await desk.ProposeAsync("propose_special_price", new { customer = "أبو أحمد", item = "1300", unit_price = 165, min_quantity = 2 });
        await desk.DoAsync(second.Id);
        Assert.Equal(1, await desk.Central.CountAsync(string.Format(active, 165)));
        var undoSecond = await desk.UndoAsync(second.Id);
        Assert.True(undoSecond.Decision.Ok, undoSecond.Decision.Message);
        Assert.Equal(1, await desk.Central.CountAsync(string.Format(active, 170)));
        var undoFirst = await desk.UndoAsync(first.Id);
        Assert.True(undoFirst.Decision.Ok, undoFirst.Decision.Message);
        Assert.Equal(0, await desk.Central.CountAsync("SELECT COUNT(*) FROM dbo.CustomerItemSpecialPrices WHERE IsActive = 1;"));
        // السعر الموقوف يُعاد استعماله ولا يُكرَّر.
        await desk.DoAsync((await desk.ProposeAsync("propose_special_price", new { customer = "أبو أحمد", item = "1300", unit_price = 160 })).Id);
        Assert.Equal(1, await desk.Central.CountAsync("SELECT COUNT(*) FROM dbo.CustomerItemSpecialPrices;"));

        const string limit = "SELECT CAST(CreditLimit AS int) FROM dbo.CustomerCreditPolicies WHERE CreditEnabled = {0};";
        var credit = await desk.ProposeAsync("propose_credit_limit", new { customer = "أبو أحمد", limit = 500 });
        await desk.DoAsync(credit.Id);
        Assert.Equal(500, await desk.Central.CountAsync(string.Format(limit, 1)));
        var undoCredit = await desk.UndoAsync(credit.Id);
        Assert.True(undoCredit.Decision.Ok, undoCredit.Decision.Message);
        Assert.Equal(0, await desk.Central.CountAsync(string.Format(limit, 0)));
    }

    [Fact]
    public async Task Expense_IsReversedOnce_WithoutUndo()
    {
        await using var desk = await Desk.OpenAsync("JaafarExp");
        if (desk is null) return;
        var expense = Guid.NewGuid();
        await desk.Central.ExecuteAsync(
            $"""
             DECLARE @session uniqueidentifier = NEWID();
             INSERT INTO dbo.POSCashSessions (CashSessionID, BusinessID, BranchID, POSStationID, DeviceID, OpenedByUserID, OpenedAt, OpeningCashAmount, Status)
             VALUES (@session, '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.Branch}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.User}', SYSUTCDATETIME(), 0, N'Open');
             INSERT INTO dbo.CashExpenses (ExpenseID, BusinessID, BranchID, POSStationID, DeviceID, UserID, UserName, CashSessionID, DestinationID, DestinationName, Amount, SpentAt)
             VALUES ('{expense}', '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.Branch}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.User}', N'سليم', @session,
                     (SELECT TOP (1) DestinationID FROM dbo.CashExpenseDestinations ), N'منظفات', 20, SYSUTCDATETIME());
             """);
        var card = await desk.ProposeAsync("propose_reverse", new { type = "expense", id = expense, reason = "مكررة" });
        Assert.Contains("منظفات", card.Title);
        await desk.DoAsync(card.Id);
        Assert.Equal(0, await desk.Central.CountAsync("SELECT CAST(SUM(Amount) AS int) FROM dbo.CashExpenses;"));
        Assert.False((await desk.UndoAsync(card.Id)).Decision.Ok);
        var again = await Assert.ThrowsAsync<AiAssistantException>(() => desk.ProposeAsync("propose_reverse", new { type = "expense", id = expense }));
        Assert.Contains("معكوسة", again.Message);
    }

    [Fact]
    public async Task Task_ReachesTheEmployee_AndUndoExempts()
    {
        await using var desk = await Desk.OpenAsync("JaafarTask");
        if (desk is null) return;
        await desk.Central.AsFollowerAsync(() => desk.Hand.Service<DailyTaskService>().SaveSettingsAsync(FollowerCentralDatabase.Actor, true, new(true), CancellationToken.None));
        var card = await desk.ProposeAsync("propose_task", new { employee = "تابع", title = "رتّب المخزن" });
        await desk.DoAsync(card.Id);
        Assert.Equal(1, await desk.Central.CountAsync($"SELECT COUNT(*) FROM dbo.DailyTaskItems WHERE TemplateID = '{card.Id}';"));
        var (undone, _) = await desk.UndoAsync(card.Id);
        Assert.True(undone.Ok, undone.Message);
        Assert.Equal(1, await desk.Central.CountAsync($"SELECT COUNT(*) FROM dbo.DailyTaskItems WHERE TemplateID = '{card.Id}' AND Status = N'Exempt';"));
    }

    [Fact]
    public async Task Ambiguous_Unseen_Expired_AndForeignCards_AreNotExecuted()
    {
        await using var desk = await Desk.OpenAsync("JaafarSafe");
        if (desk is null) return;
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => desk.ProposeAsync("propose_price", new { item = "معسل", price = 5 }));
        Assert.Contains("أكثر من صنف", error.Message);
        Assert.Contains("1360", error.Message);

        await using var central = await desk.Central.OpenAsync();
        var none = CancellationToken.None;
        // انقطع الجواب قبل حفظه: بطاقته لا تُرى ولا تُنفَّذ.
        var hidden = await desk.ProposeAsync("propose_quantity", new { item = "1300", branch = Branch, quantity = 5 }, attach: false);
        Assert.Null(hidden);
        Assert.Empty(await JaafarCommands.LogAsync(central, Caller, none));

        var card = await desk.ProposeAsync("propose_quantity", new { item = "1300", branch = Branch, quantity = 6 });
        Assert.Null(await JaafarCommands.FindAsync(central, Caller with { UserId = Guid.NewGuid() }, card.Id, none));
        await desk.Central.ExecuteAsync("UPDATE dbo.AiCommands SET CreatedAt = DATEADD(HOUR, -25, SYSUTCDATETIME());");
        var (decision, expired) = await desk.ConfirmAsync(card.Id);
        Assert.Equal((false, "Expired"), (decision.Ok, expired.Status));
        Assert.Equal(10m, await desk.StockAsync());
        Assert.Contains("انتهت دون موافقة", JaafarCommands.HistoryNote([expired]));

        // حذف المحادثة لا يحذف السجل.
        await JaafarStore.DeleteConversationAsync(central, Caller, card.ConversationId, none);
        Assert.Equal("Cancelled", Assert.Single(await JaafarCommands.LogAsync(central, Caller, none)).Status);
    }

    [Fact]
    public async Task Proof_AcceptsOnlyTheOwnersPassword()
    {
        await using var desk = await Desk.OpenAsync("JaafarProof");
        if (desk is null) return;
        var hash = new PasswordHasher<XtraPOS.Api.Data.AppUser>().HashPassword(new() { Username = "follower" }, "right-one");
        await desk.Central.ExecuteAsync($"UPDATE dbo.Users SET PasswordHash = N'{hash}' WHERE UserID = '{FollowerCentralDatabase.User}';");
        await using var central = await desk.Central.OpenAsync();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = desk.Hand.Services };
        Task<string?> Check(string? password) => JaafarProof.CheckAsync(http, central, FollowerCentralDatabase.Actor, null, password, CancellationToken.None);
        Assert.NotNull(await Check(null));
        Assert.NotNull(await Check("wrong"));
        Assert.Null(await Check("right-one"));
    }

    /// <summary>خدمات الشاشات كما يسجلها البرنامج، على قاعدة الاختبار.</summary>
    private sealed class Desk(FollowerCentralDatabase central, JaafarHand hand, Guid conversation) : IAsyncDisposable
    {
        public FollowerCentralDatabase Central => central;
        public JaafarHand Hand => hand;

        public static async Task<Desk?> OpenAsync(string suffix)
        {
            var central = await FollowerCentralDatabase.CreateAsync(suffix);
            if (central is null) return null;
            await central.ExecuteAsync(
                $"""
                 UPDATE dbo.Branches SET BranchName = N'{Branch}' WHERE BranchID = '{FollowerCentralDatabase.Branch}';
                 UPDATE dbo.Branches SET BranchName = N'{Other}' WHERE BranchID = '{FollowerCentralDatabase.OtherBranch}';
                 INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt)
                 VALUES ('{Item}', N'1300', N'معسل كيلو', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()), ('{Box}', N'1360', N'معسل وقية', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
                 INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt)
                 SELECT NEWID(), '{Item}', PriceTypeID, NULL, 180, 1, SYSUTCDATETIME(), SYSUTCDATETIME() FROM dbo.PriceTypes WHERE PriceCode = N'Price0';
                 INSERT INTO dbo.BranchStockSnapshots (BranchID, ItemID, ItemNumber, OnHandQuantity, IsQuantityInitialized, BalanceUpdatedAt) VALUES ('{FollowerCentralDatabase.Branch}', '{Item}', N'1300', 10, 1, SYSUTCDATETIME());
                 INSERT INTO dbo.BranchStockBalances (BranchID, ItemID, OnHandQuantity, IsQuantityInitialized, UnitCost) VALUES ('{FollowerCentralDatabase.Branch}', '{Item}', 10, 1, 20);
                 INSERT INTO dbo.CentralPosRegistry (PosNumber, BranchID, PosName, Status) VALUES (5, '{FollowerCentralDatabase.OtherBranch}', N'كاونتر 5', N'Active');
                 INSERT INTO dbo.Customers (CustomerID, BusinessID, CustomerNumber, Name, IsActive, CreatedAt, UpdatedAt) VALUES ('{Customer}', '{FollowerCentralDatabase.Business}', N'55', N'أبو أحمد', 1, SYSUTCDATETIME(), SYSUTCDATETIME());
                 IF NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'System.Administer')
                     INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt) VALUES (NEWID(), N'System.Administer', N'إدارة النظام', N'System', 1, SYSUTCDATETIME());
                 INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
                 SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME() FROM dbo.Roles AS role CROSS JOIN dbo.Permissions AS permission WHERE role.RoleCode = N'Admin' AND permission.PermissionCode = N'System.Administer';
                 """);
            var services = new ServiceCollection().AddLogging().AddSingleton(central.Connections).AddSingleton(FollowerCentralFlowTests.Endpoints(central))
                .AddSingleton<StockPostingService>().AddSingleton<InventoryFinalizeSignal>().AddSingleton<InventoryCountService>().AddSingleton<InventoryReviewService>()
                .AddSingleton<CentralItemApi>().AddSingleton<ItemEditService>().AddSingleton<TransferPostingApplier>().AddSingleton<TransferService>()
                .AddSingleton<CustomerItemSpecialPriceService>().AddSingleton<BranchCardOutboxSync>().AddSingleton<CreditPolicyService>()
                .AddSingleton<CashSessionService>().AddSingleton<CashExpenseService>().AddSingleton<CashExpenseReviewService>().AddSingleton<DailyTaskService>()
                .AddSingleton<XtraPOS.Api.Security.PasswordService>().BuildServiceProvider();
            await using var connection = await central.OpenAsync();
            var conversation = await JaafarStore.CreateConversationAsync(connection, Caller, "أوامر", CancellationToken.None);
            return new(central, new(services, FollowerCentralDatabase.Actor, new XtraPOS.Api.Security.CatalogCaller(FollowerCentralDatabase.User, FollowerCentralDatabase.Branch, true, true, true, true)), conversation);
        }

        /// <summary>كما يقترحها النموذج: الأداة، ثم حفظ الجواب الذي يحملها.</summary>
        public async Task<JaafarCommand> ProposeAsync(string tool, object input, bool attach = true)
        {
            await using var connection = await central.OpenAsync();
            var ids = new List<Guid>();
            var text = await JaafarTools.ProposeAsync(connection, Caller, conversation, tool, JsonSerializer.SerializeToElement(input).EnumerateObject().ToDictionary(field => field.Name, field => field.Value), ids.Add, CancellationToken.None);
            Assert.Contains("لم يُنفَّذ شيء بعد", text);
            if (!attach) return null!;
            var message = await JaafarStore.AddMessageAsync(connection, conversation, "jaafar", "جهزت البطاقة.", CancellationToken.None);
            return Assert.Single(await JaafarCommands.AttachAsync(connection, Caller, ids, message, CancellationToken.None));
        }

        public Task<(JaafarDecision Decision, JaafarCommand Card)> ConfirmAsync(Guid id) => DecideAsync(id, JaafarExecutor.ConfirmAsync);

        public Task<(JaafarDecision Decision, JaafarCommand Card)> UndoAsync(Guid id) => DecideAsync(id, JaafarExecutor.UndoAsync);

        public async Task DoAsync(Guid id)
        {
            var (decision, _) = await ConfirmAsync(id);
            Assert.True(decision.Ok, decision.Message);
        }

        private Task<(JaafarDecision, JaafarCommand)> DecideAsync(Guid id, Func<JaafarHand, SqlConnection, AiCaller, JaafarStoredCommand, CancellationToken, Task<JaafarDecision>> decide) => central.AsFollowerAsync(async () =>
        {
            await using var connection = await central.OpenAsync();
            var stored = (await JaafarCommands.FindAsync(connection, Caller, id, CancellationToken.None))!;
            var decision = await decide(hand, connection, Caller, stored, CancellationToken.None);
            return (decision, (await JaafarCommands.FindAsync(connection, Caller, id, CancellationToken.None))!.View);
        });

        public async Task<decimal> StockAsync() => Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{FollowerCentralDatabase.Branch}' AND ItemID = '{Item}';"));

        public async Task<decimal> PriceAsync() => Convert.ToDecimal(await central.ScalarAsync($"SELECT Price FROM dbo.ItemPrices WHERE ItemID = '{Item}';"));

        public ValueTask DisposeAsync() => central.DisposeAsync();
    }
}
