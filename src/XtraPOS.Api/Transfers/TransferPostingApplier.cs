using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Inventory;

namespace XtraPOS.Api.Transfers;

/// <summary>
/// في الفرع: يطبّق حركات التحويل التي ثبّتها المركز لهذا الفرع (StockTransferPostings) عبر StockPostingService.
/// معرّف الحركة على المركز هو SourceLineID لحركة الفرع، فلا تتكرر، وحين ترجع للمركز تُعرف «صدى» فلا تُضاف ثانية.
/// يعمل كل دقيقة مع مزامنة المخزون، وفوراً بعد التثبيت أو الاستلام على جهاز الفرع نفسه.
/// </summary>
public sealed class TransferPostingApplier(StockPostingService stock, ILogger<TransferPostingApplier> logger)
{
    private const int BatchSize = 200;

    public async Task<int> ApplyPendingAsync(SqlConnection local, SqlConnection central, Guid branchId, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(central, "dbo.StockTransferPostings", cancellationToken)) return 0;
        var pending = new List<(Guid Id, Guid TransferId, Guid ItemId, string SourceType, decimal Delta, Guid? UserId)>();
        await using (var read = new SqlCommand(
            $"""
             SELECT TOP ({BatchSize}) PostingID, TransferID, ItemID, SourceType, QuantityDelta, CreatedByUserID
             FROM dbo.StockTransferPostings
             WHERE BranchID = @branch AND Status = N'Pending'
             ORDER BY CreatedAt, PostingID;
             """,
            central))
        {
            read.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                pending.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetDecimal(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5)));
            }
        }

        var applied = 0;
        foreach (var posting in pending)
        {
            var owner = await OwnerStateAsync(local, posting.ItemId, cancellationToken);
            if (owner == OwnerState.Missing)
            {
                // الصنف لم يصل هذا الفرع بالمزامنة بعد: يبقى بانتظار الدورة التالية.
                await MarkAsync(central, posting.Id, "Pending", "الصنف لم يصل هذا الفرع بعد.", cancellationToken);
                continue;
            }

            if (owner == OwnerState.NotOwner)
            {
                await MarkAsync(central, posting.Id, "Failed", "الصنف في هذا الفرع ليس مالك مخزون (وحداته مختلفة).", cancellationToken);
                continue;
            }

            try
            {
                await stock.PostDeltaAsync(
                    new StockDeltaRequest(branchId, posting.ItemId, posting.SourceType, posting.TransferId, posting.Id, posting.Delta, null, DateTime.UtcNow, posting.UserId),
                    null,
                    cancellationToken);
                await MarkAsync(central, posting.Id, "Applied", null, cancellationToken);
                applied++;
            }
            catch (StockPostingException exception)
            {
                await MarkAsync(central, posting.Id, "Failed", exception.Message, cancellationToken);
                logger.LogWarning("Transfer posting {Posting} failed on the branch: {Message}", posting.Id, exception.Message);
            }
        }

        return applied;
    }

    private enum OwnerState
    {
        Owner,
        NotOwner,
        Missing,
    }

    private static async Task<OwnerState> OwnerStateAsync(SqlConnection local, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
             SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM dbo.Items WHERE ItemID = @item) THEN 0
                         WHEN EXISTS (SELECT 1 FROM dbo.Items AS item WHERE item.ItemID = @item AND {InventoryRelayRules.StockOwnerSql("item")}) THEN 1
                         ELSE 2 END;
             """,
            local);
        command.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = itemId;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) switch
        {
            0 => OwnerState.Missing,
            1 => OwnerState.Owner,
            _ => OwnerState.NotOwner,
        };
    }

    private static async Task MarkAsync(SqlConnection central, Guid postingId, string status, string? message, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            UPDATE dbo.StockTransferPostings
            SET Status = @status, Message = @message,
                AppliedAt = CASE WHEN @status = N'Pending' THEN AppliedAt ELSE SYSUTCDATETIME() END
            WHERE PostingID = @id AND Status = N'Pending';
            """,
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = postingId;
        command.Parameters.Add("@status", SqlDbType.NVarChar, 20).Value = status;
        command.Parameters.Add("@message", SqlDbType.NVarChar, 500).Value = (object?)message ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> ExistsAsync(SqlConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name, N'U');", connection);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = table;
        return await command.ExecuteScalarAsync(cancellationToken) is not (null or DBNull);
    }
}
