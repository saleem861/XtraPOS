using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Labels;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«طباعة الباركود» على قاعدة حقيقية: البحث والسعر وكمية آخر توريد للفرع، وسجل الطباعة. تُتخطى بلا SQL Server محلي.</summary>
[Collection("MigrationGate")]
public sealed class LabelFlowTests
{
    private static readonly Guid Piece = Guid.Parse("70000000-0000-4000-8000-0000000000d1");
    private static readonly Guid Box = Guid.Parse("70000000-0000-4000-8000-0000000000d2");
    private static readonly Guid Fresh = Guid.Parse("70000000-0000-4000-8000-0000000000d3");
    private static readonly Guid Stopped = Guid.Parse("70000000-0000-4000-8000-0000000000d4");
    private static readonly PosDeviceContext Actor = FollowerCentralDatabase.Actor;
    private static readonly CancellationToken None = CancellationToken.None;

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Labels_use_the_branch_price_and_last_remaining_supply_and_the_log_is_saved_once()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Labels");
        if (central is null) return;
        string Movement(Guid branch, string source, string document, decimal delta, int daysAgo) =>
            $"(NEWID(), '{branch}', '{Piece}', N'0100', N'{source}', '{document}', NEWID(), N'Delta', {delta}, DATEADD(day, -{daysAgo}, SYSUTCDATETIME()), SYSUTCDATETIME())";
        const string Old = "90000000-0000-4000-8000-000000000001", Last = "90000000-0000-4000-8000-000000000002", Cancelled = "90000000-0000-4000-8000-000000000003", Other = "90000000-0000-4000-8000-000000000004";
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, Size, Color, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES
                 ('{Piece}', N'0100', N'معسل عنب', N'250 غرام', N'أحمر', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                 ('{Box}', N'01001', N'معسل عنب كرتونة', NULL, NULL, 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                 ('{Fresh}', N'7', N'صنف جديد', NULL, NULL, 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                 ('{Stopped}', N'0100X', N'معسل موقوف', NULL, NULL, 0, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             UPDATE dbo.Items SET ItemNameSearchLoose = ItemName;
             INSERT INTO dbo.ItemUnits (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, IsActive, IsBaseUnit, CreatedAt, UpdatedAt) VALUES (NEWID(), '{Box}', 10, '{Piece}', 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt)
             SELECT NEWID(), '{Piece}', kind.PriceTypeID, entry.BranchID, entry.Price, 1, SYSUTCDATETIME(), SYSUTCDATETIME()
             FROM (VALUES (CAST(NULL AS uniqueidentifier), 45), ('{Actor.BranchId}', 45.5)) AS entry (BranchID, Price)
             CROSS JOIN dbo.PriceTypes AS kind WHERE kind.PriceCode = N'Price0';
             INSERT INTO dbo.BranchStockMovements (StockMovementID, BranchID, ItemID, ItemNumber, SourceType, SourceDocumentID, SourceLineID, PostingMode, QuantityDelta, OccurredAt, CreatedAt) VALUES
                 {Movement(Actor.BranchId, "Purchase", Old, 200, 9)},
                 {Movement(Actor.BranchId, "TransferIn", Last, 30, 5)}, {Movement(Actor.BranchId, "TransferIn", Last, 10, 5)},
                 {Movement(Actor.BranchId, "Purchase", Cancelled, 500, 3)}, {Movement(Actor.BranchId, "PurchaseReturn", Cancelled, -500, 2)},
                 {Movement(FollowerCentralDatabase.OtherBranch, "TransferIn", Other, 77, 1)},
                 {Movement(Actor.BranchId, "Sale", Other, -4, 0)};
             INSERT INTO dbo.BranchStockMovements (StockMovementID, BranchID, ItemID, ItemNumber, SourceType, SourceDocumentID, SourceLineID, PostingMode, QuantityDelta, OccurredAt, CreatedAt, Origin, AppliedToBalance)
             VALUES (NEWID(), '{Actor.BranchId}', '{Piece}', N'0100', N'TransferIn', '{Last}', NEWID(), N'Delta', 40, DATEADD(day, -5, SYSUTCDATETIME()), SYSUTCDATETIME(), N'Echo', 0);
             """);
        var labels = new LabelService(central.Connections);
        await central.AsFollowerAsync(async () =>
        {
            // الرقم المطابق أولاً، والموقوف لا يظهر، والأرقام العربية تُقبل.
            var found = Json(await labels.SearchAsync(Actor, "٠١٠٠", None)).GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(["0100", "01001"], found.Select(item => item.GetProperty("itemNumber").GetString()));
            Assert.Equal(45.5m, found[0].GetProperty("price").GetDecimal());
            Assert.Equal("250 غرام · أحمر", found[0].GetProperty("details").GetString());
            // آخر توريد لهذا الفرع 40 (صدى التحويل لا يُحسب ثانية)، والفاتورة الملغاة لا تُحسب، والكرتونة 40 ÷ 10.
            Assert.Equal(40, found[0].GetProperty("supplyCount").GetInt32());
            Assert.Equal(4, found[1].GetProperty("supplyCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, found[1].GetProperty("price").ValueKind);
            Assert.Equal(2, Json(await labels.SearchAsync(Actor, "عنب معسل", None)).GetProperty("items").GetArrayLength());

            var items = Json(await labels.ItemsAsync(Actor, [Fresh, Guid.NewGuid(), Piece], None)).GetProperty("items").EnumerateArray().ToList();
            Assert.Equal([Fresh, Piece], items.Select(item => item.GetProperty("itemId").GetGuid()));
            Assert.Equal(JsonValueKind.Null, items[0].GetProperty("supplyCount").ValueKind);

            var job = new LabelJobRequest(Guid.NewGuid(), "Sent", null, "رول", "TSC", [new LabelJobLine(Piece, "0100", "معسل عنب", null, 40)]);
            await labels.SaveJobAsync(Actor, job, None);
            await labels.SaveJobAsync(Actor, job, None);
            await Assert.ThrowsAsync<InventoryException>(() => labels.SaveJobAsync(Actor, job with { Status = "Printed" }, None));
            var log = Json(await labels.JobsAsync(Actor, null, None));
            var saved = Assert.Single(log.GetProperty("jobs").EnumerateArray());
            Assert.Equal(40, saved.GetProperty("labelCount").GetInt32());
            Assert.Equal("كاشير تابع", saved.GetProperty("userName").GetString());
            Assert.Equal("0100", saved.GetProperty("lines")[0].GetProperty("itemNumber").GetString());
            Assert.Equal(0, Json(await labels.JobsAsync(Actor, saved.GetProperty("createdAt").GetDateTime(), None)).GetProperty("jobs").GetArrayLength());
        });
    }

    [Fact]
    public async Task Branch_pc_reads_its_own_stock_movements()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("LabelsPc");
        if (central is null) return;
        const string name = "XtraPOS_Branch_Test_Labels";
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
            await new MigrationRunner(own, NullLogger<MigrationRunner>.Instance).ApplyPendingAsync(None);
            await using (var pc = new SqlConnection(own.CreateBranchConnectionString()))
            {
                await pc.OpenAsync();
                await using var command = new SqlCommand(
                    $"""
                     INSERT INTO dbo.Businesses (BusinessID, BusinessName, IsActive, CreatedAt) VALUES ('{Actor.BusinessId}', N'Labels', 1, SYSUTCDATETIME());
                     INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType, IsActive, CreatedAt) VALUES ('{Actor.BranchId}', '{Actor.BusinessId}', N'01', N'Shop1', N'Retail', 1, SYSUTCDATETIME());
                     INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES ('{Piece}', N'0100', N'معسل عنب', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
                     INSERT INTO dbo.StockMovements (BranchID, ItemID, MovementTypeID, QuantityDelta, OccurredAt, SourceType, SourceDocumentID, SourceLineID)
                     SELECT TOP (1) '{Actor.BranchId}', '{Piece}', MovementTypeID, 12, SYSUTCDATETIME(), N'Purchase', NEWID(), NEWID() FROM dbo.StockMovementTypes;
                     """,
                    pc);
                await command.ExecuteNonQueryAsync();
            }

            var labels = new LabelService(own);
            var item = Assert.Single(Json(await labels.SearchAsync(Actor, "0100", None)).GetProperty("items").EnumerateArray());
            Assert.Equal(12, item.GetProperty("supplyCount").GetInt32());
            await labels.SaveJobAsync(Actor, new LabelJobRequest(Guid.NewGuid(), "Window", null, "رول", null, [new LabelJobLine(Piece, "0100", null, null, 1)]), None);
            Assert.Equal(1, Json(await labels.JobsAsync(Actor, null, None)).GetProperty("jobs").GetArrayLength());
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await central.ExecuteAsync(drop);
        }
    }
}
