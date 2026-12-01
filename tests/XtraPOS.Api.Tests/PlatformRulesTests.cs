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
    public void PlatformOptionsNeedServerUserAndPassword()
    {
        Assert.False(new PlatformOptions().IsConfigured);
        Assert.False(new PlatformOptions { Server = "s", User = "u" }.IsConfigured);
        Assert.True(new PlatformOptions { Server = "s", User = "u", Password = "p" }.IsConfigured);
        Assert.False(new PlatformOptions { Server = "s", User = "u", Password = "p", Database = "bad name" }.IsConfigured);
    }
}
