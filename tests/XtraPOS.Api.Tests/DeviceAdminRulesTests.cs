using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Devices;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class DeviceAdminRulesTests
{
    private static readonly Guid Branch = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static DeviceAdminRow Row(DeviceAdminWorker? lastLogin = null, DateTime? seen = null) =>
        new(5, "موبايل 5", Branch, "المقاطعة", "Phone", "Android", false, false, seen, lastLogin, null);

    [Fact]
    public void Activity_TopIsMostSales_LastIsNewestOfLoginAndSale()
    {
        var older = new DateTime(2026, 12, 15, 8, 0, 0, DateTimeKind.Utc);
        var newer = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
        var workers = new[]
        {
            new DeviceAdminWorker("سامي", older, 40),
            new DeviceAdminWorker("عبد الله ريان", newer, 3),
        };

        var fromSales = DeviceAdminService.WithActivity(Row(new DeviceAdminWorker("قديم", older.AddDays(-1), 0)), workers);
        Assert.Equal("سامي", fromSales.TopUser!.Name);
        Assert.Equal("عبد الله ريان", fromSales.LastUser!.Name);
        Assert.Equal(newer, fromSales.LastSeenAt);

        var fromLogin = DeviceAdminService.WithActivity(Row(new DeviceAdminWorker("علي", newer.AddHours(1), 0)), workers);
        Assert.Equal("علي", fromLogin.LastUser!.Name);

        var none = DeviceAdminService.WithActivity(Row(), null);
        Assert.Null(none.LastUser);
        Assert.Null(none.TopUser);
    }

    [Fact]
    public void Merge_AddsCountsOfTheSameEmployeeFromCountsAndSales()
    {
        var day = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var counts = new[] { new DeviceAdminWorker("عبد الله ريان", day, 4) };
        var sales = new[] { new DeviceAdminWorker("عبد الله ريان", day.AddDays(1), 138), new DeviceAdminWorker("سليم", day, 210) };
        var merged = DeviceAdminService.Merge(counts, sales)!;
        Assert.Equal(2, merged.Count);
        var abdullah = merged.Single(worker => worker.Name == "عبد الله ريان");
        Assert.Equal(142, abdullah.Sales);
        Assert.Equal(day.AddDays(1), abdullah.At);
        Assert.Same(sales, DeviceAdminService.Merge(null, sales));
        Assert.Same(counts, DeviceAdminService.Merge(counts, []));
    }

    [Theory]
    [InlineData(null, "Computer")]
    [InlineData("Windows", "FollowerComputer")]
    [InlineData("Android", "Phone")]
    [InlineData("iOS", "Phone")]
    public void Kind_FromPlatform(string? platform, string kind) =>
        Assert.Equal(kind, DeviceAdminService.KindOf(platform));

    [Fact]
    public void Name_IsTrimmedAndLimited()
    {
        Assert.Equal("موبايل علي", DeviceAdminService.NormalizeName("  موبايل   علي "));
        Assert.Throws<DeviceAdminException>(() => DeviceAdminService.NormalizeName("   "));
        Assert.Throws<DeviceAdminException>(() => DeviceAdminService.NormalizeName(new string('x', 101)));
    }

    [Fact]
    public void CurrentPoint_MatchesByDeviceOrBranchAndNumber()
    {
        var device = Guid.NewGuid();
        var current = new CurrentPoint(device, Branch, 3);
        Assert.True(current.Matches(9, Guid.NewGuid(), device));
        Assert.True(current.Matches(3, Branch, null));
        Assert.False(current.Matches(3, Guid.NewGuid(), null));
        Assert.False(current.Matches(5, Branch, Guid.NewGuid()));
    }

    [Fact]
    public void Migration_AllowsStoppedAndAddsLastPhoneUser()
    {
        using var stream = typeof(DeviceAdminService).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.074_CentralDeviceAdmin.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("CHECK (Status IN (N'Active', N'Revoked', N'Stopped'))", sql);
        Assert.Contains("ADD LastUserID uniqueidentifier NULL", sql);
        Assert.Contains("ADD LastLoginAt datetime2(0) NULL", sql);
        Assert.Equal("074_CentralDeviceAdmin", CentralMigrationRunner.DeviceAdminMigrationId);
    }

    [Fact]
    public void DeviceAdmin_RunsOnCentralFromFollowers()
    {
        Assert.True(CentralFollowerRoute.IsSalePath("/api/device-admin"));
        Assert.True(CentralFollowerRoute.IsSalePath("/api/device-admin/5/stop"));
    }

    [Theory]
    [InlineData("System.Administer", null, true)]
    [InlineData("Devices.ConfigureCurrent", null, true)]
    [InlineData("Devices.ManageAll", null, true)]
    [InlineData(null, "Supervisor", true)]
    [InlineData("Sales.Create", "Cashier", false)]
    public void RenameCurrent_ForAdminsSupervisorsAndDeviceConfigurers(string? permission, string? role, bool allowed)
    {
        var user = new XtraPOS.Api.Security.CurrentUserResponse
        {
            Permissions = permission is null ? [] : [permission],
            Roles = role is null ? [] : [new XtraPOS.Api.Security.RoleInfo(role, role)],
        };
        Assert.Equal(allowed, XtraPOS.Api.Endpoints.DeviceAdminEndpoints.CanRenameCurrent(user));
    }

    [Fact]
    public void StationRename_NeverTouchesBothTheCounterAndTheFollowerStation()
    {
        var withMobile = DeviceAdminService.StationRenameSql(true);
        Assert.DoesNotContain("IN (@number, @followerNumber)", withMobile);
        Assert.Contains("THEN @followerNumber ELSE @number END", withMobile);
        Assert.EndsWith("StationNumber = @number;", DeviceAdminService.StationRenameSql(false));
    }

    [Fact]
    public void PhoneWithTheSameNumber_DoesNotHideTheBranchMainCounter()
    {
        var phone = Row();
        var counterPc = phone with { Kind = "Computer", Platform = null };
        Assert.False(DeviceAdminService.OwnsMainStation(phone));
        Assert.False(DeviceAdminService.StationActivity(phone));
        Assert.True(DeviceAdminService.OwnsMainStation(counterPc));

        var warehousePc = Guid.NewGuid();
        var phoneDevice = Guid.NewGuid();
        var current = new CurrentPoint(warehousePc, Branch, 1);
        Assert.False(current.Matches(1, Branch, phoneDevice));
        Assert.True(current.Matches(1, Branch, warehousePc));
        Assert.True(current.Matches(1, Branch, null));
    }
}
