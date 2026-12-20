using XtraPOS.Api.Setup;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class LocalSqlExpressInstallerTests
{
    [Fact]
    public void SetupArgumentsInstallTheEngineQuietlyWithWindowsLoginOnly()
    {
        var arguments = LocalSqlExpressInstaller.SetupArguments(LocalSqlExpressInstaller.InstanceName);
        Assert.Contains("/Q", arguments);
        Assert.Contains("/ACTION=Install", arguments);
        Assert.Contains("/FEATURES=SQLENGINE", arguments);
        Assert.Contains("/INSTANCENAME=VELLPOS", arguments);
        Assert.Contains("/IACCEPTSQLSERVERLICENSETERMS", arguments);
        Assert.Contains("\"NT AUTHORITY\\SYSTEM\"", arguments);
        Assert.Contains("/TCPENABLED=0", arguments);
        Assert.DoesNotContain("SAPWD", arguments);
        Assert.DoesNotContain("SECURITYMODE", arguments);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3010, true)]
    [InlineData(1, false)]
    [InlineData(-2068052377, false)]
    public void SuccessCodes(int code, bool success) => Assert.Equal(success, LocalSqlExpressInstaller.IsSuccessExitCode(code));

    [Theory]
    [InlineData("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", true)]
    [InlineData("CN=Evil Corp, O=Microsoft Corporation", false)]
    [InlineData("INVALID:HashMismatch", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyMicrosoftSignedFilesRun(string? subject, bool allowed) =>
        Assert.Equal(allowed, LocalSqlExpressInstaller.IsMicrosoftSigner(subject));

    [Fact]
    public void LocalInstancesPutXtraPosFirstAndSkipAMissingDefaultInstance()
    {
        Assert.Equal(
            new[] { @"localhost\VELLPOS", @"localhost\SQLEXPRESS" },
            BranchAgentRules.OrderLocalInstances(["SQLEXPRESS", "VELLPOS"], "VELLPOS"));
        Assert.Equal(
            new[] { @"localhost\VELLPOS", "localhost", @"localhost\SQLEXPRESS" },
            BranchAgentRules.OrderLocalInstances(["MSSQLSERVER", "SQLEXPRESS", "VELLPOS"], "VELLPOS"));
        Assert.Equal(new[] { "localhost" }, BranchAgentRules.OrderLocalInstances(["MSSQLSERVER"], "VELLPOS"));
        Assert.Empty(BranchAgentRules.OrderLocalInstances([], "VELLPOS"));
    }

    [Fact]
    public void InstallStateKnowsWhenItIsRunning()
    {
        Assert.True(new LocalSqlInstallState(LocalSqlInstallState.Downloading, null, null).Running);
        Assert.True(new LocalSqlInstallState(LocalSqlInstallState.Installing, null, null).Running);
        Assert.False(new LocalSqlInstallState(LocalSqlInstallState.Failed, null, null).Running);
        Assert.False(new LocalSqlInstallState(LocalSqlInstallState.Done, null, null).Running);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(1, 1, 5)]
    [InlineData(2, 0, 5)]
    [InlineData(2, 0.5, 27)]
    [InlineData(2, 1, 50)]
    [InlineData(3, 0.5, 55)]
    [InlineData(4, 0, 60)]
    [InlineData(4, 1, 99)]
    [InlineData(2, 3, 50)]
    [InlineData(2, -1, 5)]
    public void OverallPercentFollowsEachStepAndNeverReaches100BeforeTheEnd(int step, double fraction, int percent) =>
        Assert.Equal(percent, LocalSqlExpressInstaller.OverallPercent(step, fraction));

    [Fact]
    public void TimeEstimateGrowsButNeverFinishesAStep()
    {
        var typical = TimeSpan.FromMinutes(8);
        Assert.Equal(0, LocalSqlExpressInstaller.TimeFraction(TimeSpan.Zero, typical));
        var early = LocalSqlExpressInstaller.TimeFraction(TimeSpan.FromMinutes(2), typical);
        var later = LocalSqlExpressInstaller.TimeFraction(TimeSpan.FromMinutes(6), typical);
        Assert.InRange(early, 0.1, 0.5);
        Assert.True(later > early);
        Assert.Equal(0.95, LocalSqlExpressInstaller.TimeFraction(TimeSpan.FromHours(3), typical));
    }

    [Fact]
    public void DownloadMessageShowsMegabytes() =>
        Assert.Equal("120 من 270 ميغابايت", LocalSqlExpressInstaller.Megabytes(120L * 1024 * 1024, LocalSqlExpressInstaller.ExpectedPackageBytes));

    [Fact]
    public void MarkReadyDoesNothingWhenNoInstallIsRunning()
    {
        var installer = new LocalSqlExpressInstaller();
        installer.MarkReady();
        Assert.Equal(LocalSqlInstallState.Idle, installer.State.State);
    }

    [Fact]
    public void ReadsThePhysicalSectorSizeFromFsutil()
    {
        const string output = """
            LogicalBytesPerSector :                                 512
            PhysicalBytesPerSectorForAtomicity :                    16384
            PhysicalBytesPerSectorForPerformance :                  16384
            FileSystemEffectivePhysicalBytesPerSectorForAtomicity : 4096
            Device Alignment :                                      Aligned (0x000)
            """;
        Assert.Equal(16384, LocalSqlExpressInstaller.PhysicalSectorBytes(output));
        Assert.Equal(4096, LocalSqlExpressInstaller.PhysicalSectorBytes("PhysicalBytesPerSectorForAtomicity : 4096\r\nPhysicalBytesPerSectorForPerformance : 4096\r\n"));
        Assert.Null(LocalSqlExpressInstaller.PhysicalSectorBytes(""));
        Assert.Null(LocalSqlExpressInstaller.PhysicalSectorBytes("Error: Access is denied."));
    }

    [Theory]
    [InlineData(512, false)]
    [InlineData(4096, false)]
    [InlineData(8192, true)]
    [InlineData(16384, true)]
    [InlineData(null, false)]
    public void OnlySectorsAbove4KbNeedTheWindowsSetting(int? bytes, bool unsupported) =>
        Assert.Equal(unsupported, LocalSqlExpressInstaller.SectorSizeUnsupported(bytes));
}
