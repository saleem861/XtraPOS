using System.Xml.Linq;
using XtraPOS.Api.Endpoints;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class DeviceResetTaskTests
{
    private static readonly XNamespace Task = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void ResetTaskStartsOnBatteryPower()
    {
        var xml = XDocument.Parse(ApiEndpoints.ResetTaskXml(@"C:\ProgramData\XtraPOS\reset-branch.ps1"));
        var settings = xml.Root!.Element(Task + "Settings")!;

        Assert.Equal("false", settings.Element(Task + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", settings.Element(Task + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("S-1-5-18", xml.Descendants(Task + "UserId").Single().Value);
    }

    [Fact]
    public void ResetTaskRunsTheScriptQuoted()
    {
        var xml = XDocument.Parse(ApiEndpoints.ResetTaskXml(@"C:\Program Data\XtraPOS\reset-branch.ps1"));
        var arguments = xml.Descendants(Task + "Arguments").Single().Value;

        Assert.Equal("powershell.exe", xml.Descendants(Task + "Command").Single().Value);
        Assert.EndsWith("-File \"C:\\Program Data\\XtraPOS\\reset-branch.ps1\"", arguments);
    }
}
