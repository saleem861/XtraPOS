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
