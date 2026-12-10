using System.Xml.Linq;
using XtraPOS.Api.Setup;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class BranchServiceRemovalTests
{
    private static readonly XNamespace Task = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void Reset_task_runs_as_system_and_also_on_battery()
    {
        var xml = BranchServiceRemoval.BuildTaskXml(@"C:\ProgramData\XtraPOS\reset-branch.ps1");
        var document = XDocument.Parse(xml);
        var settings = document.Root!.Element(Task + "Settings")!;

        Assert.Equal("false", settings.Element(Task + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", settings.Element(Task + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("S-1-5-18", document.Descendants(Task + "UserId").Single().Value);
        Assert.Equal("powershell.exe", document.Descendants(Task + "Command").Single().Value);
        Assert.Contains("-File \"C:\\ProgramData\\XtraPOS\\reset-branch.ps1\"", document.Descendants(Task + "Arguments").Single().Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Reset_script_logs_first_then_removes_the_service_and_folder()
    {
        var script = BranchServiceRemoval.BuildScript(@"C:\Program Files\XtraPOS\BranchAgent", @"C:\ProgramData\XtraPOS\reset-branch.log");

        Assert.StartsWith("$ErrorActionPreference", script, StringComparison.Ordinal);
        Assert.True(script.IndexOf("Note 'reset started'", StringComparison.Ordinal) < script.IndexOf("sc.exe stop", StringComparison.Ordinal));
        Assert.Contains("sc.exe delete XtraPOSBranchAgent", script, StringComparison.Ordinal);
        Assert.Contains("$install = 'C:\\Program Files\\XtraPOS\\BranchAgent'", script, StringComparison.Ordinal);
        Assert.Contains("$log = 'C:\\ProgramData\\XtraPOS\\reset-branch.log'", script, StringComparison.Ordinal);
    }
}
