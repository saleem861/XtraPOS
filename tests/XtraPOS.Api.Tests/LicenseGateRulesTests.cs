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

public sealed class SignedLicenseGateTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 11);
    private static readonly string Print = new('A', 64);
    private static readonly Guid Company = Guid.NewGuid();

    private static LicenseStatusClaims Claims(string status = "Active", string? print = null, DateOnly? expires = null, DateTime? issued = null, Guid? company = null) =>
        new(company ?? Company, Guid.NewGuid(), print ?? Print, status, expires, issued ?? Now.AddHours(-1));

    private static LocalLicenseFile File() => new() { CompanyId = Company, CompanyName = "شركة", CompanyKeyProtected = "x", LastStatus = "Active", LastVerifiedAt = Now };

    private static LicenseGateStatus Evaluate(LicenseStatusClaims? claims, LocalLicenseFile? file = null, string mode = LicenseGateRules.ModeEnforced) =>
        LicenseGateRules.Evaluate(new LicenseGateInput(true, mode, file, true, Now, Today, SigningEnabled: true, Claims: claims, Fingerprint: Print));

    [Fact]
    public void SignedActiveStatusForThisComputerRuns()
    {
        Assert.False(Evaluate(Claims(), File()).Blocked);
        Assert.False(Evaluate(Claims(), null, LicenseGateRules.ModeLegacy).Blocked);
    }

    [Fact]
    public void UnsignedFilesAreNotEnough()
    {
        Assert.Equal(LicenseGateRules.StateOffline, Evaluate(null, File()).State);
        Assert.Equal(LicenseGateRules.StateNotRegistered, Evaluate(null, null, LicenseGateRules.ModeLegacy).State);
        Assert.Equal(LicenseGateRules.StateNotActivated, Evaluate(null).State);
    }

    [Fact]
    public void StatusCopiedFromAnotherComputerIsRefused() =>
        Assert.Equal(LicenseGateRules.StateDevice, Evaluate(Claims(print: new string('B', 64)), File()).State);

    [Fact]
    public void StatusOfAnotherCompanyIsRefused() =>
        Assert.Equal(LicenseGateRules.StateInvalid, Evaluate(Claims(company: Guid.NewGuid()), File()).State);

    [Theory]
    [InlineData("Suspended", LicenseGateRules.StateSuspended)]
    [InlineData("Expired", LicenseGateRules.StateExpired)]
    [InlineData("DeviceStopped", LicenseGateRules.StateDeviceStopped)]
    [InlineData("DeviceMismatch", LicenseGateRules.StateDevice)]
    [InlineData("DeviceUnknown", LicenseGateRules.StateDevice)]
    [InlineData("Whatever", LicenseGateRules.StateRevoked)]
    public void SignedStatusDecides(string status, string state) =>
        Assert.Equal(state, Evaluate(Claims(status), File()).State);

    [Fact]
    public void SignedTimeDrivesOfflineAndClockRules()
    {
        Assert.Equal(LicenseGateRules.StateOffline, Evaluate(Claims(issued: Now.AddDays(-8)), File()).State);
        Assert.Equal(LicenseGateRules.StateClock, Evaluate(Claims(issued: Now.AddDays(1)), File()).State);
        Assert.Equal(LicenseGateRules.StateExpired, Evaluate(Claims(expires: Today.AddDays(-1)), File()).State);
    }

    [Fact]
    public void PhaseOneComputerRegisteredBySiteRunsWithoutLicenseFile()
    {
        LicenseGateStatus PhaseOne(LicenseStatusClaims? claims) =>
            LicenseGateRules.Evaluate(new LicenseGateInput(true, LicenseGateRules.ModeEnforced, null, false, Now, Today, SigningEnabled: false, Claims: claims, Fingerprint: Print));

        Assert.False(PhaseOne(Claims()).Blocked);
        Assert.Equal(LicenseGateRules.StateNotActivated, PhaseOne(null).State);
        Assert.Equal(LicenseGateRules.StateDevice, PhaseOne(Claims(print: new string('B', 64))).State);
        Assert.Equal(LicenseGateRules.StateSuspended, PhaseOne(Claims("Suspended")).State);
        Assert.Equal(LicenseGateRules.StateDevice, PhaseOne(Claims("DeviceUnknown")).State);
    }

    [Fact]
    public void SignatureRoundTripAndTamperDetection()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var publicPem = key.ExportSubjectPublicKeyInfoPem();
        var claims = Claims("Suspended");
        var signed = LicenseSignature.Sign(claims, key);
        Assert.Equal(claims, LicenseSignature.Verify(signed, publicPem));

        var forged = LicenseSignature.Sign(claims with { Status = "Active", ExpiresAt = null }, System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256));
        Assert.Null(LicenseSignature.Verify(forged, publicPem));
        Assert.Null(LicenseSignature.Verify(signed with { Payload = forged.Payload }, publicPem));
        Assert.Null(LicenseSignature.Verify(new SignedLicenseStatus("###", "###"), publicPem));
        Assert.Null(LicenseSignature.Verify(signed, ""));
    }

    [Fact]
    public void FingerprintIsStableHex()
    {
        Assert.Equal(MachineFingerprint.Current, MachineFingerprint.Current);
        Assert.NotNull(PlatformRules.NormalizeFingerprint(MachineFingerprint.Current));
        Assert.NotEqual(MachineFingerprint.Hash(["a", "b"]), MachineFingerprint.Hash(["a", "c"]));
        Assert.Null(PlatformRules.NormalizeFingerprint("xyz"));
        Assert.Equal(Print, PlatformRules.NormalizeFingerprint(Print.ToLowerInvariant()));
    }
}

