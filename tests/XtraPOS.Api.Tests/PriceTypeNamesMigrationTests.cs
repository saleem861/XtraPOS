using Xunit;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;

namespace XtraPOS.Api.Tests;

public sealed class PriceTypeNamesMigrationTests
{
    [Fact]
    public void Shared_price_type_migration_is_registered_and_only_renames_and_hides()
    {
        const string resource = "XtraPOS.Api.Data.Shared.PriceTypeNames.sql";
        Assert.Equal("053_CentralPriceTypeNames", CentralMigrationRunner.PriceTypeNamesMigrationId);
        Assert.Equal("064_PriceTypeNames", MigrationRunner.PriceTypeNamesMigrationId);
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream(resource);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("N'Price0', N'السعر العادي'", sql);
        Assert.Contains("N'Price1', N'ذهبي'", sql);
        Assert.Contains("IsActive = 0", sql);
        Assert.DoesNotContain("DELETE", sql);
        Assert.DoesNotContain("DROP", sql);
        Assert.DoesNotContain("TRUNCATE", sql);
    }
}
