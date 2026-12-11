using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Sales;

public static class ItemUnitCost
{
    public static async Task<(decimal? UnitCost, string Source)> ReadAsync(
        SqlConnection connection,
        Guid branchId,
        Guid itemId,
        Guid ownerItemId,
        decimal ownerFactor,
        CancellationToken cancellationToken)
    {
        // النتيجة دائماً تكلفة وحدة مالك المخزون (الحبة)، لأن البيع يضربها في كمية الحبات.
        // بطاقة الكرتونة تحمل تكلفة الكرتونة نفسها (إضافة الصنف)، فتُقسم على العدد ولا تُستعمل كما هي.
        await using var command = new SqlCommand(
            """
            SELECT
                (SELECT TOP (1) UnitCost FROM dbo.ItemBranchInventory WHERE BranchID = @branch AND ItemID = @owner AND UnitCost > 0),
                (SELECT TOP (1) UnitCost FROM dbo.BranchStockBalances WHERE BranchID = @branch AND ItemID = @owner AND UnitCost > 0),
                (SELECT TOP (1) UnitCost FROM dbo.ItemBranchInventory WHERE BranchID = @branch AND ItemID = @item AND UnitCost > 0);
            """,
            connection);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@item", itemId);
        command.Parameters.AddWithValue("@owner", ownerItemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (null, VariableValuePricing.CostUnavailable);
        }

        if (!reader.IsDBNull(0))
        {
            return (reader.GetDecimal(0), VariableValuePricing.CostFromItemCard);
        }

        if (!reader.IsDBNull(1))
        {
            return (reader.GetDecimal(1), VariableValuePricing.CostFromOwner);
        }

        if (!reader.IsDBNull(2) && ownerFactor > 0m)
        {
            return (decimal.Round(reader.GetDecimal(2) / ownerFactor, 4, MidpointRounding.AwayFromZero), VariableValuePricing.CostFromItemCard);
        }

        return (null, VariableValuePricing.CostUnavailable);
    }
}