/// <summary>
/// المرحلة الأولى من الخطوة C: المفتاح العام في البرنامج فيطلب كل حاسوب حالته الموقّعة ويُسجَّل وتُربط بصمته،
/// لكن البوابة تبقى على قواعد الخطوة A حتى يوافق المالك على المرحلة الثانية (EnforceSigned).
/// </summary>
public sealed class SignedPhaseOneTests
{
    [Fact]
    public void PublicKeyIsSetButSignedEnforcementIsOff()
    {
        Assert.False(string.IsNullOrWhiteSpace(LicenseSignature.PublicKeyPem));
        using var key = System.Security.Cryptography.ECDsa.Create();
        key.ImportFromPem(LicenseSignature.PublicKeyPem);
        Assert.Equal(256, key.KeySize);
        Assert.False(LicenseSignature.EnforceSigned);
    }

    [Fact]
    public async Task LicensedComputerKeepsWorkingWithoutSignedStatusInPhaseOne()
    {
        var root = Path.Combine(Path.GetTempPath(), "xtrapos-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var environment = new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { ContentRootPath = root };
            var store = new LocalLicenseFileStore(environment);
            var protection = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
            await store.WriteAsync(new LocalLicenseFile
            {
                CompanyId = Guid.NewGuid(),
                CompanyName = "شركة",
                CompanyKeyProtected = LocalLicenseService.ProtectKey(protection.CreateProtector(LocalLicenseService.KeyPurpose), "key"),
                LastStatus = "Active",
                LastVerifiedAt = DateTime.UtcNow,
            }, CancellationToken.None);

            var phaseOne = new LicenseGateMonitor(store, protection, true, LicenseGateRules.ModeEnforced, fingerprint: new string('A', 64), enforceSigned: false);
            Assert.True(phaseOne.SigningEnabled);
            Assert.False(phaseOne.SignedEnforced);
            Assert.False((await phaseOne.CurrentAsync(CancellationToken.None)).Blocked);

            var phaseTwo = new LicenseGateMonitor(store, protection, true, LicenseGateRules.ModeEnforced, fingerprint: new string('A', 64), enforceSigned: true);
            Assert.True(phaseTwo.SignedEnforced);
            Assert.True((await phaseTwo.CurrentAsync(CancellationToken.None)).Blocked);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
