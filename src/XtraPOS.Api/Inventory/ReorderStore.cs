using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Inventory;

public sealed class ItemLeadTimeRequest
{
    /// <summary>مدة التوريد بالأيام، أو null للرجوع للحساب التلقائي.</summary>
    public decimal? Days { get; set; }
}

/// <summary>
/// زر «أرقام الطلب» في «استعراض الأصناف» (المالك 19 ديسمبر 2026): أرقام كل فرع والمجموع للصنف، للعرض فقط إلا مدة التوريد.
/// الحساب على الصنف الداخلي (مالك المخزون)؛ العبوة (الصنف الخارجي) تعرض الأرقام نفسها ÷ عدد الحبات في العبوة،
/// ومدة التوريد تُحفظ للصنف الداخلي.
/// </summary>
public static class ReorderStore
{
    public const string NotReadyMessage = "أرقام الطلب لم تُحسب بعد على المركز. تُحسب مرة في اليوم بعد التحديث.";

    private sealed record Owner(Guid ItemId, string ItemNumber, string? ItemName, decimal Factor);

    public static async Task<object?> ReadAsync(SqlConnection central, Guid itemId, CancellationToken cancellationToken)
    {
        if (!await ShortageReorderInputs.IsReadyAsync(central, null, cancellationToken))
        {
            throw new InventoryException(NotReadyMessage, StatusCodes.Status409Conflict);
        }

        string itemNumber;
        string? itemName;
        await using (var command = new SqlCommand("SELECT ItemNumber, ItemName FROM dbo.Items WHERE ItemID = @item;", central))
        {
            command.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = itemId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            itemNumber = reader.GetString(0);
            itemName = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        var owner = await OwnerAsync(central, itemId, cancellationToken) ?? new Owner(itemId, itemNumber, itemName, 1m);
        var factor = owner.Factor <= 0 ? 1m : owner.Factor;
        decimal Units(decimal value) => Math.Round(value / factor, 4);

        var branches = new List<object>();
        var deviations = new List<(decimal, decimal)>();
        decimal totalOnHand = 0m;
        DateTime? computedAt = null;
        await using (var command = new SqlCommand(
            """
            SELECT branch.BranchID, branch.BranchName, branch.BranchCode,
                   CASE WHEN snapshot.IsQuantityInitialized = 1 THEN snapshot.OnHandQuantity END,
                   stats.DailyDemand, stats.SalesStdDev, stats.InStockDays, stats.WindowDays, stats.SoldQuantity, stats.MaxDailySold,
                   stats.CappedDays, stats.SafetyStock, stats.ReorderPoint, stats.ComputedAt
            FROM dbo.Branches AS branch
            LEFT JOIN dbo.ItemReorderBranchStats AS stats ON stats.BranchID = branch.BranchID AND stats.ItemID = @owner
            LEFT JOIN dbo.BranchStockSnapshots AS snapshot ON snapshot.BranchID = branch.BranchID AND snapshot.ItemID = @owner
            WHERE branch.IsActive = 1 AND (stats.ItemID IS NOT NULL OR snapshot.ItemID IS NOT NULL)
            ORDER BY branch.BranchCode;
            """,
            central))
        {
            command.Parameters.Add("@owner", SqlDbType.UniqueIdentifier).Value = owner.ItemId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var onHand = Dec(reader, 3);
                var demand = Dec(reader, 4) ?? 0m;
                var deviation = Dec(reader, 5) ?? 0m;
                var reorderPoint = Dec(reader, 12) ?? 0m;
                totalOnHand += onHand ?? 0m;
                deviations.Add((demand, deviation));
                if (!reader.IsDBNull(13)) computedAt = computedAt is DateTime known && known > reader.GetDateTime(13) ? known : reader.GetDateTime(13);
                branches.Add(new
                {
                    branchId = reader.GetGuid(0),
                    branchName = reader.IsDBNull(1) ? null : reader.GetString(1),
                    onHand = onHand is decimal quantity ? Units(quantity) : (decimal?)null,
                    dailyDemand = Units(demand),
                    inStockDays = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                    windowDays = reader.IsDBNull(7) ? ReorderRules.WindowDays : reader.GetInt32(7),
                    soldQuantity = Units(Dec(reader, 8) ?? 0m),
                    maxDailySold = Units(Dec(reader, 9) ?? 0m),
                    cappedDays = reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                    safetyStock = Units(Dec(reader, 11) ?? 0m),
                    reorderPoint = Units(reorderPoint),
                    leadTimeDays = ReorderRules.BranchLeadTimeDays,
                    belowReorderPoint = demand > 0 && (onHand ?? 0m) <= reorderPoint,
                });
            }
        }

        decimal? manual = null, auto = null;
        string? source = null, supplier = null, updatedBy = null;
        int deliveries = 0;
        DateTime? updatedAt = null;
        await using (var command = new SqlCommand(
            """
            SELECT LeadTimeManualDays, LeadTimeAutoDays, LeadTimeSource, SupplierName, Deliveries, ManualUpdatedByName, ManualUpdatedAt
            FROM dbo.ItemReorderSettings WHERE ItemID = @owner;
            """,
            central))
        {
            command.Parameters.Add("@owner", SqlDbType.UniqueIdentifier).Value = owner.ItemId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                manual = Dec(reader, 0);
                auto = Dec(reader, 1);
                source = reader.IsDBNull(2) ? null : reader.GetString(2);
                supplier = reader.IsDBNull(3) ? null : reader.GetString(3);
                deliveries = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                updatedBy = reader.IsDBNull(5) ? null : reader.GetString(5);
                updatedAt = reader.IsDBNull(6) ? null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc);
            }
        }

        var lead = ReorderRules.EffectiveLeadTime(manual, auto);
        var totals = ReorderRules.Totals(deviations, lead);
        var onOrder = (await ShortageReorderInputs.OnOrderAsync(central, null, owner.ItemId, cancellationToken)).GetValueOrDefault(owner.ItemId);
        return new
        {
            itemId,
            itemNumber,
            itemName,
            ownerItemId = owner.ItemId,
            ownerItemNumber = owner.ItemNumber,
            ownerItemName = owner.ItemName,
            isPackage = owner.ItemId != itemId,
            unitsPerPackage = factor,
            windowDays = ReorderRules.WindowDays,
            computedAt = computedAt is DateTime at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : (DateTime?)null,
            leadTime = new
            {
                days = lead,
                autoDays = auto,
                manualDays = manual,
                source = manual is null ? source ?? ReorderLeadSources.Default : ReorderLeadSources.Manual,
                sourceLabel = ReorderRules.LeadSourceLabel(manual is null ? source : ReorderLeadSources.Manual),
                autoSourceLabel = ReorderRules.LeadSourceLabel(source),
                supplierName = supplier,
                deliveries,
                updatedByName = updatedBy,
                updatedAt,
            },
            branches,
            total = new
            {
                dailyDemand = Units(totals.DailyDemand),
                safetyStock = Units(totals.SafetyStock),
                reorderPoint = Units(totals.ReorderPoint),
                onHand = Units(totalOnHand),
                onOrder = Units(onOrder),
                belowReorderPoint = totals.DailyDemand > 0 && totalOnHand + onOrder <= totals.ReorderPoint,
            },
        };
    }

    /// <summary>يحفظ مدة التوريد اليدوية للصنف الداخلي (null = رجوع للتلقائي). الحساب اليومي لا يغيّرها.</summary>
    public static async Task SaveLeadTimeAsync(SqlConnection central, Guid itemId, decimal? days, string? byName, CancellationToken cancellationToken)
    {
        if (!await ShortageReorderInputs.IsReadyAsync(central, null, cancellationToken))
        {
            throw new InventoryException(NotReadyMessage, StatusCodes.Status409Conflict);
        }

        var value = days is null ? (decimal?)null : ReorderRules.RequireManualLeadTime(days);
        var owner = await OwnerAsync(central, itemId, cancellationToken);
        await using var command = new SqlCommand(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.Items WHERE ItemID = @item)
                THROW 50001, N'الصنف غير موجود.', 1;
            MERGE dbo.ItemReorderSettings AS target
            USING (SELECT @item AS ItemID) AS source ON source.ItemID = target.ItemID
            WHEN MATCHED THEN UPDATE SET LeadTimeManualDays = @days, ManualUpdatedByName = @by, ManualUpdatedAt = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (ItemID, LeadTimeManualDays, ManualUpdatedByName, ManualUpdatedAt)
                VALUES (@item, @days, @by, SYSUTCDATETIME());
            """,
            central);
        command.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = owner?.ItemId ?? itemId;
        command.Parameters.Add(new SqlParameter("@days", SqlDbType.Decimal) { Precision = 9, Scale = 2, Value = (object?)value ?? DBNull.Value });
        command.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = (object?)(byName?.Length > 200 ? byName[..200] : byName) ?? DBNull.Value;
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException error) when (error.Number == 50001)
        {
            throw new InventoryException("الصنف غير موجود.", StatusCodes.Status404NotFound);
        }
    }

    /// <summary>العبوة: صنفها الداخلي وعدد حباتها. الصنف الداخلي نفسه: null.</summary>
    private static async Task<Owner?> OwnerAsync(SqlConnection central, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) inner_item.ItemID, inner_item.ItemNumber, inner_item.ItemName, unit.UnitsPerPackage
            FROM dbo.ItemUnits AS unit
            INNER JOIN dbo.Items AS inner_item ON inner_item.ItemID = unit.InternalUnitItemID
            WHERE unit.ItemID = @item AND unit.IsActive = 1 AND unit.InternalUnitItemID IS NOT NULL AND unit.InternalUnitItemID <> @item;
            """,
            central);
        command.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = itemId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new Owner(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetDecimal(3));
    }

    private static decimal? Dec(SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetDecimal(index);
}
