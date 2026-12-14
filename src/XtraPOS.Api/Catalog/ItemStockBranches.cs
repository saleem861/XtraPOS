using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Catalog;

// «المخزون» و«الحركة» بفلتر الفرع، و«حذف» = إيقاف الصنف (القرار 9: لا حذف نهائي).
// فرع هذا الجهاز يُقرأ من قاعدته كما هو؛ الفروع الأخرى من المركز (BranchStockSnapshots وBranchStockMovements)
// لأن المركز مرجع الكمية لكل الفروع.

public sealed record ItemStockBranch(Guid BranchId, string BranchName, bool IsCurrent);

public sealed class SetItemActiveRequest
{
    public bool IsActive { get; set; }
}

public static class ItemStockRules
{
    private static readonly Dictionary<string, string> MovementNames = new(StringComparer.Ordinal)
    {
        [StockSourceTypes.Sale] = "بيع",
        [StockSourceTypes.SaleReturn] = "مرتجع بيع",
        [StockSourceTypes.Purchase] = "شراء",
        [StockSourceTypes.PurchaseReturn] = "مرتجع شراء",
        [StockSourceTypes.TransferOut] = "تحويل صادر",
        [StockSourceTypes.TransferIn] = "تحويل وارد",
        [StockSourceTypes.TransferReversal] = "عكس تحويل",
        [StockSourceTypes.TransferRejectReturn] = "إرجاع تحويل مرفوض",
        [StockSourceTypes.InventoryCount] = "جرد",
        [StockSourceTypes.OpeningBalance] = "رصيد افتتاحي",
        [StockSourceTypes.InventoryReconciliation] = "مطابقة مخزون",
        [StockSourceTypes.Damage] = "تلف",
        [StockSourceTypes.CostAdjustment] = "تعديل تكلفة",
    };

    /// <summary>
    /// الفرع الذي تُقرأ كميته وحركاته من مرجع المركز (BranchStockSnapshots/BranchStockMovements)، أو null لقراءة قاعدة الجهاز.
    /// فرع آخر: من المركز دائماً. فرع الجهاز نفسه: من قاعدته، إلا الجهاز التابع (الموبايل والحاسوب التابع)، فقاعدته هي
    /// المركز ولا رصيد فروع فيها (BranchStockBalances فارغ على المركز)، فكان يعرض صفراً لا يتغير بعد تحويل أو بيع
    /// (المالك 14 ديسمبر 2026: تحويل من المخزن على الموبايل زاد المستلِم ولم يظهر النقص عند المرسِل).
    /// </summary>
    public static Guid? CentralStockBranch(Guid callerBranchId, Guid? requestedBranchId, bool isFollower)
    {
        var branch = requestedBranchId is Guid requested && requested != Guid.Empty ? requested : callerBranchId;
        return branch != callerBranchId || isFollower ? branch : null;
    }

    /// <summary>اسم الحركة بالعربية من رمز مصدرها على المركز؛ الرمز نفسه إن لم يُعرف.</summary>
    public static string MovementName(string sourceType) =>
        MovementNames.TryGetValue(sourceType, out var name) ? name : sourceType;
}

public static partial class ItemCatalogStore
{
    /// <summary>الفروع النشطة في منشأة فرع المستخدم، وفرع الجهاز أولاً.</summary>
    public static async Task<IReadOnlyList<ItemStockBranch>> ReadStockBranchesAsync(SqlConnection connection, Guid currentBranchId, CancellationToken cancellationToken)
    {
        // أسماء غير مكررة (قرار المالك 9 ديسمبر).
        var branches = await BranchDirectory.ReadDistinctAsync(connection, null, currentBranchId, null, cancellationToken);
        return branches.Select(branch => new ItemStockBranch(branch.BranchId, branch.BranchName, branch.BranchId == currentBranchId)).ToList();
    }

    private sealed record StockOwner(Guid ItemId, string Number, string Name, decimal Factor, bool Derived);

