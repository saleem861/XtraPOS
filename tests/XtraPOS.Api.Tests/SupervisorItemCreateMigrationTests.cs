using Xunit;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;

namespace XtraPOS.Api.Tests;

public sealed class SupervisorItemCreateMigrationTests
{
    [Fact]
    public void SupervisorGetsAddAndDeactivateItemOnBranchAndCentral()
    {
        Assert.Equal("078_SupervisorItemCreate", MigrationRunner.SupervisorItemCreateMigrationId);
        Assert.Equal("072_CentralSupervisorItemCreate", CentralMigrationRunner.SupervisorItemCreateMigrationId);
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.SupervisorItemCreate.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("N'Items.Create', N'Items.Deactivate'", sql);
        Assert.Contains("role.RoleCode = N'Supervisor'", sql);
        Assert.Contains("NOT EXISTS", sql);
        Assert.DoesNotContain("DELETE", sql);
    }
}
