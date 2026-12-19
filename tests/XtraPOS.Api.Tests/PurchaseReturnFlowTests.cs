using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Purchases;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// «مرتجع للتاجر» على مركز حقيقي (نقطة تابعة تعمل على المركز): شراء فاتورتين، ثم مرتجع بكمية سالبة مربوط بهما،
/// فالمخزون والتكلفة ورصيد التاجر ومتبقي كل فاتورة تنقص بدقة، ثم إلغاء تثبيته يعيد كل شيء.
/// تحتاج SQL Server محلياً وإلا تُتخطى.
/// </summary>
[Collection("MigrationGate")]
public sealed class PurchaseReturnFlowTests
{
    private static readonly Guid Piece = Guid.Parse("73000000-0000-4000-8000-000000000001");
    private static readonly Guid Carton = Guid.Parse("73000000-0000-4000-8000-000000000002");
    private const string Supplier = "تاجر المرتجع";

    private static JsonElement Json(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

    private static async Task<(FollowerCentralDatabase Central, PurchaseService Purchases)?> SetupAsync(string name)
    {
        var central = await FollowerCentralDatabase.CreateAsync(name);
        if (central is null) return null;
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt)
             VALUES ('{Piece}', N'RP-1', N'قطعة مرتجع', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                    ('{Carton}', N'RC-1', N'كرتونة مرتجع', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemUnits (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, IsBaseUnit, IsActive, CreatedAt, UpdatedAt)
             VALUES (NEWID(), '{Carton}', 12, '{Piece}', 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
             -- كما في المركز الحقيقي: للصنف صف تكلفة في كل فرع، يكتب فيه التثبيت تكلفة الشركة.
             INSERT INTO dbo.ItemBranchInventory (BranchID, ItemID) VALUES
                 ('{FollowerCentralDatabase.Branch}', '{Piece}'), ('{FollowerCentralDatabase.Branch}', '{Carton}'),
                 ('{FollowerCentralDatabase.OtherBranch}', '{Piece}'), ('{FollowerCentralDatabase.OtherBranch}', '{Carton}');
             """);
        var connections = central.Connections;
        var endpoints = FollowerCentralFlowTests.Endpoints(central);
        var stock = new XtraPOS.Api.Catalog.StockPostingService(connections);
        var counting = new XtraPOS.Api.Inventory.InventoryCountService(connections, endpoints, stock, new XtraPOS.Api.Inventory.InventoryFinalizeSignal(), NullLogger<XtraPOS.Api.Inventory.InventoryCountService>.Instance);
        return (central, new PurchaseService(connections, stock, counting));
    }

    private static async Task<Guid> BuyAsync(PurchaseService purchases, DateOnly date, decimal quantity, decimal cost)
    {
        var saved = Json(await purchases.SaveAsync(FollowerCentralDatabase.Actor, new PurchaseService.SaveRequest
        {
            SupplierName = Supplier,
            PaymentMethod = "Credit",
            InvoiceDate = date,
            Lines = [new PurchaseService.LineRequest { ItemId = Piece, Quantity = quantity, UnitCost = cost }],
        }, CancellationToken.None));
        var id = saved.GetProperty("invoiceId").GetGuid();
        await purchases.ApproveAsync(FollowerCentralDatabase.Actor, id, CancellationToken.None);
        return id;
    }

    private static Task<decimal> OnHandAsync(FollowerCentralDatabase central) =>
        central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{FollowerCentralDatabase.Branch}' AND ItemID = '{Piece}';")
            .ContinueWith(task => Convert.ToDecimal(task.Result));

    private static Task<decimal> CostAsync(FollowerCentralDatabase central) =>
        // تكلفة الشركة كما كُتبت لكل الفروع.
        central.ScalarAsync($"SELECT UnitCost FROM dbo.ItemBranchInventory WHERE BranchID = '{FollowerCentralDatabase.OtherBranch}' AND ItemID = '{Piece}';")
            .ContinueWith(task => Convert.ToDecimal(task.Result));

    private static Task<decimal> LedgerAsync(FollowerCentralDatabase central, string where = "1 = 1") =>
        central.ScalarAsync($"SELECT COALESCE(SUM(Amount), 0) FROM dbo.SupplierLedger WHERE {where};")
            .ContinueWith(task => Convert.ToDecimal(task.Result));

    [Fact]
    public async Task Return_linked_to_two_invoices_lowers_stock_cost_balance_and_each_invoice_then_unapproves()
    {
        var setup = await SetupAsync("PurchaseReturn");
        if (setup is null) return;
        await using var central = setup.Value.Central;
        var purchases = setup.Value.Purchases;
        var actor = FollowerCentralDatabase.Actor;
        var today = DateOnly.FromDateTime(DateTime.Today);

        await central.AsFollowerAsync(async () =>
        {
            var older = await BuyAsync(purchases, today.AddDays(-3), 10m, 2m);
            var newer = await BuyAsync(purchases, today.AddDays(-1), 5m, 4m);
            Assert.Equal(15m, await OnHandAsync(central));
            Assert.Equal(2.6667m, await CostAsync(central));

            // شاشة الفواتير: الأحدث توريداً أولاً، بكمياتها وتكلفتها، وللكرتونة بوحدتها.
            var sources = Json(await purchases.ReturnSourcesAsync(actor, Supplier, Piece, null, CancellationToken.None)).GetProperty("sources");
            Assert.Equal(2, sources.GetArrayLength());
            Assert.Equal(newer, sources[0].GetProperty("invoiceId").GetGuid());
            Assert.Equal(5m, sources[0].GetProperty("available").GetDecimal());
            Assert.Equal(4m, sources[0].GetProperty("unitCost").GetDecimal());
            Assert.Equal(10m, sources[1].GetProperty("quantity").GetDecimal());
            var cartonSources = Json(await purchases.ReturnSourcesAsync(actor, Supplier, Carton, null, CancellationToken.None)).GetProperty("sources");
            Assert.Equal(0.8333m, cartonSources[1].GetProperty("available").GetDecimal());
            Assert.Equal(24m, cartonSources[1].GetProperty("unitCost").GetDecimal());
            Assert.Equal(0, Json(await purchases.ReturnSourcesAsync(actor, "تاجر آخر", Piece, null, CancellationToken.None)).GetProperty("sources").GetArrayLength());

            // المرتجع: 6 قطع بسعر 3 = 18، منها 5 من الأحدث و1 من الأقدم.
            var request = new PurchaseService.SaveRequest
            {
                SupplierName = Supplier,
                PaymentMethod = "Credit",
                InvoiceDate = today,
                Lines =
                [
                    new PurchaseService.LineRequest
                    {
                        ItemId = Piece,
                        Quantity = -6m,
                        UnitCost = 3m,
                        Links =
                        [
                            new PurchaseService.ReturnLinkRequest { SourceInvoiceId = newer, Quantity = 5m, SourceInvoiceNumber = 2 },
                            new PurchaseService.ReturnLinkRequest { SourceInvoiceId = older, Quantity = 1m, SourceInvoiceNumber = 1 },
                        ],
                    },
                ],
            };
            var draft = Json(await purchases.SaveAsync(actor, request, CancellationToken.None));
            var returnId = draft.GetProperty("invoiceId").GetGuid();
            Assert.Equal(-18m, draft.GetProperty("totalCost").GetDecimal());
            Assert.Equal(2, draft.GetProperty("lines")[0].GetProperty("returnLinks").GetArrayLength());

            // ربط ناقص يُحفظ في المسودة ويُرفض عند التثبيت.
            request.InvoiceId = returnId;
            request.Lines[0].Links = [new PurchaseService.ReturnLinkRequest { SourceInvoiceId = newer, Quantity = 5m }];
            await purchases.SaveAsync(actor, request, CancellationToken.None, quick: true);
            await Assert.ThrowsAsync<PurchaseException>(() => purchases.ApproveAsync(actor, returnId, CancellationToken.None));
            // أكثر من المتاح في الفاتورة يُرفض.
            request.Lines[0].Links = [new PurchaseService.ReturnLinkRequest { SourceInvoiceId = newer, Quantity = 6m }];
            await purchases.SaveAsync(actor, request, CancellationToken.None, quick: true);
            var over = await Assert.ThrowsAsync<PurchaseException>(() => purchases.ApproveAsync(actor, returnId, CancellationToken.None));
            Assert.Contains("أكبر من المتاح", over.Message);
            // ربط زائد على الكمية المرتجعة يُرفض حتى في المسودة.
            request.Lines[0].Links = [new PurchaseService.ReturnLinkRequest { SourceInvoiceId = newer, Quantity = 7m }];
            await Assert.ThrowsAsync<PurchaseException>(() => purchases.SaveAsync(actor, request, CancellationToken.None));

            request.Lines[0].Links =
            [
                new PurchaseService.ReturnLinkRequest { SourceInvoiceId = newer, Quantity = 5m },
                new PurchaseService.ReturnLinkRequest { SourceInvoiceId = older, Quantity = 1m },
            ];
            await purchases.SaveAsync(actor, request, CancellationToken.None);
            var approved = Json(await purchases.ApproveAsync(actor, returnId, CancellationToken.None));
            Assert.Equal("Approved", approved.GetProperty("status").GetString());

            // المخزون 15 − 6 = 9، والتكلفة (15 × 2.6667 − 18) ÷ 9.
            Assert.Equal(9m, await OnHandAsync(central));
            Assert.Equal(2.4445m, await CostAsync(central));
            // الرصيد 20 + 20 − 18 = 22. قيد «مرتجع» على كل فاتورة أصلية يسمّي المرتجع، ولا قيد لفاتورة المرتجع نفسها.
            Assert.Equal(22m, await LedgerAsync(central));
            Assert.Equal(17m, await LedgerAsync(central, $"InvoiceID = '{older}'"));
            Assert.Equal(5m, await LedgerAsync(central, $"InvoiceID = '{newer}'"));
            Assert.Equal(2, await central.CountAsync($"SELECT COUNT(*) FROM dbo.SupplierLedger WHERE EntryType = N'Return' AND ReturnInvoiceID = '{returnId}';"));
            Assert.Equal(0, await central.CountAsync($"SELECT COUNT(*) FROM dbo.SupplierLedger WHERE InvoiceID = '{returnId}';"));

            // الفاتورة الأصلية تُظهر مرتجعها وكمية الصنف المرتجعة منها.
            var source = Json(await purchases.GetAsync(actor, newer, CancellationToken.None));
            Assert.Equal(1, source.GetProperty("returns").GetArrayLength());
            Assert.Equal(returnId, source.GetProperty("returns")[0].GetProperty("invoiceId").GetGuid());
            Assert.Equal(15m, source.GetProperty("returns")[0].GetProperty("amount").GetDecimal());
            Assert.Equal(5m, source.GetProperty("lines")[0].GetProperty("returnedQuantity").GetDecimal());
            var list = Json(await purchases.ListAsync(actor, null, null, null, null, null, CancellationToken.None)).GetProperty("invoices");
            Assert.Contains(list.EnumerateArray(), row => row.GetProperty("invoiceId").GetGuid() == newer && row.GetProperty("returnCount").GetInt32() == 1);
            Assert.Contains(list.EnumerateArray(), row => row.GetProperty("invoiceId").GetGuid() == returnId && row.GetProperty("returnLines").GetInt32() == 1);

            // رصيد التاجر: قيود المرتجع بأرقام فواتيرها.
            var balance = Json(await purchases.SupplierBalanceAsync(actor, Supplier, CancellationToken.None));
            Assert.Equal(22m, balance.GetProperty("balance").GetDecimal());
            Assert.Contains(balance.GetProperty("entries").EnumerateArray(), entry =>
                entry.GetProperty("entryType").GetString() == "Return" && entry.TryGetProperty("returnInvoiceId", out var linked) && linked.GetGuid() == returnId);

            // ما أُرجع لا يُعرض متاحاً مرة أخرى.
            var after = Json(await purchases.ReturnSourcesAsync(actor, Supplier, Piece, null, CancellationToken.None)).GetProperty("sources");
            Assert.Equal(0m, after[0].GetProperty("available").GetDecimal());
            Assert.Equal(9m, after[1].GetProperty("available").GetDecimal());

            // الفاتورة الأصلية لا يُلغى تثبيتها قبل المرتجع.
            var blocked = await Assert.ThrowsAsync<PurchaseException>(() => purchases.UnapproveAsync(actor, newer, CancellationToken.None));
            Assert.Contains("مرتجع مثبّت", blocked.Message);

            // كرتونة من الفاتورة الأقدم: 12 قطعة والمتاح 9 → يُرفض.
            var carton = Json(await purchases.SaveAsync(actor, new PurchaseService.SaveRequest
            {
                SupplierName = Supplier,
                PaymentMethod = "Credit",
                InvoiceDate = today,
                Lines = [new PurchaseService.LineRequest { ItemId = Carton, Quantity = -1m, UnitCost = 24m, Links = [new PurchaseService.ReturnLinkRequest { SourceInvoiceId = older, Quantity = 1m }] }],
            }, CancellationToken.None));
            await Assert.ThrowsAsync<PurchaseException>(() => purchases.ApproveAsync(actor, carton.GetProperty("invoiceId").GetGuid(), CancellationToken.None));

            // إلغاء تثبيت المرتجع يعيد كل شيء كما كان.
            await purchases.UnapproveAsync(actor, returnId, CancellationToken.None);
            Assert.Equal(15m, await OnHandAsync(central));
            Assert.Equal(2.6667m, await CostAsync(central));
            Assert.Equal(40m, await LedgerAsync(central));
            Assert.Equal(20m, await LedgerAsync(central, $"InvoiceID = '{newer}'"));
            Assert.Equal(2, await central.CountAsync($"SELECT COUNT(*) FROM dbo.SupplierLedger WHERE EntryType = N'ReturnReversal' AND ReturnInvoiceID = '{returnId}';"));
            await purchases.UnapproveAsync(actor, newer, CancellationToken.None);
            Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.PurchaseCentralOutbox WHERE SentAt IS NULL;"));
        });
    }

    [Fact]
    public async Task One_item_cannot_be_bought_and_returned_in_the_same_invoice()
    {
        var setup = await SetupAsync("PurchaseReturnMixed");
        if (setup is null) return;
        await using var central = setup.Value.Central;
        var purchases = setup.Value.Purchases;
        await central.AsFollowerAsync(async () =>
        {
            var error = await Assert.ThrowsAsync<PurchaseException>(() => purchases.SaveAsync(FollowerCentralDatabase.Actor, new PurchaseService.SaveRequest
            {
                SupplierName = Supplier,
                InvoiceDate = DateOnly.FromDateTime(DateTime.Today),
                Lines =
                [
                    new PurchaseService.LineRequest { ItemId = Carton, Quantity = 1m, UnitCost = 24m },
                    new PurchaseService.LineRequest { ItemId = Piece, Quantity = -2m, UnitCost = 2m },
                ],
            }, CancellationToken.None));
            Assert.Contains("مشترى ومرتجع", error.Message);
        });
    }
}
