using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Purchases;
using XtraPOS.Api.Transfers;
using Xunit;
using Xunit.Abstractions;

namespace XtraPOS.Api.Tests;

/// <summary>
/// فاتورة شراء وتحويل بضاعة بأصناف كثيرة (منها عبوات على وحدة داخلية) على مركز حقيقي:
/// الأسطر تُكتب وتُرحَّل دفعة واحدة، والنتائج (الكميات، الحركات، قيد التاجر، التكلفة في كل الفروع) كما كانت سطراً سطراً.
/// تحتاج SQL Server محلياً وإلا تُتخطى.
/// </summary>
[Collection("MigrationGate")]
public sealed class PurchaseTransferBatchTests(ITestOutputHelper output)
{
    private const int Pieces = 30;
    private const int Cartons = 6;

    private static Guid Piece(int index) => Guid.Parse($"71000000-0000-4000-8000-{index:D12}");
    private static Guid Carton(int index) => Guid.Parse($"72000000-0000-4000-8000-{index:D12}");

    private static async Task SeedItemsAsync(FollowerCentralDatabase central)
    {
        var values = new List<string>();
        for (var index = 1; index <= Pieces; index++) values.Add($"('{Piece(index)}', N'BP-{index}', N'قطعة {index}', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME())");
        for (var index = 1; index <= Cartons; index++) values.Add($"('{Carton(index)}', N'BC-{index}', N'كرتونة {index}', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME())");
        var units = Enumerable.Range(1, Cartons).Select(index => $"(NEWID(), '{Carton(index)}', 12, '{Piece(index)}', 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME())");
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt)
             VALUES {string.Join(",\n", values)};
             INSERT INTO dbo.ItemUnits (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, IsBaseUnit, IsActive, CreatedAt, UpdatedAt)
             VALUES {string.Join(",\n", units)};
             """);
    }

    private static Guid IdOf(object detail, string property)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(detail));
        var root = document.RootElement;
        return root.TryGetProperty("transfer", out var transfer) ? transfer.GetProperty(property).GetGuid() : root.GetProperty(property).GetGuid();
    }

    private static JsonElement Json(object detail) => JsonDocument.Parse(JsonSerializer.Serialize(detail)).RootElement.Clone();

    [Fact]
    public async Task Purchase_with_many_lines_and_cartons_saves_approves_and_unapproves_in_batches()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("PurchaseBatch");
        if (central is null) return;
        await SeedItemsAsync(central);
        var actor = FollowerCentralDatabase.Actor;
        var connections = central.Connections;
        var endpoints = FollowerCentralFlowTests.Endpoints(central);
        var stock = new XtraPOS.Api.Catalog.StockPostingService(connections);
        var counting = new XtraPOS.Api.Inventory.InventoryCountService(connections, endpoints, stock, new XtraPOS.Api.Inventory.InventoryFinalizeSignal(), NullLogger<XtraPOS.Api.Inventory.InventoryCountService>.Instance);
        var purchases = new PurchaseService(connections, stock, counting);

        var lines = new List<PurchaseService.LineRequest>();
        for (var index = 1; index <= Pieces; index++) lines.Add(new PurchaseService.LineRequest { ItemId = Piece(index), Quantity = index, UnitCost = 2m });
        for (var index = 1; index <= Cartons; index++) lines.Add(new PurchaseService.LineRequest { ItemId = Carton(index), Quantity = 1m, UnitCost = 24m });
        var request = new PurchaseService.SaveRequest
        {
            SupplierName = "تاجر الدفعات",
            PaymentMethod = "Credit",
            InvoiceDate = DateOnly.FromDateTime(DateTime.Today),
            Lines = lines,
        };

        var watch = Stopwatch.StartNew();
        await central.AsFollowerAsync(async () =>
        {
            var saved = await purchases.SaveAsync(actor, request, CancellationToken.None);
            var invoiceId = IdOf(saved, "invoiceId");
            output.WriteLine($"save: {watch.ElapsedMilliseconds} ms");
            watch.Restart();
            request.InvoiceId = invoiceId;
            var quick = Json(await purchases.SaveAsync(actor, request, CancellationToken.None, quick: true));
            Assert.Equal(invoiceId, quick.GetProperty("invoiceId").GetGuid());
            Assert.Equal(Pieces + Cartons, quick.GetProperty("lines").GetArrayLength());
            output.WriteLine($"quick save: {watch.ElapsedMilliseconds} ms");
            watch.Restart();
            var approved = Json(await purchases.ApproveAsync(actor, invoiceId, CancellationToken.None));
            output.WriteLine($"approve: {watch.ElapsedMilliseconds} ms");
            Assert.Equal("Approved", approved.GetProperty("status").GetString());
            Assert.Equal(0, approved.GetProperty("centralPending").GetInt32());
            var firstLine = approved.GetProperty("lines")[0];
            Assert.Equal(2m, firstLine.GetProperty("costAfter").GetDecimal());
            Assert.NotEqual(JsonValueKind.Null, firstLine.GetProperty("item").ValueKind);
        });

        var branch = FollowerCentralDatabase.Branch;
        // القطع: الكمية = رقم السطر، والقطع الست الأولى تزيد 12 من كرتونتها.
        Assert.Equal(1m + 12m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{branch}' AND ItemID = '{Piece(1)}';")));
        Assert.Equal(30m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{branch}' AND ItemID = '{Piece(30)}';")));
        var total = Enumerable.Range(1, Pieces).Sum(index => index * 2m) + Cartons * 24m;
        Assert.Equal(total, Convert.ToDecimal(await central.ScalarAsync("SELECT SUM(Amount) FROM dbo.SupplierLedger;")));
        // التكلفة الجديدة في كل الفروع للمالك ولكرتونته (12 × تكلفة القطعة).
        Assert.Equal(Cartons, await central.CountAsync($"SELECT COUNT(*) FROM dbo.SyncChangeLog WHERE EntityType = N'ItemCosts' AND EntityId IN ({string.Join(",", Enumerable.Range(1, Cartons).Select(index => $"'{Carton(index)}'"))});"));
        Assert.Equal(Pieces + Cartons, await central.CountAsync("SELECT COUNT(*) FROM dbo.SyncChangeLog WHERE EntityType = N'ItemCosts';"));
        // تكلفة المالك بعد التثبيت (الكرتونة تُسجَّل بتكلفة قطعتها).
        Assert.Equal(Pieces + Cartons, await central.CountAsync("SELECT COUNT(*) FROM dbo.PurchaseInvoiceLines WHERE PostedLineID IS NOT NULL AND CostAfter = 2;"));

        await central.AsFollowerAsync(async () =>
        {
            var invoiceId = (Guid)(await central.ScalarAsync("SELECT TOP (1) InvoiceID FROM dbo.PurchaseInvoices;"))!;
            watch.Restart();
            await purchases.UnapproveAsync(actor, invoiceId, CancellationToken.None);
            output.WriteLine($"unapprove: {watch.ElapsedMilliseconds} ms");
        });

        Assert.Equal(0m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{branch}' AND ItemID = '{Piece(1)}';")));
        Assert.Equal(0m, Convert.ToDecimal(await central.ScalarAsync("SELECT SUM(Amount) FROM dbo.SupplierLedger;")));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.PurchaseCentralOutbox WHERE SentAt IS NULL;"));
    }

    [Fact]
    public async Task Transfer_with_many_lines_and_cartons_saves_sends_receives_and_unsends_in_batches()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("TransferBatch");
        if (central is null) return;
        await SeedItemsAsync(central);
        var actor = FollowerCentralDatabase.Actor;
        var from = FollowerCentralDatabase.Branch;
        var to = FollowerCentralDatabase.OtherBranch;
        var connections = central.Connections;
        var endpoints = FollowerCentralFlowTests.Endpoints(central);
        var stock = new XtraPOS.Api.Catalog.StockPostingService(connections);
        var counting = new XtraPOS.Api.Inventory.InventoryCountService(connections, endpoints, stock, new XtraPOS.Api.Inventory.InventoryFinalizeSignal(), NullLogger<XtraPOS.Api.Inventory.InventoryCountService>.Instance);
        var transfers = new TransferService(connections, counting, new TransferPostingApplier(stock, NullLogger<TransferPostingApplier>.Instance), NullLogger<TransferService>.Instance);
        // رصيد المرسِل: 100 لكل قطعة.
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.BranchStockSnapshots (BranchID, ItemID, ItemNumber, OnHandQuantity, IsQuantityInitialized, BalanceUpdatedAt)
             SELECT '{from}', ItemID, ItemNumber, 100, 1, SYSUTCDATETIME() FROM dbo.Items WHERE ItemNumber LIKE N'BP-%';
             INSERT INTO dbo.CentralPosRegistry (PosNumber, BranchID, PosName, Status) VALUES (5, '{to}', N'كاونتر 5', N'Active'), (6, '{to}', N'كاونتر 6', N'Active');
             """);

        var lines = new List<TransferService.LineRequest>();
        for (var index = 1; index <= Pieces; index++) lines.Add(new TransferService.LineRequest { ItemId = Piece(index), Quantity = 1m });
        for (var index = 1; index <= Cartons; index++) lines.Add(new TransferService.LineRequest { ItemId = Carton(index), Quantity = 2m });
        var request = new TransferService.SaveRequest { FromBranchId = from, ToBranchId = to, Notes = "دفعة", Lines = lines };

        var watch = Stopwatch.StartNew();
        await central.AsFollowerAsync(async () =>
        {
            var saved = Json(await transfers.SaveAsync(actor, request, isAdmin: true, CancellationToken.None));
            output.WriteLine($"save: {watch.ElapsedMilliseconds} ms");
            var transferId = saved.GetProperty("transfer").GetProperty("transferId").GetGuid();
            Assert.Equal(Pieces + Cartons, saved.GetProperty("lines").GetArrayLength());
            Assert.Equal(Pieces + Cartons * 2m, saved.GetProperty("transfer").GetProperty("totalQuantity").GetDecimal());
            Assert.Equal(100m, saved.GetProperty("lines")[0].GetProperty("fromQuantity").GetDecimal());

            request.TransferId = transferId;
            watch.Restart();
            var quick = Json(await transfers.SaveAsync(actor, request, isAdmin: true, CancellationToken.None));
            output.WriteLine($"quick save: {watch.ElapsedMilliseconds} ms");
            Assert.Equal(transferId, quick.GetProperty("transfer").GetProperty("transferId").GetGuid());
            Assert.Equal(Pieces + Cartons, quick.GetProperty("lines").GetArrayLength());

            watch.Restart();
            var sent = Json(await transfers.SendAsync(actor, transferId, isAdmin: true, CancellationToken.None));
            output.WriteLine($"send: {watch.ElapsedMilliseconds} ms");
            Assert.Equal("Received", sent.GetProperty("transfer").GetProperty("status").GetString());
            var first = sent.GetProperty("lines")[0];
            // القطعة 1: سطرها (1) ثم كرتونتان (24) من نفس المالك. الحركات تتراكم بالترتيب.
            Assert.Equal(100m, first.GetProperty("fromBefore").GetDecimal());
            Assert.Equal(99m, first.GetProperty("fromAfter").GetDecimal());
            Assert.Equal(0m, first.GetProperty("toBefore").GetDecimal());
            Assert.Equal(1m, first.GetProperty("toAfter").GetDecimal());
            var carton = sent.GetProperty("lines")[Pieces];
            Assert.Equal(99m / 12m, carton.GetProperty("fromBefore").GetDecimal(), 4);

            // تحويل مثبّت لا يُعدَّل، وتحويل غير موجود يُرفض: المعاملة على المركز تُلغى ولا يتغير شيء.
            var locked = await Assert.ThrowsAsync<TransferException>(() => transfers.SaveAsync(actor, request, isAdmin: true, CancellationToken.None));
            Assert.Equal(409, locked.StatusCode);
            request.TransferId = Guid.NewGuid();
            var missing = await Assert.ThrowsAsync<TransferException>(() => transfers.SaveAsync(actor, request, isAdmin: true, CancellationToken.None));
            Assert.Equal(404, missing.StatusCode);
            request.TransferId = transferId;
        });

        Assert.Equal(100m - 1m - 24m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{from}' AND ItemID = '{Piece(1)}';")));
        Assert.Equal(25m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{to}' AND ItemID = '{Piece(1)}';")));
        Assert.Equal(99m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{from}' AND ItemID = '{Piece(30)}';")));
        Assert.Equal((Pieces + Cartons) * 2, await central.CountAsync("SELECT COUNT(*) FROM dbo.StockTransferPostings WHERE Status = N'Pending';"));
        Assert.Equal((Pieces + Cartons) * 2, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchStockMovements WHERE Origin = N'Central';"));

        await central.AsFollowerAsync(async () =>
        {
            var transferId = (Guid)(await central.ScalarAsync("SELECT TOP (1) TransferID FROM dbo.StockTransfers;"))!;
            watch.Restart();
            var draft = Json(await transfers.UnsendAsync(actor, transferId, isAdmin: true, CancellationToken.None));
            output.WriteLine($"unsend: {watch.ElapsedMilliseconds} ms");
            Assert.Equal("Draft", draft.GetProperty("transfer").GetProperty("status").GetString());

            // بتأكيد الاستلام: التثبيت يُنقص المرسِل فقط، والاستلام يُضيف المستلَم فعلاً (مع فرق في سطر).
            await central.ExecuteAsync($"INSERT INTO dbo.StockTransferSettings (BusinessID, RequireReceipt) VALUES ('{FollowerCentralDatabase.Business}', 1);");
            // قرار المالك 17 ديسمبر: لا تثبيت بلا نقطة استلام، والنقطة من الفرع المستلِم.
            var noPoint = await Assert.ThrowsAsync<TransferException>(() => transfers.SendAsync(actor, transferId, isAdmin: true, CancellationToken.None));
            Assert.Contains("نقطة الاستلام", noPoint.Message);
            request.ToPosNumber = FollowerCentralDatabase.PosNumber;
            await Assert.ThrowsAsync<TransferException>(() => transfers.SaveAsync(actor, request, isAdmin: true, CancellationToken.None));
            request.ToPosNumber = 5;
            var withPoint = Json(await transfers.SaveAsync(actor, request, isAdmin: true, CancellationToken.None));
            Assert.Equal(5, withPoint.GetProperty("transfer").GetProperty("toPosNumber").GetInt32());
            Assert.Equal("كاونتر 5", withPoint.GetProperty("transfer").GetProperty("toPosName").GetString());

            var inTransit = Json(await transfers.SendAsync(actor, transferId, isAdmin: true, CancellationToken.None));
            Assert.Equal("InTransit", inTransit.GetProperty("transfer").GetProperty("status").GetString());
            // المرسِل (حتى لو كان مديراً) لا يستلم.
            Assert.False(inTransit.GetProperty("transfer").GetProperty("canReceive").GetBoolean());
            var received = inTransit.GetProperty("lines").EnumerateArray()
                .Select((line, index) => new TransferService.ReceivedLine
                {
                    LineId = line.GetProperty("lineId").GetGuid(),
                    ReceivedQuantity = index == 0 ? 0m : line.GetProperty("quantity").GetDecimal(),
                }).ToList();
            var byAdmin = await Assert.ThrowsAsync<TransferException>(() => transfers.ReceiveAsync(actor, transferId, new TransferService.ReceiveRequest { Lines = received }, isAdmin: true, CancellationToken.None));
            Assert.Equal(403, byAdmin.StatusCode);
        });

        var receiver = actor with { BranchId = to };
        // نقطة أخرى في الفرع المستلِم: لا تراه في «الواردة إليّ» ولا تستلمه.
        await central.AsPointAsync(to, 6, async () =>
        {
            var transferId = (Guid)(await central.ScalarAsync("SELECT TOP (1) TransferID FROM dbo.StockTransfers;"))!;
            var incoming = Json(await transfers.ListAsync(receiver, null, null, null, null, incoming: true, CancellationToken.None));
            Assert.Equal(0, incoming.GetProperty("transfers").GetArrayLength());
            var other = await Assert.ThrowsAsync<TransferException>(() => transfers.ReceiveAsync(receiver, transferId, new TransferService.ReceiveRequest(), isAdmin: true, CancellationToken.None));
            Assert.Equal(403, other.StatusCode);
            Assert.Contains("كاونتر 5", other.Message);
        });

        await central.AsPointAsync(to, 5, async () =>
        {
            var transferId = (Guid)(await central.ScalarAsync("SELECT TOP (1) TransferID FROM dbo.StockTransfers;"))!;
            var incoming = Json(await transfers.ListAsync(receiver, null, null, null, null, incoming: true, CancellationToken.None));
            Assert.Equal(1, incoming.GetProperty("transfers").GetArrayLength());
            var detail = Json(await transfers.GetAsync(receiver, transferId, isAdmin: false, CancellationToken.None));
            Assert.True(detail.GetProperty("transfer").GetProperty("canReceive").GetBoolean());
            var received = detail.GetProperty("lines").EnumerateArray()
                .Select((line, index) => new TransferService.ReceivedLine
                {
                    LineId = line.GetProperty("lineId").GetGuid(),
                    ReceivedQuantity = index == 0 ? 0m : line.GetProperty("quantity").GetDecimal(),
                }).ToList();
            watch.Restart();
            var done = Json(await transfers.ReceiveAsync(receiver, transferId, new TransferService.ReceiveRequest { Lines = received }, isAdmin: false, CancellationToken.None));
            output.WriteLine($"receive: {watch.ElapsedMilliseconds} ms");
            Assert.Equal("Received", done.GetProperty("transfer").GetProperty("status").GetString());
            Assert.True(done.GetProperty("transfer").GetProperty("hasDifference").GetBoolean());
            var firstLine = done.GetProperty("lines")[0];
            Assert.Equal(0m, firstLine.GetProperty("receivedQuantity").GetDecimal());
        });

        // بعد الإلغاء والتثبيت الثاني: المرسِل ناقص نفس الكمية، والمستلِم أخذ الكل إلا سطر القطعة 1 (استُلم صفر).
        Assert.Equal(75m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{from}' AND ItemID = '{Piece(1)}';")));
        Assert.Equal(24m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{to}' AND ItemID = '{Piece(1)}';")));
        Assert.Equal(1m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{to}' AND ItemID = '{Piece(30)}';")));
    }
}
