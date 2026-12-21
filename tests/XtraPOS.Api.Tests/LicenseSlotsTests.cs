using XtraPOS.Api.Devices;
using XtraPOS.Api.Platform;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>المالك 21 ديسمبر 2026: الجهاز غير مكتمل الإعداد والمفصول لا يحجزان مكاناً في الترخيص.</summary>
public sealed class LicenseSlotsTests
{
    private static CentralSlotFacts Phone(string? status = "Active", bool active = true, bool loggedIn = true) => new(status, active, loggedIn, true);

    [Fact]
    public void PairedDeviceWaitsForItsFirstLogin() =>
        Assert.Equal(LicenseSlots.Pending, LicenseSlots.Next(LicenseSlots.Pending, Phone(loggedIn: false)));

    [Fact]
    public void WorkingDeviceKeepsItsSlotEvenWithoutARecordedLogin() =>
        Assert.Equal(LicenseSlots.Used, LicenseSlots.Next(LicenseSlots.Used, Phone(loggedIn: false)));

    [Theory]
    [InlineData(LicenseSlots.Used)]
    [InlineData(LicenseSlots.Pending)]
    public void DisconnectedDeviceFreesItsSlot(string state)
    {
        Assert.Equal(LicenseSlots.Stopped, LicenseSlots.Next(state, Phone("Stopped")));
        // حاسوب فرع بقاعدة خاصة: في السجل وحده.
        Assert.Equal(LicenseSlots.Stopped, LicenseSlots.Next(state, new CentralSlotFacts("Stopped", null, true, true)));
    }

    [Fact]
    public void ReleasedOrVanishedDeviceFreesItsSlot()
    {
        Assert.Equal(LicenseSlots.Removed, LicenseSlots.Next(LicenseSlots.Used, Phone(null, active: false)));
        Assert.Equal(LicenseSlots.Removed, LicenseSlots.Next(LicenseSlots.Used, new CentralSlotFacts(null, null, false, false)));
    }

    [Fact]
    public void MainBranchComputerOutsideTheRegistryKeepsItsSlot() =>
        Assert.Equal(LicenseSlots.Used, LicenseSlots.Next(LicenseSlots.Used, new CentralSlotFacts(null, null, true, true)));

    [Fact]
    public void ResumedDeviceCountsAgainUnlessNobodyEverLoggedIn()
    {
        Assert.Equal(LicenseSlots.Used, LicenseSlots.Next(LicenseSlots.Stopped, Phone()));
        Assert.Equal(LicenseSlots.Used, LicenseSlots.Next(LicenseSlots.Stopped, new CentralSlotFacts("Active", null, true, true)));
        Assert.Equal(LicenseSlots.Pending, LicenseSlots.Next(LicenseSlots.Stopped, Phone(loggedIn: false)));
    }

    [Fact]
    public void SlotMigrationIsEmbeddedAndKeepsExistingDevicesCounted()
    {
        using var stream = typeof(PlatformDatabase).Assembly.GetManifestResourceStream("XtraPOS.Api.Platform.Migrations.004_DeviceSlots.sql");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        Assert.Contains("DEFAULT (N'Used')", reader.ReadToEnd());
    }

    [Fact]
    public void ActivityMeansTheSetupWasCompleted()
    {
        var row = new DeviceAdminRow(3, "موبايل 3", Guid.NewGuid(), null, "Phone", "iOS", false, false, null, null, null, SetupPending: true);
        Assert.True(DeviceAdminService.WithActivity(row, null).SetupPending);
        Assert.False(DeviceAdminService.WithActivity(row, [new DeviceAdminWorker("علي", DateTime.UtcNow, 2)]).SetupPending);
    }
}