    private static async Task<StockOwner?> ReadStockOwnerAsync(SqlConnection connection, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (1)
                COALESCE(owner.ItemID, item.ItemID),
                COALESCE(owner.ItemNumber, item.ItemNumber),
                COALESCE(owner.ItemName, item.ItemName),
                CASE WHEN owner.ItemID IS NULL THEN 1 ELSE unit.UnitsPerPackage END,
                CASE WHEN owner.ItemID IS NULL THEN 0 ELSE 1 END
            FROM dbo.Items AS item
            LEFT JOIN dbo.ItemUnits AS unit
                ON unit.ItemID = item.ItemID AND unit.IsActive = 1 AND unit.UnitsPerPackage > 0
               AND unit.InternalUnitItemID IS NOT NULL AND unit.InternalUnitItemID <> item.ItemID
            LEFT JOIN dbo.Items AS owner ON owner.ItemID = unit.InternalUnitItemID
            WHERE item.ItemID = @item
            ORDER BY unit.UpdatedAt DESC;
            """,
            connection);
        command.Parameters.AddWithValue("@item", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StockOwner(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetDecimal(3), reader.GetInt32(4) == 1)
            : null;
    }

    /// <summary>كمية الصنف في فرع آخر من رصيد المرجع على المركز (أو رصيد القاعدة إن لم يكن فيها مرجع).</summary>
    public static async Task<ItemInventoryView?> ReadBranchStockAsync(SqlConnection connection, Guid itemId, Guid branchId, CancellationToken cancellationToken)
    {
        var owner = await ReadStockOwnerAsync(connection, itemId, cancellationToken);
        if (owner is null)
        {
            return null;
        }

        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.BranchStockSnapshots', N'U') IS NOT NULL
                EXEC sp_executesql
                    N'SELECT CAST(1 AS bit), OnHandQuantity, IsQuantityInitialized FROM dbo.BranchStockSnapshots WHERE BranchID = @branch AND ItemID = @item;',
                    N'@branch uniqueidentifier, @item uniqueidentifier',
                    @branch, @item;
            ELSE
                SELECT CAST(1 AS bit), OnHandQuantity, IsQuantityInitialized FROM dbo.BranchStockBalances WHERE BranchID = @branch AND ItemID = @item;
            """,
            connection);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@item", owner.ItemId);
        // Quantity is always known: a missing or never-counted balance is zero.
        var quantity = 0m;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken) && reader.GetBoolean(2) && !reader.IsDBNull(1))
            {
                quantity = reader.GetDecimal(1);
            }
        }

        return new ItemInventoryView(
            true,
            owner.Derived,
            owner.Derived ? owner.Number : null,
            owner.Derived ? owner.Name : null,
            owner.Factor,
            ItemQuantityState.Known,
            quantity / owner.Factor);
    }

    /// <summary>حركات الصنف في فرع آخر من حركات المركز، الأحدث أولاً.</summary>
    public static async Task<IReadOnlyList<ItemMovementView>?> ReadBranchMovementsAsync(SqlConnection connection, Guid itemId, Guid branchId, CancellationToken cancellationToken)
    {
        var owner = await ReadStockOwnerAsync(connection, itemId, cancellationToken);
        if (owner is null)
        {
            return null;
        }

        var rows = new List<ItemMovementView>();
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.BranchStockMovements', N'U') IS NOT NULL
                EXEC sp_executesql
                    N'SELECT TOP (100) OccurredAt, SourceType, QuantityDelta
                      FROM dbo.BranchStockMovements
                      WHERE BranchID = @branch AND ItemID = @item AND QuantityDelta IS NOT NULL
                      ORDER BY OccurredAt DESC, CreatedAt DESC;',
                    N'@branch uniqueidentifier, @item uniqueidentifier',
                    @branch, @item;
            """,
            connection);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@item", owner.ItemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var source = reader.GetString(1);
            rows.Add(new ItemMovementView(reader.GetDateTime(0), ItemStockRules.MovementName(source), reader.GetDecimal(2), null, source));
        }

        return rows;
    }

    /// <summary>«حذف» = إيقاف الصنف أو إعادته. لا حذف نهائي (القرار 9).</summary>
    public static async Task<IReadOnlyList<ItemCatalogChange>> SetActiveAsync(
        SqlConnection connection,
        CentralCaller caller,
        Guid itemId,
        bool isActive,
        CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await AuthorizeAsync(connection, transaction, caller, [PermissionCodes.ItemsDeactivate], cancellationToken);
        string? number;
        await using (var update = new SqlCommand(
            """
            UPDATE dbo.Items
            SET IsActive = @active,
                DeactivatedAt = CASE WHEN @active = 1 THEN NULL ELSE SYSUTCDATETIME() END,
                DeactivatedByUserID = CASE WHEN @active = 1 THEN NULL ELSE @user END,
                UpdatedByUserID = @user,
                UpdatedAt = SYSUTCDATETIME()
            OUTPUT inserted.ItemNumber
            WHERE ItemID = @item;
            """,
            connection,
            transaction))
        {
            update.Parameters.Add("@active", SqlDbType.Bit).Value = isActive;
            update.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.UserId;
            update.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = itemId;
            number = await update.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (number is null)
        {
            throw new ItemEditException(StatusCodes.Status404NotFound, "الصنف غير موجود.");
        }

        var changes = await FlushLogsAsync(connection, transaction,
        [
            new PendingLog("Items", itemId, "Update", CentralChangeApply.Serialize(new { itemNumber = number, isActive })),
        ], caller.UserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changes;
    }
}
