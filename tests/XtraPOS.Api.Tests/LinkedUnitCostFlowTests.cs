using XtraPOS.Api.Catalog;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>تغيير التكلفة من بطاقة الصنف يصل كل الوحدات المرتبطة. تحتاج SQL Server محلياً وإلا تُتخطى.</summary>
[Collection("MigrationGate")]
public sealed class LinkedUnitCostFlowTests
{
    private static readonly CentralCaller Caller = new(FollowerCentralDatabase.User, FollowerCentralDatabase.Branch);

    [Fact]
    public async Task Cost_edited_on_the_card_updates_inner_and_outer_units_in_every_branch()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("UnitCost");
        if (central is null) return;
        Guid piece = Guid.NewGuid(), box = Guid.NewGuid(), carton = Guid.NewGuid();
        // التكاليف: الحبة 10، العلبة (10) 100، الكرتونة (20 حبة) 200.
        await central.ExecuteAsync(
            $"""
             IF NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'Items.EditMaster')
                 INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
                 VALUES (NEWID(), N'Items.EditMaster', N'تعديل الأصناف', N'Items', 1, SYSUTCDATETIME());
             INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
             SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
             FROM dbo.Roles AS role CROSS JOIN dbo.Permissions AS permission
             WHERE role.RoleCode = N'Admin' AND permission.PermissionCode = N'Items.EditMaster'
               AND NOT EXISTS (SELECT 1 FROM dbo.RolePermissions AS had WHERE had.RoleID = role.RoleID AND had.PermissionID = permission.PermissionID);
             UPDATE dbo.ItemAttributeKinds SET IsRequired = 0;
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt)
             VALUES ('{piece}', N'9001', N'حبة', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                    ('{box}', N'9002', N'علبة', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                    ('{carton}', N'9003', N'كرتونة', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemUnits (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, InternalUnitItemNumber, InternalUnitItemName, IsBaseUnit, IsActive, CreatedAt, UpdatedAt)
             VALUES (NEWID(), '{box}', 10, '{piece}', N'9001', N'حبة', 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME()),
                    (NEWID(), '{carton}', 20, '{piece}', N'9001', N'حبة', 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.BranchStockBalances (BranchID, ItemID, OnHandQuantity, IsQuantityInitialized, UnitCost, CreatedAt, UpdatedAt)
             SELECT branch.BranchID, cost.ItemID, 0, 1, cost.UnitCost, SYSUTCDATETIME(), SYSUTCDATETIME()
             FROM dbo.Branches AS branch
             CROSS JOIN (VALUES (CONVERT(uniqueidentifier, '{piece}'), 10), ('{box}', 100), ('{carton}', 200)) AS cost(ItemID, UnitCost);
             """);

        await SaveAsync(central, piece, 12m);
        await ExpectAsync(central, (piece, 12m), (box, 120m), (carton, 240m));
        Assert.Equal(3, await central.CountAsync("SELECT COUNT(*) FROM dbo.SyncChangeLog WHERE EntityType = N'ItemCosts';"));

        await SaveAsync(central, box, 150m);
        await ExpectAsync(central, (piece, 15m), (box, 150m), (carton, 300m));

        // الأسعار: الوحدات من الأصغر بتكاليفها، وحفظ وحدتين معاً؛ وصنف خارج الربط يُرفض ولا يُحفظ معه شيء.
        await using (var connection = await central.OpenAsync())
        {
            var units = await ItemCatalogStore.ReadLinkedUnitsAsync(connection, box, Caller.BranchId, true, CancellationToken.None);
            Assert.Equal([(piece, 1m, 15m), (box, 10m, 150m), (carton, 20m, 300m)], units.Select(unit => (unit.ItemId, unit.Pieces, unit.UnitCost!.Value)));

            SaveLinkedUnitPricesRequest Prices(Guid second) => new()
            {
                Units =
                [
                    new() { ItemId = carton, Prices = [new("Price0", 380m), new("Dealer", 340m)] },
                    new() { ItemId = second, Prices = [new("Price0", 20m)] },
                ],
            };
            await Assert.ThrowsAsync<ItemEditException>(() => ItemCatalogStore.SaveLinkedUnitPricesAsync(connection, Caller, box, Prices(Guid.NewGuid()), CancellationToken.None));
            Assert.Empty((await ItemCatalogStore.ReadLinkedUnitsAsync(connection, box, Caller.BranchId, false, CancellationToken.None))[2].Prices);

            await ItemCatalogStore.SaveLinkedUnitPricesAsync(connection, Caller, box, Prices(piece), CancellationToken.None);
            units = await ItemCatalogStore.ReadLinkedUnitsAsync(connection, piece, Caller.BranchId, false, CancellationToken.None);
            Assert.Equal(20m, units[0].Prices.Single(price => price.PriceCode == "Price0").Price);
            Assert.Equal(380m, units[2].Prices.Single(price => price.PriceCode == "Price0").Price);
            Assert.Equal(340m, units[2].Prices.Single(price => price.PriceCode == "Dealer").Price);
            Assert.All(units, unit => Assert.Null(unit.UnitCost));
        }

        // حفظ البطاقة دون تغيير التكلفة لا يلمس الوحدات الأخرى.
        await central.ExecuteAsync($"UPDATE dbo.BranchStockBalances SET UnitCost = 290 WHERE ItemID = '{carton}';");
        await SaveAsync(central, piece, 15m);
        await ExpectAsync(central, (piece, 15m), (box, 150m), (carton, 290m));
        Assert.Equal(6, await central.CountAsync("SELECT COUNT(*) FROM dbo.SyncChangeLog WHERE EntityType = N'ItemCosts';"));
    }

    private static async Task SaveAsync(FollowerCentralDatabase central, Guid itemId, decimal cost)
    {
        await using var connection = await central.OpenAsync();
        var view = await ItemCatalogStore.ReadFullAsync(connection, itemId, Caller.BranchId, true, true, CancellationToken.None);
        Assert.NotNull(view);
        await ItemCatalogStore.UpdateFullAsync(connection, Caller, "مدير", itemId, new UpdateItemFullRequest
        {
            RowVersion = view.RowVersion,
            ItemName = view.ItemName,
            NameIsManual = true,
            UnitsPerPackage = view.UnitsPerPackage,
            InternalUnitItemNumber = view.InternalUnitItemNumber,
            IsActive = true,
            UnitCost = cost,
            Prices = [new CreateItemPrice("Price0", 500m)],
            InventoryPage = 1,
        }, true, CancellationToken.None);
    }

    private static async Task ExpectAsync(FollowerCentralDatabase central, params (Guid Item, decimal Cost)[] expected)
    {
        foreach (var (item, cost) in expected)
        {
            Assert.Equal(2, await central.CountAsync($"SELECT COUNT(*) FROM dbo.BranchStockBalances WHERE ItemID = '{item}' AND UnitCost = {cost.ToString(System.Globalization.CultureInfo.InvariantCulture)};"));
        }
    }
}
