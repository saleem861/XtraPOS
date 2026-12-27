using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Catalog;

/// <summary>وحدة من الوحدات المرتبطة: عدد حباتها وتكلفتها وأسعارها الافتراضية. التكلفة للمدير والمشرف فقط.</summary>
public sealed record LinkedUnitView(
    Guid ItemId,
    string ItemNumber,
    string ItemName,
    decimal Pieces,
    bool IsActive,
    decimal? UnitCost,
    IReadOnlyList<CreateItemPrice> Prices);

public sealed class LinkedUnitPricesInput
{
    public Guid ItemId { get; set; }
    public List<CreateItemPrice> Prices { get; set; } = [];
}

public sealed class SaveLinkedUnitPricesRequest
{
    public List<LinkedUnitPricesInput> Units { get; set; } = [];
}

public static partial class ItemCatalogStore
{
    /// <summary>الصنف وكل وحداته المرتبطة، من الأصغر. قائمة من عنصر واحد = لا وحدات مرتبطة.</summary>
    public static async Task<IReadOnlyList<LinkedUnitView>> ReadLinkedUnitsAsync(
        SqlConnection connection,
        Guid itemId,
        Guid branchId,
        bool costVisible,
        CancellationToken cancellationToken)
    {
        var family = LinkedUnitCosts.Family(itemId, await ReadUnitLinksAsync(connection, null, cancellationToken));
        if (family.Count < 2) return [];

        var items = new Dictionary<Guid, (string Number, string Name, bool Active)>();
        var prices = new Dictionary<Guid, List<CreateItemPrice>>();
        await using (var command = new SqlCommand(
            """
            SELECT ItemID, ItemNumber, ItemName, IsActive
            FROM dbo.Items
            WHERE ItemID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@ids));

            SELECT price.ItemID, type.PriceCode, price.Price
            FROM dbo.ItemPrices AS price
            INNER JOIN dbo.PriceTypes AS type ON type.PriceTypeID = price.PriceTypeID AND type.IsActive = 1
            WHERE price.BranchID IS NULL AND price.IsActive = 1
              AND price.ItemID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@ids))
            ORDER BY type.SortOrder, type.PriceCode;
            """,
            connection))
        {
            command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(family.Select(unit => unit.ItemId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2), reader.GetBoolean(3));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (!prices.TryGetValue(id, out var list)) prices[id] = list = [];
                list.Add(new CreateItemPrice(reader.GetString(1), reader.GetDecimal(2)));
            }
        }

        var result = new List<LinkedUnitView>();
        foreach (var (id, pieces) in family)
        {
            if (!items.TryGetValue(id, out var item)) continue;
            var cost = costVisible ? await ItemViewCost.ReadAsync(connection, branchId, id, cancellationToken) : null;
            result.Add(new LinkedUnitView(id, item.Number, item.Name, pieces, item.Active, cost, prices.GetValueOrDefault(id) ?? []));
        }

        return result;
    }

    /// <summary>يحفظ أسعار عدة وحدات مرتبطة بالصنف في معاملة واحدة: كلها أو لا شيء.</summary>
    public static async Task<IReadOnlyList<ItemCatalogChange>> SaveLinkedUnitPricesAsync(
        SqlConnection connection,
        CentralCaller caller,
        Guid itemId,
        SaveLinkedUnitPricesRequest request,
        CancellationToken cancellationToken)
    {
        var units = request.Units ?? [];
        if (units.Count == 0 || units.Select(unit => unit.ItemId).Distinct().Count() != units.Count)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "حدّد وحدة واحدة على الأقل، وكل وحدة مرة واحدة.");
        }

        var cleaned = units.Select(unit => (unit.ItemId, Prices: ItemCreateRules.CleanPrices(unit.Prices))).ToList();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await AuthorizeAsync(connection, transaction, caller, [PermissionCodes.ItemsEditMaster], cancellationToken);
        var family = LinkedUnitCosts.Family(itemId, await ReadUnitLinksAsync(connection, transaction, cancellationToken))
            .Select(unit => unit.ItemId)
            .ToHashSet();
        if (cleaned.Any(unit => !family.Contains(unit.ItemId)))
        {
            throw new ItemEditException(StatusCodes.Status409Conflict, "تغيّر ربط الوحدات من جهاز آخر. أعد فتح الصنف.");
        }

        var priceTypes = await ReadPriceTypeIdsAsync(connection, transaction, cancellationToken);
        var pending = new List<PendingLog>();
        foreach (var (unitId, prices) in cleaned)
        {
            pending.AddRange(await WriteDefaultPricesAsync(connection, transaction, unitId, prices, priceTypes, cancellationToken));
        }

        var changes = await FlushLogsAsync(connection, transaction, pending, caller.UserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changes;
    }
}
