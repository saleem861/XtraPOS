using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// الجهاز التابع بلا قاعدة يعمل على المركز مباشرة: كل عملية تُكتب على المركز بالشكل الذي تصل به عمليات الفروع،
/// فلا شيء يُرحَّل مرة ثانية. تحتاج SQL Server محلياً وإلا تُتخطى.
/// </summary>
[Collection("MigrationGate")]
public sealed class FollowerCentralFlowTests
{
    [Fact]
    public async Task Initial_values_are_read_and_saved_on_central()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Settings");
        if (central is null) return;
        var service = new PosDeviceSettingsService(central.Connections, Endpoints(central), NullLogger<PosDeviceSettingsService>.Instance);
        var actor = FollowerCentralDatabase.Actor;

        var before = await central.AsFollowerAsync(() => service.GetCurrentAsync(actor, CancellationToken.None));
        Assert.Equal(FollowerCentralDatabase.PosNumber, before.PosNumber);

        var values = new Dictionary<string, JsonElement> { [PosDeviceSettingsCatalog.GrowthEnabled] = JsonDocument.Parse("false").RootElement };
        await central.AsFollowerAsync(() => service.SaveAsync(actor, new DeviceSettingsSaveRequest("Device", null, null, values), true, CancellationToken.None));

        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.CentralPosDeviceSettings WHERE DeviceID = '{FollowerCentralDatabase.Device}';"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.PosDeviceSettingsReceipts;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.SyncChangeLog WHERE EntityType = N'PosDeviceSettings';"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));

        var after = await central.AsFollowerAsync(() => service.GetCurrentAsync(actor, CancellationToken.None));
        Assert.Contains(after.Settings, setting => setting.Key == PosDeviceSettingsCatalog.GrowthEnabled && setting.Value.ToJsonString() == "false");
        var list = await central.AsFollowerAsync(() => service.ListPointsAsync(actor, true, CancellationToken.None));
        Assert.Contains(list.Points, point => point.IsCurrent && point.DeviceId == FollowerCentralDatabase.Device);
    }

    [Fact]
    public async Task Star_thresholds_are_written_on_central_as_relayed_without_a_queue()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Stars");
        if (central is null) return;
        var service = new XtraPOS.Api.Customers.CustomerPurchasesService(central.Connections, Endpoints(central), NullLogger<XtraPOS.Api.Customers.CustomerPurchasesService>.Instance);
        await central.AsFollowerAsync(() => service.SaveThresholdsAsync(FollowerCentralDatabase.Actor, XtraPOS.Api.Customers.CustomerStarRules.Default, CancellationToken.None));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CustomerStarThresholds WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));
    }

    [Fact]
    public async Task Drawer_expense_budget_transfer_and_count_land_on_central_once()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Drawer");
        if (central is null) return;
        var actor = FollowerCentralDatabase.Actor;
        var endpoints = Endpoints(central);
        var sessions = new XtraPOS.Api.Sales.CashSessionService(central.Connections);
        var drawer = new XtraPOS.Api.Sales.CashDrawerService(central.Connections, endpoints, sessions);
        var expenses = new XtraPOS.Api.Sales.CashExpenseService(central.Connections, endpoints, sessions);
        var budgets = new XtraPOS.Api.Sales.CashBudgetService(central.Connections, endpoints, sessions);
        var transfers = new XtraPOS.Api.Sales.CashTransferService(central.Connections, endpoints, sessions);

        // نقطة في فرع آخر على المركز (وصلت مع ترحيل بيعاته).
        var otherStation = Guid.Parse("30000000-0000-4000-8000-0000000000f2");
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName, IsActive, CreatedAt)
             VALUES ('{otherStation}', '{FollowerCentralDatabase.OtherBranch}', 1, N'كاونتر 1', 1, SYSUTCDATETIME());
             """);

        await central.AsFollowerAsync(async () =>
        {
            await drawer.ContextAsync(actor, CancellationToken.None, showExpected: true);
            var expenseDestination = await central.ScalarAsync("SELECT TOP (1) DestinationID FROM dbo.CashExpenseDestinations WHERE IsActive = 1;");
            if (expenseDestination is not Guid destination)
            {
                destination = Guid.Parse(((dynamic)await expenses.AddDestinationAsync("كهرباء", CancellationToken.None)).destinationId.ToString());
            }

            var expense = Guid.NewGuid();
            await expenses.AddExpenseAsync(actor, expense, destination, 10m, null, CancellationToken.None);
            await expenses.AddExpenseAsync(actor, expense, destination, 10m, null, CancellationToken.None);

            var budgetDestination = await central.ScalarAsync("SELECT TOP (1) DestinationID FROM dbo.CashBudgetDestinations WHERE IsActive = 1;");
            if (budgetDestination is not Guid budgetTo)
            {
                budgetTo = Guid.Parse(((dynamic)await budgets.AddDestinationAsync("مصاريف", CancellationToken.None)).destinationId.ToString());
            }

            var budget = Guid.NewGuid();
            await budgets.AddBudgetAsync(actor, budget, budgetTo, 5m, null, CancellationToken.None);

            var transfer = Guid.NewGuid();
            await transfers.SendAsync(actor, transfer, otherStation, 20m, 20m, null, CancellationToken.None);
            await transfers.SendAsync(actor, transfer, otherStation, 20m, 20m, null, CancellationToken.None);
            Assert.Equal(-35m, await sessions.PreviewExpectedCashAsync(actor, CancellationToken.None));

            // تحويل وارد من الفرع الآخر إلى نقطة التابع (برقمها الحقيقي في سجل النقاط): يظهر ويُستلم على المركز.
            var incoming = Guid.NewGuid();
            await central.ExecuteAsync(
                $"""
                 INSERT INTO dbo.CashTransfers (TransferID, ReferenceNumber, BusinessID, Kind, Amount, FromBranchID, FromBranchName, FromStationID,
                     FromStationNumber, FromStationName, FromDeviceID, FromCashSessionID, SentByUserID, SentByName, SentAt, ToBranchID, ToBranchName,
                     ToStationID, ToStationNumber, ToStationName, Status, UpdatedAt, RelayedAt)
                 VALUES ('{incoming}', N'02-1-T', '{FollowerCentralDatabase.Business}', N'Transfer', 8, '{FollowerCentralDatabase.OtherBranch}', N'Shop2',
                     '{otherStation}', 1, N'كاونتر 1', '{otherStation}', NEWID(), '{FollowerCentralDatabase.User}', N'x', SYSUTCDATETIME(),
                     '{FollowerCentralDatabase.Branch}', N'Shop1', '{XtraPOS.Api.Sales.CashTransferRules.PointId(FollowerCentralDatabase.Branch, FollowerCentralDatabase.PosNumber)}',
                     {FollowerCentralDatabase.PosNumber}, N'نقطة تابعة 7', N'Pending', SYSUTCDATETIME(), SYSUTCDATETIME());
                 """);
            Assert.Contains("incoming = 1", (await transfers.SummaryAsync(actor, CancellationToken.None)).ToString(), StringComparison.Ordinal);
            await transfers.AcceptAsync(actor, incoming, CancellationToken.None);
            Assert.Equal(-27m, await sessions.PreviewExpectedCashAsync(actor, CancellationToken.None));

            // العد: صفر معدود مقابل −35 متوقع ← فارق، ثم العد الثاني بتبرير.
            var first = await drawer.SubmitAsync(actor, null, [], null, CancellationToken.None);
            var firstId = (Guid?)first.GetType().GetProperty("countId")!.GetValue(first);
            await drawer.SubmitAsync(actor, firstId, [], "فرق تجربة", CancellationToken.None);
        });

        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashExpenses WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashBudgets WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashTransfers WHERE Status = N'Pending' AND RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashTransfers WHERE Status = N'Accepted' AND RelayedAt IS NOT NULL;"));
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashDrawerCounts WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.EmployeeCashErrors;"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));
    }

    internal static SyncEndpointStore Endpoints(FollowerCentralDatabase central)
    {
        var protection = new EphemeralDataProtectionProvider();
        return new SyncEndpointStore(central.Connections, protection, new CentralConnectionFileStore(protection, Path.GetTempPath()), new TestHost());
    }

    private sealed class TestHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "XtraPOS.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
