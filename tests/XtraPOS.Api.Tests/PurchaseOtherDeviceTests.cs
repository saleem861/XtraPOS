using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Purchases;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// حاسوب المخزن المستقل (له قاعدته) وموبايل على الفرع نفسه (يعمل على المركز): كل واحد يرى فواتير الآخر في «استعراض الفواتير»
/// ويفتحها للعرض، و«تكلفة صنف» تجمع الاثنتين. تحتاج SQL Server محلياً وإلا تُتخطى.
/// </summary>
[Collection("MigrationGate")]
public sealed class PurchaseOtherDeviceTests
{
    private static readonly Guid Item = Guid.Parse("74000000-0000-4000-8000-000000000001");
    private static readonly Guid PcInvoice = Guid.Parse("74000000-0000-4000-8000-0000000000a1");

    private static JsonElement Json(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

    [Fact]
    public async Task Phone_and_standalone_pc_of_one_branch_see_each_others_invoices()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("OtherDevice");
        if (central is null) return;
        const string name = "XtraPOS_Branch_Test_OtherDevice";
        var drop = $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        await central.ExecuteAsync(drop);
        await central.ExecuteAsync($"CREATE DATABASE [{name}] COLLATE Arabic_CI_AS;");
        try
        {
            var login = new SqlConnectionStringBuilder(central.ConnectionString);
            var own = new SqlConnectionFactory(Options.Create(new SqlServerOptions
            {
                Server = login.DataSource,
                Database = name,
                User = string.IsNullOrEmpty(login.UserID) ? null : login.UserID,
                Password = string.IsNullOrEmpty(login.Password) ? null : login.Password,
                ConnectTimeoutSeconds = 15,
            }));
            await new MigrationRunner(own, NullLogger<MigrationRunner>.Instance).ApplyPendingAsync(CancellationToken.None);
            var addItem = $"INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES ('{Item}', N'OD-1', N'صنف الجهازين', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());";
            await central.ExecuteAsync(addItem);
            await using var pc = new SqlConnection(own.CreateBranchConnectionString());
            await pc.OpenAsync();
            await RunAsync(pc, addItem);

            var phoneEndpoints = FollowerCentralFlowTests.Endpoints(central);
            var phone = Service(central.Connections, phoneEndpoints);
            var protection = new EphemeralDataProtectionProvider();
            var pcEndpoints = new SyncEndpointStore(own, protection, new CentralConnectionFileStore(protection, Path.Combine(Path.GetTempPath(), "other-device-" + Guid.NewGuid().ToString("N"))), new FollowerCentralFlowTests.TestHost());
            await pcEndpoints.SaveAsync(central.Endpoint, "Connected", CancellationToken.None);
            var desk = Service(own, pcEndpoints);
            var actor = FollowerCentralDatabase.Actor;
            var today = DateOnly.FromDateTime(DateTime.Today);

            // الموبايل: فاتورة مثبّتة ومسودة.
            Guid phoneInvoice = default;
            await central.AsFollowerAsync(async () =>
            {
                PurchaseService.SaveRequest Request() => new()
                {
                    SupplierName = "تاجر الموبايل",
                    PaymentMethod = "Credit",
                    InvoiceDate = today,
                    Lines = [new PurchaseService.LineRequest { ItemId = Item, Quantity = 5m, UnitCost = 4m }],
                };
                phoneInvoice = Json(await phone.SaveAsync(actor, Request(), CancellationToken.None)).GetProperty("invoiceId").GetGuid();
                await phone.ApproveAsync(actor, phoneInvoice, CancellationToken.None);
                await phone.SaveAsync(actor, Request(), CancellationToken.None);
            });

            // حاسوب المخزن: فاتورة مثبّتة في قاعدته، ونسختها ترسل للمركز.
            await RunAsync(pc,
                $"""
                 INSERT INTO dbo.PurchaseInvoices (InvoiceID, BusinessID, BranchID, SupplierName, SupplierKey, PaymentMethod, InvoiceDate, Status, TotalCost, LineCount, ApprovedAt, ApprovedByName, DocumentNumber)
                 VALUES ('{PcInvoice}', '{actor.BusinessId}', '{actor.BranchId}', N'تاجر الجهاز', N'{PurchaseRules.SupplierKey("تاجر الجهاز")}', N'Credit', '{today.AddDays(-1):yyyy-MM-dd}', N'Approved', 30, 1, SYSUTCDATETIME(), N'أمين المخزن', 900);
                 INSERT INTO dbo.PurchaseInvoiceLines (LineID, InvoiceID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, UnitCost, LineTotal)
                 VALUES (NEWID(), '{PcInvoice}', 1, '{Item}', N'OD-1', N'صنف الجهازين', 10, 3, 30);
                 """);
            await using (var target = await central.OpenAsync())
            {
                var approved = await PurchaseMirror.LocalAsync(pc, CancellationToken.None);
                Assert.Equal((1, 0), await PurchaseMirror.SyncAsync(pc, target, approved!, CancellationToken.None));
                Assert.Equal((0, 0), await PurchaseMirror.SyncAsync(pc, target, approved!, CancellationToken.None));
            }

            // الحاسوب: فاتورته، وفاتورة الموبايل المثبّتة وحدها للعرض، بلا تكرار نسخته من المركز.
            var onPc = Json(await desk.ListAsync(actor, null, null, null, null, null, CancellationToken.None)).GetProperty("invoices").EnumerateArray().ToList();
            Assert.Equal([phoneInvoice, PcInvoice], onPc.Select(row => row.GetProperty("invoiceId").GetGuid()));
            Assert.Equal([true, false], onPc.Select(row => row.GetProperty("otherDevice").GetBoolean()));
            var opened = Json(await desk.GetAsync(actor, phoneInvoice, CancellationToken.None));
            Assert.True(opened.GetProperty("otherDevice").GetBoolean());
            Assert.Equal(5m, opened.GetProperty("lines")[0].GetProperty("quantity").GetDecimal());
            Assert.False(Json(await desk.GetAsync(actor, PcInvoice, CancellationToken.None)).GetProperty("otherDevice").GetBoolean());
            await Assert.ThrowsAsync<PurchaseException>(() => desk.UnapproveAsync(actor, phoneInvoice, CancellationToken.None));

            // الموبايل: فاتورتاه، وفاتورة الحاسوب للعرض، وبحث التاجر والصنف يجدها.
            await central.AsFollowerAsync(async () =>
            {
                var onPhone = Json(await phone.ListAsync(actor, null, null, null, null, null, CancellationToken.None)).GetProperty("invoices").EnumerateArray().ToList();
                Assert.Equal(3, onPhone.Count);
                Assert.Equal(PcInvoice, Assert.Single(onPhone, row => row.GetProperty("otherDevice").GetBoolean()).GetProperty("invoiceId").GetGuid());
                Assert.Equal(1, Json(await phone.ListAsync(actor, null, null, "تاجر الجهاز", null, null, CancellationToken.None)).GetProperty("invoices").GetArrayLength());
                Assert.Equal(1, Json(await phone.ListAsync(actor, null, null, null, null, "900", CancellationToken.None)).GetProperty("invoices").GetArrayLength());
                Assert.Equal(1, Json(await phone.ListAsync(actor, null, null, null, "Draft", null, CancellationToken.None)).GetProperty("invoices").GetArrayLength());
                var detail = Json(await phone.GetAsync(actor, PcInvoice, CancellationToken.None));
                Assert.True(detail.GetProperty("otherDevice").GetBoolean());
                Assert.Equal(30m, detail.GetProperty("totalCost").GetDecimal());
                Assert.Equal(10m, detail.GetProperty("lines")[0].GetProperty("quantity").GetDecimal());
                await Assert.ThrowsAsync<PurchaseException>(() => phone.UnapproveAsync(actor, PcInvoice, CancellationToken.None));
                await Assert.ThrowsAsync<PurchaseException>(() => phone.GetAsync(actor, Guid.NewGuid(), CancellationToken.None));
                await CostsAsync(phone);
            });
            await CostsAsync(desk);

            async Task CostsAsync(PurchaseService service)
            {
                Assert.Equal(1, Json(await service.ItemCostSearchAsync("OD-1", true, CancellationToken.None)).GetProperty("items").GetArrayLength());
                var costs = Json(await service.ItemCostsAsync(actor, Item, null, CancellationToken.None)).GetProperty("rows");
                Assert.Equal([4m, 3m], costs.EnumerateArray().Select(row => row.GetProperty("UnitCost").GetDecimal()));
                Assert.Equal(1, Json(await service.ItemCostInvoiceAsync(actor, PcInvoice, CancellationToken.None)).GetProperty("lines").GetArrayLength());
            }

            // إلغاء التثبيت على الحاسوب يزيل نسختها من المركز.
            await RunAsync(pc, "UPDATE dbo.PurchaseInvoices SET Status = N'Draft';");
            await using (var target = await central.OpenAsync())
            {
                Assert.Equal((0, 1), await PurchaseMirror.SyncAsync(pc, target, (await PurchaseMirror.LocalAsync(pc, CancellationToken.None))!, CancellationToken.None));
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await central.ExecuteAsync(drop);
        }
    }

    private static PurchaseService Service(SqlConnectionFactory connections, SyncEndpointStore endpoints)
    {
        var stock = new StockPostingService(connections);
        return new PurchaseService(connections, stock, new InventoryCountService(connections, endpoints, stock, new InventoryFinalizeSignal(), NullLogger<InventoryCountService>.Instance));
    }

    private static async Task RunAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
