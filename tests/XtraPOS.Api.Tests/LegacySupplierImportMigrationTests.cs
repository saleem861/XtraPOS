using XtraPOS.Api.Data.Central;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class LegacySupplierImportMigrationTests
{
    [Fact]
    public void Migration_is_registered_and_embedded()
    {
        Assert.Equal("070_CentralLegacySupplierImport", CentralMigrationRunner.LegacySupplierImportMigrationId);
        var resource = typeof(CentralMigrationRunner).Assembly
            .GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.070_CentralLegacySupplierImport.sql");
        Assert.NotNull(resource);
        using var reader = new StreamReader(resource!);
        var sql = reader.ReadToEnd();
        Assert.Contains("N'Prepaid'", sql);
        Assert.Contains("N'Adjustment'", sql);
        Assert.Contains("LegacyLineSerial IS NOT NULL", sql);
    }
}
