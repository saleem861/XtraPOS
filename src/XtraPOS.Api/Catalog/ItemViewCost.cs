using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Catalog;

/// <summary>
/// التكلفة الظاهرة في استعراض الصنف. كانت تُقرأ من ItemBranchInventory لهذا الفرع فقط، وهذا الجدول فارغ على المركز
/// (والتكلفة فيه لا تُكتب إلا إذا وُجد صف للصنف)، فكانت «التكلفة» تظهر «—» لكل الأصناف.
/// الترتيب: صف هذا الفرع، ثم رصيد هذا الفرع، ثم أي فرع (التكلفة واحدة للمنشأة)، ثم آخر ItemCosts في SyncChangeLog
/// (مصدر التكلفة الحالية على المركز). بطاقة كرتونة بلا تكلفة خاصة بها تأخذ تكلفة الحبة × العدد.
/// </summary>
public static class ItemViewCost
{
    public static async Task<decimal?> ReadAsync(SqlConnection connection, Guid branchId, Guid itemId, CancellationToken cancellationToken)
    {
        var own = await ReadOneAsync(connection, branchId, itemId, cancellationToken);
        if (own is not null)
        {
            return own;
        }

        StockOwnerResolution owner;
        try
        {
            owner = StockOwnership.Resolve(itemId, await ReadLinksAsync(connection, cancellationToken));
        }
        catch (StockOwnershipException)
        {
            return null;
        }

        if (owner.OwnsPhysicalStock)
        {
            return null;
        }

        var ownerCost = await ReadOneAsync(connection, branchId, owner.StockOwnerItemId, cancellationToken);
        return ownerCost is null
            ? null
            : decimal.Round(ownerCost.Value * owner.BaseQuantityFactor, 4, MidpointRounding.AwayFromZero);
    }

    private static async Task<decimal?> ReadOneAsync(SqlConnection connection, Guid branchId, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT COALESCE(
                (SELECT TOP (1) UnitCost FROM dbo.ItemBranchInventory WHERE BranchID = @branch AND ItemID = @item AND UnitCost > 0),
                (SELECT TOP (1) UnitCost FROM dbo.BranchStockBalances WHERE BranchID = @branch AND ItemID = @item AND UnitCost > 0),
                (SELECT TOP (1) UnitCost FROM dbo.ItemBranchInventory WHERE ItemID = @item AND UnitCost > 0 ORDER BY UpdatedAt DESC),
                (SELECT TOP (1) UnitCost FROM dbo.BranchStockBalances WHERE ItemID = @item AND UnitCost > 0 ORDER BY UpdatedAt DESC),
                (SELECT TOP (1) TRY_CONVERT(decimal(19, 4), JSON_VALUE(Payload, '$.unitCost'))
                 FROM dbo.SyncChangeLog
                 WHERE EntityType = N'ItemCosts' AND EntityId = @item AND ISJSON(Payload) = 1
                   AND TRY_CONVERT(decimal(19, 4), JSON_VALUE(Payload, '$.unitCost')) > 0
                 ORDER BY ChangeSequence DESC));
            """,
            connection);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@item", itemId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is decimal cost ? cost : null;
    }

    private static async Task<List<StockUnitLink>> ReadLinksAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var links = new List<StockUnitLink>();
        await using var command = new SqlCommand(
            "SELECT ItemID, InternalUnitItemID, UnitsPerPackage FROM dbo.ItemUnits WHERE IsActive = 1 AND InternalUnitItemID IS NOT NULL AND UnitsPerPackage > 0;",
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
        }

        return links;
    }
}
