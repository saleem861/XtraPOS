using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Inventory;

/// <summary>
/// أرقام الطلب التي تحتاجها معالجة النواقص (المالك 19 ديسمبر 2026): انحراف البيع اليومي لكل فرع وصنف،
/// ومدة التوريد الفعلية (اليدوية أولاً ثم التلقائية)، والكمية المطلوبة شراءً ولم تصل (مهام شراء مفتوحة).
/// null إذا لم يُطبّق ترحيل 084 على المركز بعد، فتبقى المعادلة القديمة.
/// </summary>
public sealed class ShortageReorderInputs
{
    private readonly Dictionary<(Guid Branch, Guid Item), decimal> deviations = [];
    private readonly Dictionary<Guid, decimal> leadTimes = [];
    private readonly Dictionary<Guid, decimal> onOrder = [];

    public decimal? StdDev(Guid branchId, Guid itemId) => deviations.TryGetValue((branchId, itemId), out var value) ? value : 0m;

    public ShortageItemReorder ItemFor(Guid itemId) =>
        new(leadTimes.TryGetValue(itemId, out var lead) ? lead : ReorderRules.DefaultLeadTimeDays, onOrder.GetValueOrDefault(itemId));

    public static async Task<bool> IsReadyAsync(SqlConnection central, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN OBJECT_ID(N'dbo.ItemReorderBranchStats', N'U') IS NOT NULL
                         AND OBJECT_ID(N'dbo.ItemReorderSettings', N'U') IS NOT NULL
                         AND COL_LENGTH(N'dbo.ShortageRunItems', N'LeadTimeDays') IS NOT NULL
                         AND COL_LENGTH(N'dbo.ShortageRunItemBranches', N'SalesStdDev') IS NOT NULL THEN 1 ELSE 0 END;
            """,
            central,
            transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    public static async Task<ShortageReorderInputs?> LoadAsync(SqlConnection central, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(central, transaction, cancellationToken)) return null;
        var inputs = new ShortageReorderInputs();
        await using (var command = new SqlCommand("SELECT BranchID, ItemID, SalesStdDev FROM dbo.ItemReorderBranchStats;", central, transaction) { CommandTimeout = 120 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) inputs.deviations[(reader.GetGuid(0), reader.GetGuid(1))] = reader.GetDecimal(2);
        }

        await using (var command = new SqlCommand("SELECT ItemID, LeadTimeManualDays, LeadTimeAutoDays FROM dbo.ItemReorderSettings;", central, transaction) { CommandTimeout = 120 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                inputs.leadTimes[reader.GetGuid(0)] = ReorderRules.EffectiveLeadTime(
                    reader.IsDBNull(1) ? null : reader.GetDecimal(1),
                    reader.IsDBNull(2) ? null : reader.GetDecimal(2));
            }
        }

        foreach (var (item, quantity) in await OnOrderAsync(central, transaction, null, cancellationToken)) inputs.onOrder[item] = quantity;
        return inputs;
    }

    /// <summary>
    /// المطلوب شراؤه ولم يصل: كميات مهام الشراء المفتوحة ناقص ما دخل من مشتريات الصنف (في أي فرع) منذ أقدمها.
    /// (فحص 19 ديسمبر: 67 من 90 مهمة مفتوحة وصلت بضاعتها ولم يُضغط «تم»، فلا تُحسب في الطريق مرتين.)
    /// </summary>
    public static async Task<Dictionary<Guid, decimal>> OnOrderAsync(SqlConnection central, SqlTransaction? transaction, Guid? itemId, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, decimal>();
        await using var command = new SqlCommand(
            $"""
             SELECT pending.ItemID,
                    pending.Quantity - ISNULL((SELECT SUM(move.QuantityDelta) FROM dbo.BranchStockMovements AS move
                                               WHERE move.ItemID = pending.ItemID AND move.SourceType IN (N'Purchase', N'PurchaseReturn')
                                                 AND move.OccurredAt >= pending.Since), 0)
             FROM (SELECT ItemID, SUM(ISNULL(Quantity, 0)) AS Quantity, MIN(AssignedAt) AS Since FROM dbo.ShortageTasks
                   WHERE TaskType = N'Purchase' AND Status = N'Open' {(itemId is null ? "" : "AND ItemID = @item")}
                   GROUP BY ItemID) AS pending;
             """,
            central,
            transaction) { CommandTimeout = 120 };
        if (itemId is Guid id) command.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = id;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var quantity = reader.IsDBNull(1) ? 0m : reader.GetDecimal(1);
            if (quantity > 0) result[reader.GetGuid(0)] = quantity;
        }

        return result;
    }
}
