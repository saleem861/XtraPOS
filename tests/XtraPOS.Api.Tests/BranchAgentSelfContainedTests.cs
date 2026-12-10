using XtraPOS.Api.Setup;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// 10 Dec 2026: a new device with only .NET 10 could not start the branch service (it needed ASP.NET Core 8),
/// and the installer only said "تعذر تشغيل الخدمة بعد التثبيت". The service and installer now ship self-contained,
/// and a failed start shows the reason Windows logged.
/// </summary>
public sealed class BranchAgentSelfContainedTests
{
    private const string MissingFrameworkLog = """
        Application: XtraPOS.Api.exe
        Path: C:\Program Files\XtraPOS\BranchAgent\XtraPOS.Api.exe
        Message: You must install or update .NET to run this application.
        Framework: 'Microsoft.AspNetCore.App', version '8.0.0' (x64)
        """;

    [Fact]
    public void Missing_dotnet_is_named_in_the_installer_message()
    {
        var message = BranchAgentStartFailure.Describe(BranchAgentStartFailure.ServiceStartTimeout, MissingFrameworkLog);
        Assert.True(BranchAgentStartFailure.MissingDotnet(MissingFrameworkLog));
        Assert.Contains("مكتبات .NET", message, StringComparison.Ordinal);
        Assert.Contains("1053", message, StringComparison.Ordinal);
        Assert.Contains("Microsoft.AspNetCore.App", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Timeout_without_a_logged_reason_still_explains_the_code()
    {
        var message = BranchAgentStartFailure.Describe(BranchAgentStartFailure.ServiceStartTimeout, "");
        Assert.False(BranchAgentStartFailure.MissingDotnet(""));
        Assert.Contains("30 ثانية", message, StringComparison.Ordinal);
        Assert.Contains("1053", message, StringComparison.Ordinal);
        Assert.DoesNotContain("سجّله ويندوز", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Started_but_silent_service_says_so_and_long_logs_are_cut()
    {
        var message = BranchAgentStartFailure.Describe(0, new string('x', 5000));
        Assert.Contains("لم تبدأ الاستماع", message, StringComparison.Ordinal);
        Assert.DoesNotContain("رمز الخطأ", message, StringComparison.Ordinal);
        Assert.True(message.Length < 2000);
    }

    [Fact]
    public void Branch_agent_package_and_installer_are_published_self_contained()
    {
        var root = FindRoot();
        foreach (var script in new[] { Path.Combine("scripts", "publish-branch-release.ps1"), Path.Combine("deploy", "Deploy-StagingDirect.ps1") })
        {
            var text = File.ReadAllText(Path.Combine(root, script));
            Assert.DoesNotContain("--self-contained false", text, StringComparison.Ordinal);
            Assert.Contains("hostfxr.dll", text, StringComparison.Ordinal);
        }

        var setup = File.ReadAllText(Path.Combine(root, "src", "XtraPOS.BranchAgent.Setup", "XtraPOS.BranchAgent.Setup.csproj"));
        Assert.Contains("<SelfContained>true</SelfContained>", setup, StringComparison.Ordinal);
        Assert.Contains("BranchAgentStartFailure.cs", setup, StringComparison.Ordinal);
    }

    [Fact]
    public void Installer_sets_up_the_updater_before_starting_the_service()
    {
        // 10 Dec 2026: Shop2's service start failed, so the updater was never installed and
        // «تحديث التطبيق» could not send its request after the service was fixed.
        var program = File.ReadAllText(Path.Combine(FindRoot(), "src", "XtraPOS.BranchAgent.Setup", "Program.cs"));
        var updater = program.IndexOf("var updater = InstallUpdater();", StringComparison.Ordinal);
        var start = program.IndexOf("StartService();", StringComparison.Ordinal);
        Assert.True(updater > 0, "The installer no longer installs the updater.");
        Assert.True(updater < start, "The updater must be installed before the service is started.");
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "XtraPOS.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
