using XtraPOS.Api.Wifi;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CustomerWifiRulesTests
{
    [Fact]
    public void CleansTheNetworkAndChecksThePassword()
    {
        var wifi = CustomerWifiRules.Clean(new CustomerWifiRequest("  Shop-WiFi ", "12345678", "wpa", true));
        Assert.Equal(new CustomerWifiSettings("Shop-WiFi", "12345678", "WPA", true), wifi);
        Assert.Throws<CustomerWifiException>(() => CustomerWifiRules.Clean(new CustomerWifiRequest("", "12345678", "WPA", true)));
        Assert.Throws<CustomerWifiException>(() => CustomerWifiRules.Clean(new CustomerWifiRequest("Shop", "123", "WPA", true)));
        Assert.Equal("", CustomerWifiRules.Clean(new CustomerWifiRequest("Open", "ignored", "nopass", false)).Password);
    }

    [Fact]
    public void ReadsNetworkNamesFromNetsh()
    {
        const string output = "Interface name : Wi-Fi\r\nThere are 3 networks currently visible.\r\n\r\nSSID 1 : Shop-WiFi\r\n    Network type : Infrastructure\r\n    Authentication : WPA2-Personal\r\nSSID 2 : \r\nSSID 3 : Home 5G\r\nSSID 4 : Shop-WiFi\r\n";
        Assert.Equal(new[] { "Shop-WiFi", "Home 5G" }, CustomerWifiRules.ParseNetworks(output));
    }
}
