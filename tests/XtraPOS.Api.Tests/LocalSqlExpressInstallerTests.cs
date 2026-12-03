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
}
