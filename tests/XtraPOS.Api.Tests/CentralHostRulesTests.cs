using Microsoft.Extensions.Configuration;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Configuration;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CentralHostRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Central_address_is_https_origin_without_path()
    {
        Assert.Equal("https://app.xtrapos.uk", CentralHostRules.NormalizeOrigin(" https://APP.xtrapos.uk/ "));
        Assert.Equal("https://app.xtrapos.uk", CentralHostRules.NormalizeOrigin("app.xtrapos.uk"));
        Assert.Equal("https://pos.example.com:8443", CentralHostRules.NormalizeOrigin("https://pos.example.com:8443"));
        Assert.Equal("http://localhost:5090", CentralHostRules.NormalizeOrigin("http://localhost:5090"));
        Assert.Null(CentralHostRules.NormalizeOrigin("http://app.xtrapos.uk"));
        Assert.Null(CentralHostRules.NormalizeOrigin("https://app.xtrapos.uk/app"));
        Assert.Null(CentralHostRules.NormalizeOrigin("https://app.xtrapos.uk/?x=1"));
        Assert.Null(CentralHostRules.NormalizeOrigin("ftp://app.xtrapos.uk"));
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

    [Fact]
    public void The_installer_follows_the_site_it_was_downloaded_from()
    {
        const string real = "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://app.xtrapos.uk/\r\nHostUrl=https://app.xtrapos.uk/downloads/XtraPOS-BranchAgent-Setup.exe\r\n";
        const string test = "[ZoneTransfer]\nZoneId=3\nHostUrl=https://test-pos.sharbelfashion.com/downloads/XtraPOS-BranchAgent-Setup.exe\n";
        const string cdn = "[ZoneTransfer]\nZoneId=3\nReferrerUrl=https://APP.xtrapos.uk/setup\nHostUrl=https://cdn.example.com/file.exe\n";
        Assert.Equal("https://app.xtrapos.uk", HostedSite.OriginFromZoneIdentifier(real));
        Assert.Equal("https://test-pos.sharbelfashion.com", HostedSite.OriginFromZoneIdentifier(test));
        Assert.Equal("https://app.xtrapos.uk", HostedSite.OriginFromZoneIdentifier(cdn));
        Assert.Null(HostedSite.OriginFromZoneIdentifier("[ZoneTransfer]\nHostUrl=https://evil.example.com/x.exe"));
        Assert.Null(HostedSite.OriginFromZoneIdentifier(null));
        Assert.Null(HostedSite.KnownOrigin("http://app.xtrapos.uk"));
        Assert.Null(HostedSite.KnownOrigin("https://app.xtrapos.uk:8443"));
        Assert.True(HostedSite.IsKnownHost("APP.xtrapos.uk"));
        Assert.False(HostedSite.IsKnownHost("xtrapos.uk"));
    }

    [Fact]
    public void The_new_real_site_is_known_and_the_old_address_still_works()
    {
        Assert.Equal("https://app.vellpos.com", HostedSite.RealOrigin);
        Assert.True(HostedSite.IsKnownHost("app.vellpos.com"));
        Assert.True(HostedSite.IsKnownHost("app.xtrapos.uk"));
        Assert.False(HostedSite.IsKnownHost("vellpos.com"));
        Assert.Equal("https://app.vellpos.com", HostedSite.OriginFromZoneIdentifier(
            "[ZoneTransfer]\nHostUrl=https://app.vellpos.com/downloads/XtraPOS-BranchAgent-Setup.exe\n"));
    }
    [Fact]
    public void Follower_computer_keeps_the_point_number_the_manager_chose()
    {
        int[] used = [1, 2, 3, 7];
        Assert.Null(CentralHostRules.PointNumberProblem(null, used));
        Assert.Null(CentralHostRules.PointNumberProblem(5, used));
        Assert.Equal("رقم النقطة 3 مستخدم. الرقم المتاح هو 4.", CentralHostRules.PointNumberProblem(3, used));
        Assert.NotNull(CentralHostRules.PointNumberProblem(0, used));
        Assert.Equal("Windows", CentralHostRules.NormalizePlatform("windows"));
        Assert.True(CentralHostRules.IsComputer("Windows"));
        Assert.False(CentralHostRules.IsComputer(CentralHostRules.NormalizePlatform("android")));
    }

    [Fact]
    public void Follower_branch_list_has_no_repeated_names()
    {
        var business = Guid.NewGuid();
        var rows = new[]
        {
            new HostBranch(Guid.NewGuid(), "Shop2", "Retail", business, "SW", null, null),
            new HostBranch(Guid.NewGuid(), "shop2 ", "Retail", business, "SW", null, Now),
            new HostBranch(Guid.NewGuid(), "Shop1P2", "Retail", business, "SW", null, null),
        };
        var distinct = CentralHostRules.DistinctBranches(rows);
        Assert.Equal(2, distinct.Count);
        Assert.Equal(rows[1].BranchId, distinct.Single(row => row.BranchName.Trim().Equals("shop2", StringComparison.OrdinalIgnoreCase)).BranchId);
    }
}
