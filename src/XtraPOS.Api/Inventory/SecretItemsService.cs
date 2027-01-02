using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Inventory;

/// <summary>
/// قواعد «الأصناف السرية» (المالك 19 ديسمبر 2026) بلا قاعدة بيانات، لتُختبر وحدها.
/// القائمة جرد مخصص خاص معرّفه = معرّف النشاط (واحد لكل نشاط)، فلا يحتاج الفرع عموداً جديداً ليعرفه.
/// </summary>
public static class SecretItemRules
{
    public const string InventoryName = "الأصناف السرية";
    public const int MaxItems = 500;
    public const decimal MaxQuantityLimit = 1_000_000m;

    public static Guid InventoryId(Guid businessId) => businessId;

    public static bool IsSecret(Guid customInventoryId, Guid businessId) =>
        businessId != Guid.Empty && customInventoryId == businessId;

    /// <summary>«أي نقطة معتبرة مخزن»: فرع نوعه مستودع، أو متجر ومستودع (المخزن على المركز).</summary>
    public static bool IsWarehouse(string? branchType) =>
        (branchType ?? "").Trim() is "Warehouse" or "RetailAndWarehouse";

    /// <summary>الكمية الزائدة عن الحد الأقصى، أو null إن لم تتجاوزه.</summary>
    public static decimal? Excess(decimal? counted, decimal maxQuantity) =>
        counted is decimal value && value > maxQuantity ? value - maxQuantity : null;

    /// <summary>الكمية التي يُبنى عليها الإنذار: رصيد الفرع الحالي على المركز، أو المعدود إن لم يصل رصيد بعد.</summary>
    public static decimal Current(decimal counted, decimal? onHand) => onHand ?? counted;

    /// <summary>الحد الأقصى: صفر أو أكثر حتى مليون، بثلاث خانات عشرية على الأكثر.</summary>
    public static decimal? NormalizeMax(decimal? value)
    {
        if (value is not decimal max || max < 0 || max > MaxQuantityLimit) return null;
        return Math.Round(max, 3, MidpointRounding.AwayFromZero);
    }
}

/// <summary>
/// «تحديد جرد الأصناف السرية»: المدير يدرج الأصناف التي يجب جردها يومياً، والكمية القصوى لكل صنف في الفرع.
/// القائمة تُحفظ على المركز كجرد مخصص خاص («الأصناف السرية») يُعيَّن تلقائياً لكل فرع بيع (ليس مخزناً)،
/// فيجرده الموظف من «الجرد ← جرد يدوي ← الجرد المخصص»، ويظهر في «معالجة النواقص».
/// بعد كل جرد مثبت: صنف كميته الحالية فوق حده = إنذار في هيدر ذلك الفرع وفي هيدر كل نقطة مخزن. الكمية هي رصيد الفرع الآن
/// (الجرد وما تلاه من بيع وتحويل)، فيتغير الإنذار ويزول وحده دون إعادة الجرد (المالك 2 يناير 2027).
/// </summary>
public sealed class SecretItemsService(InventoryCountService inventory, ILogger<SecretItemsService> logger)
{
    public const string CentralRequired = "الأصناف السرية تُحفظ على المركز، والمركز غير متاح الآن.";
    public const string MigrationMissing = "قاعدة المركز لم تُحدَّث بعد للأصناف السرية (الترحيل 085).";

    public sealed class SaveRequest
    {
        public List<SaveItem>? Items { get; set; }
    }

    public sealed class SaveItem
    {
        public Guid ItemId { get; set; }
        public decimal? MaxQuantity { get; set; }
    }

