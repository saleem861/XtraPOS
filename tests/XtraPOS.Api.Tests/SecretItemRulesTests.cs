using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Inventory;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«الأصناف السرية» (المالك 19 ديسمبر 2026): جرد يومي، حد أقصى لكل صنف، وإنذار عند التجاوز.</summary>
public sealed class SecretItemRulesTests
{
    [Fact]
    public void SecretInventoryIsTheBusinessId()
    {
        var business = Guid.NewGuid();
        Assert.Equal(business, SecretItemRules.InventoryId(business));
        Assert.True(SecretItemRules.IsSecret(business, business));
        Assert.False(SecretItemRules.IsSecret(Guid.NewGuid(), business));
        Assert.False(SecretItemRules.IsSecret(Guid.Empty, Guid.Empty));
    }

    [Theory]
    [InlineData("Warehouse", true)]
    [InlineData("RetailAndWarehouse", true)]
    [InlineData(" RetailAndWarehouse ", true)]
    [InlineData("Retail", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void WarehousePointsGetEveryBranchAlert(string? type, bool warehouse) =>
        Assert.Equal(warehouse, SecretItemRules.IsWarehouse(type));

    [Fact]
    public void ExcessOnlyAboveTheMaximum()
    {
        Assert.Equal(3m, SecretItemRules.Excess(8m, 5m));
        Assert.Null(SecretItemRules.Excess(5m, 5m));
        Assert.Null(SecretItemRules.Excess(2m, 5m));
        Assert.Null(SecretItemRules.Excess(null, 5m));
        Assert.Equal(1m, SecretItemRules.Excess(1m, 0m));
    }

    [Fact]
    public void AlertFollowsTheCurrentQuantityNotTheOldCount()
    {
        // جُرد 8 والحد 2، ثم بيع 7: بقي 1، فلا إنذار.
        Assert.Null(SecretItemRules.Excess(SecretItemRules.Current(8m, 1m), 2m));
        Assert.Equal(1m, SecretItemRules.Excess(SecretItemRules.Current(8m, 3m), 2m));
        Assert.Equal(6m, SecretItemRules.Excess(SecretItemRules.Current(8m, null), 2m));
    }

    [Fact]
    public void MaximumMustBeZeroOrMore()
    {
        Assert.Equal(0m, SecretItemRules.NormalizeMax(0m));
        Assert.Equal(2.5m, SecretItemRules.NormalizeMax(2.5m));
        Assert.Equal(1.235m, SecretItemRules.NormalizeMax(1.2346m));
        Assert.Null(SecretItemRules.NormalizeMax(-1m));
        Assert.Null(SecretItemRules.NormalizeMax(null));
        Assert.Null(SecretItemRules.NormalizeMax(2_000_000m));
    }

    [Fact]
    public void MigrationIsEmbeddedAndAdditive()
    {
        Assert.Equal("085_CentralSecretItems", CentralMigrationRunner.SecretItemsMigrationId);
        using var stream = typeof(SecretItemRules).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.085_CentralSecretItems.sql");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE dbo.SecretItemLimits", sql);
        Assert.DoesNotContain("DROP ", sql, StringComparison.OrdinalIgnoreCase);
    }
}
