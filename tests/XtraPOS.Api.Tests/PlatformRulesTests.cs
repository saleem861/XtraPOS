using System.Reflection;
using XtraPOS.Api.Platform;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class PlatformRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 1);

    [Fact]
    public void NewLicenseCodeHasTheExpectedShapeAndNormalizesToItself()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => PlatformRules.NewLicenseCode()).ToList();
        foreach (var code in codes)
        {
            Assert.Matches("^XL-[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{2}$", code);
            Assert.DoesNotContain('0', code);
            Assert.DoesNotContain('O', code);
            Assert.DoesNotContain('1', code);
            Assert.DoesNotContain('I', code);
            Assert.DoesNotContain('L', code[3..]);
            Assert.Equal(code, PlatformRules.NormalizeLicenseCode(code));
        }

        Assert.True(codes.Distinct().Count() > 195);
    }

    [Theory]
    [InlineData("xl-abcd-efgh-jk", "XL-ABCD-EFGH-JK")]
    [InlineData(" ABCD EFGH JK ", "XL-ABCD-EFGH-JK")]
    [InlineData("XLABCDEFGHJK", "XL-ABCD-EFGH-JK")]
    public void NormalizeLicenseCodeAcceptsLooseInput(string input, string expected) =>
        Assert.Equal(expected, PlatformRules.NormalizeLicenseCode(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("XL-ABCD-EFGH")]
    [InlineData("XL-ABCD-EFGH-J0")]
    [InlineData("XL-ABCD-EFGH-JKM")]
    public void NormalizeLicenseCodeRejectsBadInput(string? input) =>
        Assert.Null(PlatformRules.NormalizeLicenseCode(input));

    [Fact]
    public void HashAndHintDoNotRevealTheCode()
    {
        const string code = "XL-ABCD-EFGH-JK";
        Assert.Equal(32, PlatformRules.HashCode(code).Length);
        Assert.Equal(PlatformRules.HashCode(code), PlatformRules.HashCode(code));
        Assert.Equal("…JK", PlatformRules.Hint(code));
    }

    [Fact]
    public void StatusFollowsSuspensionThenExpiryThenActivation()
    {
        var at = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(PlatformRules.StatusUnused, PlatformRules.StatusOf(null, null, null, Today));
        Assert.Equal(PlatformRules.StatusActive, PlatformRules.StatusOf(at, null, Today, Today));
        Assert.Equal(PlatformRules.StatusExpired, PlatformRules.StatusOf(at, null, Today.AddDays(-1), Today));
        Assert.Equal(PlatformRules.StatusSuspended, PlatformRules.StatusOf(at, at, Today.AddDays(-1), Today));
    }

    [Theory]
    [InlineData("Central", "Central")]
    [InlineData("standalone", "Standalone")]
    [InlineData("Branch", null)]
    [InlineData(null, null)]
    public void NormalizeKind(string? input, string? expected) => Assert.Equal(expected, PlatformRules.NormalizeKind(input));

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(10000, true)]
    [InlineData(10001, false)]
    public void LimitsArePositiveAndBounded(int value, bool valid) => Assert.Equal(valid, PlatformRules.IsValidLimit(value));

    [Theory]
    [InlineData("Wahda_Central", true)]
    [InlineData("XtraPOS_Platform", true)]
    [InlineData("1Central", false)]
    [InlineData("Central; DROP", false)]
    [InlineData("", false)]
    public void DatabaseNamesAreSafe(string name, bool safe) => Assert.Equal(safe, PlatformRules.IsSafeDatabaseName(name));

    [Fact]
    public void PlatformMigrationIsEmbedded()
    {
        using var stream = typeof(PlatformDatabase).Assembly.GetManifestResourceStream("XtraPOS.Api.Platform.Migrations.001_PlatformFoundation.sql");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var sql = reader.ReadToEnd();
        foreach (var table in new[] { "VendorUsers", "Licenses", "Companies", "CompanyBranches", "CompanyDevices", "LicenseEvents" })
        {
            Assert.Contains($"dbo.{table}", sql);
        }
    }

    [Fact]
    public void JoinCodeHasTheExpectedShapeAndNormalizes()
    {
        for (var index = 0; index < 100; index++)
        {
            var code = PlatformRules.NewJoinCode();
            Assert.Matches("^XJ-[A-Z2-9]{4}-[A-Z2-9]{4}$", code);
            Assert.Equal(code, PlatformRules.NormalizeJoinCode(code.ToLowerInvariant()));
        }

        Assert.Equal("XJ-ABCD-EFGH", PlatformRules.NormalizeJoinCode("abcd efgh"));
        Assert.Null(PlatformRules.NormalizeJoinCode("XJ-ABCD-EFG0"));
        Assert.Null(PlatformRules.NormalizeJoinCode("XL-ABCD-EFGH-JK"));
    }

    [Fact]
    public void CompanyKeyIsLongRandomAndHashed()
    {
        var first = PlatformRules.NewCompanyKey();
        var second = PlatformRules.NewCompanyKey();
        Assert.NotEqual(first, second);
        Assert.True(first.Length >= 43);
        Assert.DoesNotContain('+', first);
        Assert.DoesNotContain('/', first);
        Assert.Equal(32, PlatformRules.HashSecret(first).Length);
    }

    [Theory]
    [InlineData("69.30.235.148", 10173, "XtraPOS_Central", "69.30.235.148", 10173, "XtraPOS_Central", true)]
    [InlineData("69.30.235.148", 10173, "XtraPOS_Central", "69.30.235.148,10173", null, "xtrapos_central", true)]
    [InlineData("SQL.Example.com", null, "Wahda", "sql.example.com", 1433, "Wahda", true)]
    [InlineData("69.30.235.148", 10173, "XtraPOS_Central", "69.30.235.148", 1433, "XtraPOS_Central", false)]
    [InlineData("69.30.235.148", 10173, "XtraPOS_Central", "69.30.235.149", 10173, "XtraPOS_Central", false)]
    [InlineData("69.30.235.148", 10173, "XtraPOS_Central", "69.30.235.148", 10173, "XtraPOS_Central_Test", false)]
    [InlineData("69.30.235.148", 10173, "XtraPOS_Central", null, null, null, false)]
    public void SameCentralComparesServerPortAndDatabase(
        string licenseServer, int? licensePort, string licenseDatabase, string? server, int? port, string? database, bool same) =>
        Assert.Equal(same, PlatformRules.SameCentral(licenseServer, licensePort, licenseDatabase, server, port, database));

    [Fact]
    public void LimitProblemNamesWhatIsOver()
    {
        Assert.Null(PlatformRules.LimitProblem(8, 12, 8, 12));
        Assert.Contains("الفروع", PlatformRules.LimitProblem(9, 12, 8, 30));
        Assert.Contains("الأجهزة", PlatformRules.LimitProblem(8, 31, 8, 30));
    }

    [Fact]
    public void LicenseSiteIsTheRealSiteUnlessConfigured()
    {
        Assert.Equal("https://app.vellpos.com", LicenseSite.Resolve(null).Origin);
        Assert.Equal("https://app.vellpos.com", LicenseSite.Resolve("https://evil.example.com").Origin);
        Assert.Equal("https://app.xtrapos.uk", LicenseSite.Resolve("https://app.xtrapos.uk").Origin);
        Assert.Equal("https://test-pos.sharbelfashion.com", LicenseSite.Resolve("https://test-pos.sharbelfashion.com/").Origin);
    }

    [Fact]
    public void LicenseActivatedOnTheOldAddressMovesToTheNewOne()
    {
        Assert.Equal("https://app.vellpos.com", LicenseSite.Upgrade("https://app.xtrapos.uk"));
        Assert.Equal("https://app.vellpos.com", LicenseSite.Upgrade("https://APP.xtrapos.uk/"));
        Assert.Equal("https://app.vellpos.com", LicenseSite.Upgrade("https://app.vellpos.com"));
        Assert.Equal("https://test-pos.sharbelfashion.com", LicenseSite.Upgrade("https://test-pos.sharbelfashion.com"));
    }

    [Fact]
    public void WhatsAppTextUsesTheNewNameAndAddress()
    {
        var text = PlatformRules.WhatsAppText("شركة", "XJ-ABCD-EFGH");
        Assert.Contains("VellPOS", text);
        Assert.Contains("https://app.vellpos.com", text);
        Assert.DoesNotContain("xtrapos", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefusalWithoutMessageNamesTheSiteAndStatus()
    {
        Assert.Contains("test-pos.sharbelfashion.com", LocalLicenseService.RefusedMessage("https://test-pos.sharbelfashion.com", 404));
        Assert.Contains("404", LocalLicenseService.RefusedMessage("https://test-pos.sharbelfashion.com", 404));
        Assert.Contains("(400)", LocalLicenseService.RefusedMessage("https://app.xtrapos.uk", 400));
    }

    [Fact]
    public void PlatformMigrationsAreEmbeddedInOrder()
    {
        using var stream = typeof(PlatformDatabase).Assembly.GetManifestResourceStream("XtraPOS.Api.Platform.Migrations.002_CompanyActivation.sql");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        Assert.Contains("CompanyKeyHash", reader.ReadToEnd());
    }

    [Fact]
    public void PlatformOptionsNeedServerUserAndPassword()
    {
        Assert.False(new PlatformOptions().IsConfigured);
        Assert.False(new PlatformOptions { Server = "s", User = "u" }.IsConfigured);
        Assert.True(new PlatformOptions { Server = "s", User = "u", Password = "p" }.IsConfigured);
        Assert.False(new PlatformOptions { Server = "s", User = "u", Password = "p", Database = "bad name" }.IsConfigured);
    }

    [Fact]
    public void CentralLicenseDecidesTheCompanyAndItsCentralForANewCompany()
    {
        var request = new XtraPOS.Api.Setup.CreateBranchRequest
        {
            BusinessName = "اسم كتبه المشتري",
            OperatingMode = "Standalone",
            CentralServer = "evil.example.com",
            CentralDatabaseName = "Other",
            CentralPassword = "typed",
            CentralAdminUserId = Guid.NewGuid().ToString(),
            LicenseCode = "XL-ABCD-EFGH-JK",
        };
        var license = new SetupLicense("شركة الترخيص", PlatformRules.KindCentral, "69.30.235.148", 10173, "Acme_Central", "acme", "secret");

        PlatformRules.ApplyToSetup(request, license);

        Assert.Equal("شركة الترخيص", request.BusinessName);
        Assert.Equal("CentralManagement", request.OperatingMode);
        Assert.Equal("create", request.CentralAction);
        Assert.Equal("Remote", request.CentralLocation);
        Assert.Equal("69.30.235.148", request.CentralServer);
        Assert.Equal(10173, request.CentralPort);
        Assert.Equal("Acme_Central", request.CentralDatabaseName);
        Assert.Equal("Sql", request.CentralAuthentication);
        Assert.Equal("acme", request.CentralUsername);
        Assert.Equal("secret", request.CentralPassword);
        Assert.Equal("yes", request.LinkToCentral);
        Assert.Null(request.CentralAdminUserId);
        Assert.Equal("XL-ABCD-EFGH-JK", request.LicenseCode);

        var topology = XtraPOS.Api.Setup.SetupTopologyBuilder.Build(request);
        Assert.True(topology.CreateCentral);
        Assert.True(topology.LinkToCentral);
        Assert.Equal("Acme_Central", topology.Central!.DatabaseName);
    }

    [Fact]
    public void StandaloneLicenseHasNoCentral()
    {
        var request = new XtraPOS.Api.Setup.CreateBranchRequest
        {
            BusinessName = "x",
            OperatingMode = "CentralManagement",
            CentralDatabaseName = "Typed_Central",
            CentralServer = "somewhere",
            CentralPassword = "typed",
            LinkToCentral = "yes",
        };

        PlatformRules.ApplyToSetup(request, new SetupLicense("محل مستقل", PlatformRules.KindStandalone, null, null, null, null, null));

        Assert.Equal("محل مستقل", request.BusinessName);
        Assert.Equal("Standalone", request.OperatingMode);
        Assert.Null(request.CentralDatabaseName);
        Assert.Null(request.CentralServer);
        Assert.Null(request.CentralPassword);
        Assert.Equal("no", request.LinkToCentral);
        Assert.Null(XtraPOS.Api.Setup.SetupTopologyBuilder.Build(request).Central);
    }
}
