using Microsoft.AspNetCore.Http;
using XtraPOS.Api.Platform;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class LicenseGateRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 11);

    private static LocalLicenseFile File(string? status = "Active", DateOnly? expires = null, DateTime? verified = null) => new()
    {
        CompanyId = Guid.NewGuid(),
        CompanyName = "شركة",
        Kind = "Standalone",
        CompanyKeyProtected = "x",
        ActivatedAt = Now.AddDays(-30),
        LastStatus = status,
        ExpiresAt = expires,
        LastVerifiedAt = verified ?? Now.AddHours(-1),
    };

    private static LicenseGateStatus Evaluate(LocalLicenseFile? file, string mode = LicenseGateRules.ModeEnforced, bool readable = true, bool enforced = true) =>
        LicenseGateRules.Evaluate(new LicenseGateInput(enforced, mode, file, readable, Now, Today));

    [Fact]
    public void NotEnforcedNeverBlocks() =>
        Assert.False(Evaluate(null, enforced: false).Blocked);

    [Fact]
    public void NewInstallWithoutLicenseIsBlocked()
    {
        var status = Evaluate(null);
        Assert.True(status.Blocked);
        Assert.Equal(LicenseGateRules.StateNotActivated, status.State);
    }

    [Fact]
    public void LiveDeviceFromBeforeTheGateKeepsWorking()
    {
        var status = Evaluate(null, LicenseGateRules.ModeLegacy);
        Assert.False(status.Blocked);
        Assert.Equal(LicenseGateRules.StateLegacy, status.State);
    }

    [Fact]
    public void LegacyDeviceIsEnforcedOnceActivated() =>
        Assert.True(Evaluate(File("Suspended"), LicenseGateRules.ModeLegacy).Blocked);

    [Fact]
    public void ActiveLicenseRuns()
    {
        var status = Evaluate(File());
        Assert.False(status.Blocked);
        Assert.Equal(LicenseGateRules.StateLicensed, status.State);
    }

    [Theory]
    [InlineData("Suspended", LicenseGateRules.StateSuspended)]
    [InlineData("Expired", LicenseGateRules.StateExpired)]
    [InlineData("Revoked", LicenseGateRules.StateRevoked)]
    public void SiteStatusBlocks(string status, string state)
    {
        var result = Evaluate(File(status));
        Assert.True(result.Blocked);
        Assert.Equal(state, result.State);
    }

    [Fact]
    public void ExpiryDateStopsOfflineTheDayAfter()
    {
        Assert.False(Evaluate(File(expires: Today)).Blocked);
        Assert.Equal(LicenseGateRules.StateExpired, Evaluate(File(expires: Today.AddDays(-1))).State);
    }

    [Fact]
    public void SevenDaysWithoutCheckBlocks()
    {
        Assert.False(Evaluate(File(verified: Now.AddDays(-6.9))).Blocked);
        Assert.Equal(LicenseGateRules.StateOffline, Evaluate(File(verified: Now.AddDays(-7.1))).State);
    }

    [Fact]
    public void ClockMovedBackBlocks() =>
        Assert.Equal(LicenseGateRules.StateClock, Evaluate(File(verified: Now.AddHours(3))).State);

    [Fact]
    public void FileCopiedFromAnotherComputerBlocks() =>
        Assert.Equal(LicenseGateRules.StateInvalid, Evaluate(File(), readable: false).State);

    [Theory]
    [InlineData("/api/auth/login", true)]
    [InlineData("/api/setup/status", true)]
    [InlineData("/api/license/local/activate", true)]
    [InlineData("/api/license-gate", true)]
    [InlineData("/api/device/reset", true)]
    [InlineData("/api/local-update", true)]
    [InlineData("/", true)]
    [InlineData("/assets/index.js", true)]
    [InlineData("/api/pos/sales", false)]
    [InlineData("/api/items", false)]
    [InlineData("/api/inventory/counts", false)]
    [InlineData("/api/devices/register", false)]
    [InlineData("/api/sync/status", false)]
    [InlineData("/api/licensee", false)]
    public void OnlyLoginSetupLicenseAndUpdateStayOpen(string path, bool allowed) =>
        Assert.Equal(allowed, LicenseGateRules.IsAllowedWhenBlocked(new PathString(path)));

    [Fact]
    public void ModeIsDecidedOnce()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("license-gate-").FullName, "license-gate.json");
        Assert.Equal(LicenseGateRules.ModeLegacy, LicenseGateMarker.Ensure(path, alreadyConfigured: true, hasLicenseFile: false));
        Assert.Equal(LicenseGateRules.ModeLegacy, LicenseGateMarker.Ensure(path, alreadyConfigured: false, hasLicenseFile: false));

        var fresh = Path.Combine(Directory.CreateTempSubdirectory("license-gate-").FullName, "license-gate.json");
        Assert.Equal(LicenseGateRules.ModeEnforced, LicenseGateMarker.Ensure(fresh, alreadyConfigured: false, hasLicenseFile: false));
        Assert.Equal(LicenseGateRules.ModeEnforced, LicenseGateMarker.Ensure(fresh, alreadyConfigured: true, hasLicenseFile: false));
    }

    [Fact]
    public void ConfiguredDeviceWithLicenseIsEnforced() =>
        Assert.Equal(LicenseGateRules.ModeEnforced, LicenseGateRules.DecideMode(alreadyConfigured: true, hasLicenseFile: true));
}

public sealed class UnlicensedSetupRulesTests
{
    [Theory]
    [InlineData("XL-AAAA-BBBB-CC", "Standalone", "", true)]
    [InlineData("", "CentralManagement", "existing", true)]
    [InlineData(null, "centralmanagement", null, true)]
    [InlineData("", "Standalone", "", false)]
    [InlineData(null, null, null, false)]
    [InlineData("", "CentralManagement", "create", false)]
    public void NewCompanyNeedsALicenseCode(string? code, string? mode, string? action, bool allowed) =>
        Assert.Equal(allowed, XtraPOS.Api.Platform.PlatformRules.UnlicensedSetupProblem(code, mode, action) is null);
}