    public async Task<object> GetAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await RequireCentralAsync(cancellationToken);
        // فرع بيع جديد يأخذ القائمة عند أول فتح للشاشة.
        await SyncBranchesAsync(central, null, actor.BusinessId, cancellationToken);
        return await ViewAsync(central, actor, cancellationToken);
    }

    public async Task<object> SaveAsync(PosDeviceContext actor, SaveRequest request, CancellationToken cancellationToken)
    {
        var wanted = new Dictionary<Guid, decimal>();
        foreach (var entry in request.Items ?? [])
        {
            if (entry.ItemId == Guid.Empty) throw new InventoryException("صنف غير صالح.");
            var max = SecretItemRules.NormalizeMax(entry.MaxQuantity)
                ?? throw new InventoryException("الكمية القصوى مطلوبة لكل صنف (صفر أو أكثر).");
            wanted[entry.ItemId] = max;
        }

        if (wanted.Count > SecretItemRules.MaxItems) throw new InventoryException($"أقصى عدد للأصناف السرية {SecretItemRules.MaxItems}.");

        await using var central = await RequireCentralAsync(cancellationToken);
        var found = new Dictionary<Guid, (string Number, string? Name)>();
        foreach (var chunk in wanted.Keys.Chunk(200))
        {
            await using var read = new SqlCommand(
                $"SELECT ItemID, ItemNumber, ItemName FROM dbo.Items WHERE IsActive = 1 AND ItemID IN ({string.Join(", ", chunk.Select((_, index) => $"@i{index}"))});",
                central);
            for (var index = 0; index < chunk.Length; index++)
            {
                read.Parameters.Add($"@i{index}", SqlDbType.UniqueIdentifier).Value = chunk[index];
            }

            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found[reader.GetGuid(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
            }
        }

        if (found.Count != wanted.Count) throw new InventoryException("بعض الأصناف غير موجودة أو موقوفة. ابحث عنها من جديد.");

        var id = SecretItemRules.InventoryId(actor.BusinessId);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var header = new SqlCommand(
                """
                UPDATE dbo.CustomInventories SET InventoryName = @name, IsActive = @active, UpdatedAt = SYSUTCDATETIME()
                WHERE CustomInventoryID = @id AND BusinessID = @business;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.CustomInventories (CustomInventoryID, BusinessID, InventoryName, IsActive, CreatedByName)
                    VALUES (@id, @business, @name, @active, @by);
                DELETE FROM dbo.CustomInventoryItems WHERE CustomInventoryID = @id;
                DELETE FROM dbo.SecretItemLimits WHERE BusinessID = @business;
                """,
                central,
                transaction))
            {
                header.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                header.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
                header.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = SecretItemRules.InventoryName;
                // بلا أصناف: يُوقف فيختفي من جرد الفروع، ويبقى سجل جلساته.
                header.Parameters.Add("@active", SqlDbType.Bit).Value = wanted.Count > 0;
                header.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = actor.DisplayName;
                await header.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var (itemId, max) in wanted)
            {
                var item = found[itemId];
                await using var insert = new SqlCommand(
                    """
                    INSERT INTO dbo.CustomInventoryItems (CustomInventoryID, ItemID, ItemNumber, ItemName) VALUES (@id, @item, @number, @itemName);
                    INSERT INTO dbo.SecretItemLimits (BusinessID, ItemID, MaxQuantity, UpdatedByName) VALUES (@business, @item, @max, @by);
                    """,
                    central,
                    transaction);
                insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                insert.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
                insert.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = itemId;
                insert.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = item.Number;
                insert.Parameters.Add("@itemName", SqlDbType.NVarChar, 500).Value = (object?)item.Name ?? DBNull.Value;
                var maxParameter = insert.Parameters.Add("@max", SqlDbType.Decimal);
                maxParameter.Precision = 18;
                maxParameter.Scale = 4;
                maxParameter.Value = max;
                insert.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = actor.DisplayName;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await SyncBranchesAsync(central, transaction, actor.BusinessId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        logger.LogInformation("Secret items saved by {User}: {Count} item(s).", actor.UserId, wanted.Count);
        return await ViewAsync(central, actor, cancellationToken);
    }

    /// <summary>
    /// الإنذار في الهيدر: نقطة مخزن ترى تجاوزات كل الفروع، وغيرها ترى تجاوزات فرعها فقط (بالاسم، كبقية الجرد المخصص).
    /// بلا مركز أو قبل الترحيل: لا إنذار ولا خطأ، فالطلب يتكرر كل دقيقة.
    /// </summary>
    public async Task<object> AlertsAsync(PosDeviceContext device, CancellationToken cancellationToken)
    {
        var empty = new { available = false, warehouse = false, count = 0, branches = Array.Empty<object>() };
        SqlConnection? central;
        try
        {
            central = await inventory.OpenCentralAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return empty;
        }

        if (central is null) return empty;
        await using var lease = central;
        try
        {
            if (!await HasTableAsync(central, cancellationToken)) return empty;
            string? branchType = null;
            await using (var type = new SqlCommand("SELECT ISNULL(BranchType, N'') FROM dbo.Branches WHERE BranchID = @branch;", central))
            {
                type.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = device.BranchId;
                branchType = await type.ExecuteScalarAsync(cancellationToken) as string;
            }

            var warehouse = SecretItemRules.IsWarehouse(branchType);
            var branches = await ExcessAsync(central, device.BusinessId, warehouse ? null : device.BranchId, cancellationToken);
            return new { available = true, warehouse, count = branches.Sum(branch => branch.Items.Count), branches };
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Secret item alerts were not read from central.");
            return empty;
        }
    }

    private async Task<object> ViewAsync(SqlConnection central, PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var items = new List<object>();
        await using (var command = new SqlCommand(
            """
            SELECT item.ItemID, item.ItemNumber, item.ItemName, limit.MaxQuantity
            FROM dbo.CustomInventoryItems AS item
            LEFT JOIN dbo.SecretItemLimits AS limit ON limit.BusinessID = @business AND limit.ItemID = item.ItemID
            WHERE item.CustomInventoryID = @id
            ORDER BY item.ItemNumber;
            """,
            central))
        {
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = SecretItemRules.InventoryId(actor.BusinessId);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new
                {
                    itemId = reader.GetGuid(0),
                    itemNumber = reader.GetString(1),
                    itemName = reader.IsDBNull(2) ? null : reader.GetString(2),
                    maxQuantity = reader.IsDBNull(3) ? 0m : reader.GetDecimal(3),
                });
            }
        }

        // آخر جرد مثبت لكل فرع معيّن، وعدد الأصناف المتجاوزة فيه.
        var excess = (await ExcessAsync(central, actor.BusinessId, null, cancellationToken)).ToDictionary(branch => branch.BranchId);
        var branches = new List<object>();
        await using (var command = new SqlCommand(
            """
            SELECT branch.BranchID, branch.BranchName,
                   (SELECT MAX(countSession.CompletedAt) FROM dbo.InventorySessions AS countSession
                    WHERE countSession.CustomInventoryID = assigned.CustomInventoryID
                      AND countSession.BranchID = branch.BranchID AND countSession.Status = N'Completed')
            FROM dbo.CustomInventoryBranches AS assigned
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = assigned.BranchID AND branch.IsActive = 1
            WHERE assigned.CustomInventoryID = @id
            ORDER BY branch.BranchName;
            """,
            central))
        {
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = SecretItemRules.InventoryId(actor.BusinessId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var branchId = reader.GetGuid(0);
                branches.Add(new
                {
                    branchId,
                    branchName = reader.GetString(1),
                    lastCountAt = reader.IsDBNull(2) ? (DateTime?)null : DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                    excessItems = excess.TryGetValue(branchId, out var over) ? over.Items.Count : 0,
                });
            }
        }

        return new { items, branches };
    }

    public sealed record ExcessLine(Guid ItemId, string ItemNumber, string? ItemName, decimal Counted, decimal Quantity, decimal MaxQuantity, decimal Excess);

    public sealed record ExcessBranch(Guid BranchId, string BranchName, DateTime CountedAt, string? CountedBy, List<ExcessLine> Items);

    /// <summary>
    /// أصناف آخر جرد مثبت للأصناف السرية التي تتجاوز كميتها الحالية حدها، في كل فرع (أو فرع واحد بالاسم).
    /// الكمية الحالية من مرجع المركز BranchStockSnapshots، لا من المعدود وقت الجرد.
    /// </summary>
    private static async Task<List<ExcessBranch>> ExcessAsync(SqlConnection central, Guid businessId, Guid? onlyBranch, CancellationToken cancellationToken)
    {
        var result = new List<ExcessBranch>();
        await using var command = new SqlCommand(
            """
            WITH latest AS (
                SELECT countSession.SessionID, countSession.BranchID, countSession.CompletedAt, countSession.UserName,
                       ROW_NUMBER() OVER (PARTITION BY countSession.BranchID ORDER BY countSession.CompletedAt DESC) AS Position
                FROM dbo.InventorySessions AS countSession
                WHERE countSession.CustomInventoryID = @id AND countSession.Status = N'Completed' AND countSession.CompletedAt IS NOT NULL
            )
            SELECT branch.BranchID, branch.BranchName, latest.CompletedAt, latest.UserName,
                   line.ItemID, line.ItemNumber, line.ItemName, line.CountedQuantity, limit.MaxQuantity, stock.OnHandQuantity
            FROM latest
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = latest.BranchID AND branch.IsActive = 1 AND branch.BusinessID = @business
            INNER JOIN dbo.InventorySessionItems AS line
                ON line.SessionID = latest.SessionID AND line.IsCounted = 1 AND line.CountedQuantity IS NOT NULL
            INNER JOIN dbo.SecretItemLimits AS limit ON limit.BusinessID = @business AND limit.ItemID = line.ItemID
            LEFT JOIN dbo.BranchStockSnapshots AS stock
                ON stock.BranchID = latest.BranchID AND stock.ItemID = line.ItemID AND stock.IsQuantityInitialized = 1
            WHERE latest.Position = 1
              AND COALESCE(stock.OnHandQuantity, line.CountedQuantity) > limit.MaxQuantity
              AND (@only IS NULL OR LTRIM(RTRIM(branch.BranchName)) =
                   (SELECT LTRIM(RTRIM(mine.BranchName)) FROM dbo.Branches AS mine WHERE mine.BranchID = @only))
            ORDER BY branch.BranchName, line.ItemNumber;
            """,
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = SecretItemRules.InventoryId(businessId);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@only", SqlDbType.UniqueIdentifier).Value = (object?)onlyBranch ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var branchId = reader.GetGuid(0);
            var branch = result.FirstOrDefault(entry => entry.BranchId == branchId);
            if (branch is null)
            {
                branch = new ExcessBranch(
                    branchId,
                    reader.GetString(1),
                    DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    []);
                result.Add(branch);
            }

            var counted = reader.GetDecimal(7);
            var max = reader.GetDecimal(8);
            var quantity = SecretItemRules.Current(counted, reader.IsDBNull(9) ? null : reader.GetDecimal(9));
            branch.Items.Add(new ExcessLine(
                reader.GetGuid(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                counted,
                quantity,
                max,
                SecretItemRules.Excess(quantity, max) ?? 0m));
        }

        return result;
    }

    /// <summary>القائمة تُعيَّن لكل فرع بيع نشط، ولا تُعيَّن لنقاط المخزن (هي من يستقبل الفائض).</summary>
    private static async Task SyncBranchesAsync(SqlConnection central, SqlTransaction? transaction, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF EXISTS (SELECT 1 FROM dbo.CustomInventories WHERE CustomInventoryID = @id AND BusinessID = @business)
            BEGIN
                DELETE assigned FROM dbo.CustomInventoryBranches AS assigned
                WHERE assigned.CustomInventoryID = @id
                  AND NOT EXISTS (SELECT 1 FROM dbo.Branches AS branch
                                  WHERE branch.BranchID = assigned.BranchID AND branch.BusinessID = @business AND branch.IsActive = 1
                                    AND ISNULL(branch.BranchType, N'') NOT IN (N'Warehouse', N'RetailAndWarehouse'));
                INSERT INTO dbo.CustomInventoryBranches (CustomInventoryID, BranchID)
                SELECT @id, branch.BranchID FROM dbo.Branches AS branch
                WHERE branch.BusinessID = @business AND branch.IsActive = 1
                  AND ISNULL(branch.BranchType, N'') NOT IN (N'Warehouse', N'RetailAndWarehouse')
                  AND NOT EXISTS (SELECT 1 FROM dbo.CustomInventoryBranches AS existing
                                  WHERE existing.CustomInventoryID = @id AND existing.BranchID = branch.BranchID);
            END;
            """,
            central,
            transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = SecretItemRules.InventoryId(businessId);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqlConnection> RequireCentralAsync(CancellationToken cancellationToken)
    {
        var central = await inventory.OpenCentralAsync(cancellationToken)
            ?? throw new InventoryException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        if (!await HasTableAsync(central, cancellationToken))
        {
            await central.DisposeAsync();
            throw new InventoryException(MigrationMissing, StatusCodes.Status503ServiceUnavailable);
        }

        return central;
    }

    private static async Task<bool> HasTableAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var check = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.SecretItemLimits', N'U') IS NULL OR OBJECT_ID(N'dbo.CustomInventoryBranches', N'U') IS NULL THEN 0 ELSE 1 END;",
            central);
        return Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) == 1;
    }
}
