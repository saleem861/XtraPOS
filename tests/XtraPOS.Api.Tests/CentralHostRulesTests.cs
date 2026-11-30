using Microsoft.Extensions.Configuration;
using XtraPOS.Api.CentralHost;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CentralHostRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Central_address_is_https_origin_without_path()
    {
        Assert.Equal("https://pos.sharbelfashion.com", CentralHostRules.NormalizeOrigin(" https://POS.sharbelfashion.com/ "));
        Assert.Equal("https://pos.sharbelfashion.com", CentralHostRules.NormalizeOrigin("pos.sharbelfashion.com"));
        Assert.Equal("https://pos.example.com:8443", CentralHostRules.NormalizeOrigin("https://pos.example.com:8443"));
        Assert.Equal("http://localhost:5090", CentralHostRules.NormalizeOrigin("http://localhost:5090"));
        Assert.Null(CentralHostRules.NormalizeOrigin("http://pos.sharbelfashion.com"));
        Assert.Null(CentralHostRules.NormalizeOrigin("https://pos.sharbelfashion.com/app"));
        Assert.Null(CentralHostRules.NormalizeOrigin("https://pos.sharbelfashion.com/?x=1"));
        Assert.Null(CentralHostRules.NormalizeOrigin("ftp://pos.sharbelfashion.com"));
        Assert.Null(CentralHostRules.NormalizeOrigin(""));
    }

    [Fact]
    public void Central_database_name_is_a_user_variable_but_never_a_branch_database()
    {
        Assert.True(CentralHostRules.IsAcceptableDatabaseName("XtraPOS_Central"));
        Assert.True(CentralHostRules.IsAcceptableDatabaseName("SharbelCentral"));
        Assert.False(CentralHostRules.IsAcceptableDatabaseName("XtraPOS_Branch"));
        Assert.False(CentralHostRules.IsAcceptableDatabaseName("XtraPOS_Branch_01"));
        Assert.False(CentralHostRules.IsAcceptableDatabaseName("bad name; drop"));
        Assert.False(CentralHostRules.IsAcceptableDatabaseName(""));
    }

    [Fact]
    public void Setup_token_must_match_exactly()
    {
        var token = CentralHostRules.NewToken();
        Assert.True(token.Length >= 30);
        Assert.True(CentralHostRules.TokenMatches(token, " " + token + " "));
        Assert.False(CentralHostRules.TokenMatches(token, token + "x"));
        Assert.False(CentralHostRules.TokenMatches(token, ""));
        Assert.False(CentralHostRules.TokenMatches("", ""));
    }

    [Fact]
    public void Device_name_defaults_to_the_new_pos_number()
    {
        Assert.Equal("موبايل 7", CentralHostRules.NormalizeDeviceName("  ", 7));
        Assert.Equal("موبايل سليم", CentralHostRules.NormalizeDeviceName(" موبايل سليم ", 7));
        Assert.Null(CentralHostRules.NormalizeDeviceName(new string('x', 151), 7));
        Assert.Equal("Android", CentralHostRules.NormalizePlatform("android"));
        Assert.Equal("iOS", CentralHostRules.NormalizePlatform("IOS"));
        Assert.Equal("Other", CentralHostRules.NormalizePlatform(null));
    }

    [Fact]
    public void Duplicate_branch_names_show_once_choosing_the_live_row()
    {
        var business = Guid.NewGuid();
        var stale = new HostBranch(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Labtop", "Branch", business, "شربل", null, Now.AddDays(-5));
        var live = new HostBranch(Guid.Parse("00000000-0000-0000-0000-000000000002"), "Labtop", "Branch", business, "شربل", null, Now);
        var never = new HostBranch(Guid.Parse("00000000-0000-0000-0000-000000000003"), "labtop ", "Branch", business, "شربل", null, null);
        var asus = new HostBranch(Guid.NewGuid(), "Asus", "Branch", business, "شربل", null, null);

        var result = CentralHostRules.DistinctBranches([stale, never, asus, live]);

        Assert.Equal(2, result.Count);
        Assert.Equal(live.BranchId, result.Single(branch => branch.BranchName == "Labtop").BranchId);
        Assert.Contains(result, branch => branch.BranchId == asus.BranchId);
    }

    [Fact]
    public void Five_wrong_passwords_block_for_five_minutes()
    {
        var throttle = new CentralHostThrottle();
        var key = CentralHostThrottle.Key("manager", "10.0.0.1");
        for (var attempt = 0; attempt < 4; attempt++) throttle.Fail(key, Now);
        Assert.False(throttle.IsBlocked(key, Now));
        throttle.Fail(key, Now);
        Assert.True(throttle.IsBlocked(key, Now.AddMinutes(4)));
        Assert.False(throttle.IsBlocked(key, Now.AddMinutes(6)));
        throttle.Fail(key, Now);
        throttle.Succeed(key);
        Assert.False(throttle.IsBlocked(key, Now));
    }

    [Fact]
    public void Mode_comes_from_the_argument_or_configuration()
    {
        var empty = new ConfigurationBuilder().Build();
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [CentralHostMode.ConfigurationKey] = "centralhost" })
            .Build();
        Assert.True(CentralHostMode.IsRequested(["--central-host"], empty));
        Assert.True(CentralHostMode.IsRequested([], configured));
        Assert.False(CentralHostMode.IsRequested([], empty));
    }
}
