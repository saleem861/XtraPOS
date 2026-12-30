using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Purchases;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Labels;

/// <summary>
/// «الأصناف ← طباعة الباركود» (المالك 30 ديسمبر 2026): أصناف الملصقات بسعر اليوم وكمية آخر توريد، وسجل ما أُرسل إلى الطابعة.
/// لا يغيّر الأصناف ولا المخزون. على الجهاز التابع القاعدة هي المركز نفسه.
/// </summary>
public sealed class LabelService(SqlConnectionFactory connections)
{
    private const int MaxResults = 30;
    private const int JobsPage = 50;

    /// <summary>بحث بالرقم أو الاسم: الرقم المطابق أولاً. الأصناف الفعالة فقط.</summary>
    public async Task<object> SearchAsync(PosDeviceContext actor, string? text, CancellationToken cancellationToken)
    {
        var search = PurchaseItemCostRules.Parse(text, exact: false);
        if (search.IsEmpty) return new { items = Array.Empty<object>() };
        await using var connection = await OpenAsync(cancellationToken);
        var ids = new List<Guid>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (@max) item.ItemID
            FROM dbo.Items AS item
            WHERE item.IsActive = 1
              AND (item.ItemNumber IN (@text, @number)
                   OR item.ItemNumber LIKE @like ESCAPE N'\'
                   OR (@words <> N'[]' AND NOT EXISTS (
                        SELECT 1 FROM OPENJSON(@words) AS word
                        WHERE ISNULL(item.ItemNameSearchLoose, N'') NOT LIKE N'%' + word.value COLLATE DATABASE_DEFAULT + N'%' ESCAPE N'\')))
            ORDER BY CASE WHEN item.ItemNumber IN (@text, @number) THEN 0 ELSE 1 END, LEN(item.ItemNumber), item.ItemName, item.ItemNumber;
            """,
            connection))
        {
            command.Parameters.Add("@max", SqlDbType.Int).Value = MaxResults;
            command.Parameters.Add("@text", SqlDbType.NVarChar, 100).Value = search.Text;
            command.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = search.Number;
            command.Parameters.Add("@like", SqlDbType.NVarChar, 400).Value = (object?)search.NumberLike ?? DBNull.Value;
            command.Parameters.Add("@words", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(search.Words);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        }

        return new { items = await DescribeAsync(connection, actor.BranchId, ids, cancellationToken) };
    }

    /// <summary>الأصناف نفسها بسعر اليوم: بعد «تسعير»، ومن فاتورة شراء، ومن «إعادة الطباعة».</summary>
    public async Task<object> ItemsAsync(PosDeviceContext actor, IReadOnlyList<Guid>? itemIds, CancellationToken cancellationToken)
    {
        var ids = (itemIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count > LabelRules.MaxItems) throw new InventoryException($"أقصى عدد في المرة الواحدة {LabelRules.MaxItems} صنف.");
        if (ids.Count == 0) return new { items = Array.Empty<object>() };
        await using var connection = await OpenAsync(cancellationToken);
        return new { items = await DescribeAsync(connection, actor.BranchId, ids, cancellationToken) };
    }

    private static async Task<IReadOnlyList<object>> DescribeAsync(SqlConnection connection, Guid branchId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        // المركز يحفظ حركات كل الفروع في جدول خاص بها، وقاعدة الفرع في جدولها.
        // حركة التحويل تصل المركز مرتين: الأصل ثم صداها من الفرع (Echo)، والصدى لا يُحسب.
        var follower = CentralFollowerRoute.Current is not null;
        var movements = follower ? "dbo.BranchStockMovements" : "dbo.StockMovements";
        var original = follower ? "AND movement.Origin <> N'Echo'" : "";
        var found = new Dictionary<Guid, object>();
        // آخر توريد: آخر فاتورة شراء أو تحويل وارد بقي منه شيء بعد إلغائه أو عكسه. الحركة على الوحدة الداخلية، فتُقسم على ما في العلبة.
        await using var command = new SqlCommand(
            $"""
             SELECT item.ItemID, item.ItemNumber, item.ItemName, item.Color, item.Taste, item.Size, price.Price,
                    supply.Quantity, supply.OccurredAt, stock.Factor
             FROM OPENJSON(@ids) AS wanted
             INNER JOIN dbo.Items AS item ON item.ItemID = TRY_CONVERT(uniqueidentifier, wanted.value)
             OUTER APPLY (
                 SELECT TOP (1) entry.Price FROM dbo.ItemPrices AS entry
                 INNER JOIN dbo.PriceTypes AS kind ON kind.PriceTypeID = entry.PriceTypeID
                 WHERE entry.ItemID = item.ItemID AND kind.PriceCode = @code AND kind.IsActive = 1 AND entry.IsActive = 1
                   AND (entry.BranchID = @branch OR entry.BranchID IS NULL)
                 ORDER BY CASE WHEN entry.BranchID = @branch THEN 0 ELSE 1 END
             ) AS price
             OUTER APPLY (
                 SELECT TOP (1) unit.InternalUnitItemID, unit.UnitsPerPackage
                 FROM dbo.ItemUnits AS unit
                 WHERE unit.ItemID = item.ItemID AND unit.IsActive = 1 AND unit.UnitsPerPackage > 0
                   AND unit.InternalUnitItemID IS NOT NULL AND unit.InternalUnitItemID <> item.ItemID
                 ORDER BY unit.UpdatedAt DESC
             ) AS package
             CROSS APPLY (SELECT ISNULL(package.InternalUnitItemID, item.ItemID) AS ItemID, ISNULL(package.UnitsPerPackage, 1) AS Factor) AS stock
             OUTER APPLY (
                 SELECT TOP (1) SUM(movement.QuantityDelta) AS Quantity, MAX(movement.OccurredAt) AS OccurredAt
                 FROM {movements} AS movement
                 WHERE movement.BranchID = @branch AND movement.ItemID = stock.ItemID AND movement.SourceDocumentID IS NOT NULL
                   AND movement.SourceType IN (N'Purchase', N'PurchaseReturn', N'TransferIn', N'TransferReversal') {original}
                 GROUP BY movement.SourceDocumentID
                 HAVING SUM(movement.QuantityDelta) > 0
                 ORDER BY MAX(movement.OccurredAt) DESC
             ) AS supply;
             """,
            connection) { CommandTimeout = 60 };
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(ids);
        command.Parameters.Add("@code", SqlDbType.NVarChar, 50).Value = PricingResolver.DefaultPriceCode;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int index) => reader.IsDBNull(index) ? null : LabelRules.Cut(reader.GetString(index), 200);
            var id = reader.GetGuid(0);
            decimal? supplied = reader.IsDBNull(7) ? null : reader.GetDecimal(7);
            found[id] = new
            {
                itemId = id,
                itemNumber = reader.GetString(1),
                itemName = Text(2) ?? "",
                details = string.Join(" · ", new[] { Text(5), Text(3), Text(4) }.Where(part => part is not null)),
                price = reader.IsDBNull(6) ? (decimal?)null : reader.GetDecimal(6),
                supplyCount = supplied is decimal quantity ? LabelRules.CountFromSupply(quantity, reader.GetDecimal(9)) : (int?)null,
                supplyAt = reader.IsDBNull(8) ? (DateTime?)null : DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc),
            };
        }

        return ids.Where(found.ContainsKey).Select(id => found[id]).ToList();
    }

    /// <summary>سطر في السجل. إعادة إرسال نفس الطلب لا تكرره.</summary>
    public async Task<object> SaveJobAsync(PosDeviceContext actor, LabelJobRequest job, CancellationToken cancellationToken)
    {
        if (LabelRules.Validate(job) is { } problem) throw new InventoryException(problem);
        await using var connection = await OpenAsync(cancellationToken);
        if (!await ReadyAsync(connection, cancellationToken)) return new { saved = false };
        var lines = job.Lines!
            .Select(line => line with { ItemNumber = LabelRules.Cut(line.ItemNumber, 100), ItemName = LabelRules.Cut(line.ItemName, 300), Details = LabelRules.Cut(line.Details, 300) })
            .ToList();
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.LabelPrintJobs
                (JobID, BusinessID, BranchID, DeviceID, UserID, UserName, Status, StatusNote, PaperName, PrinterName, LabelCount, ItemCount, LinesJson)
            SELECT @job, @business, @branch, @device, @user, @userName, @status, @note, @paper, @printer, @labels, @items, @lines
            WHERE NOT EXISTS (SELECT 1 FROM dbo.LabelPrintJobs WITH (UPDLOCK, HOLDLOCK) WHERE JobID = @job);
            """,
            connection);
        command.Parameters.Add("@job", SqlDbType.UniqueIdentifier).Value = job.JobId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = actor.DeviceId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = actor.UserId;
        command.Parameters.Add("@userName", SqlDbType.NVarChar, 200).Value = LabelRules.Cut(actor.DisplayName, 200) ?? "";
        command.Parameters.Add("@status", SqlDbType.NVarChar, 20).Value = job.Status;
        command.Parameters.Add("@note", SqlDbType.NVarChar, 300).Value = (object?)LabelRules.Cut(job.StatusNote, 300) ?? DBNull.Value;
        command.Parameters.Add("@paper", SqlDbType.NVarChar, 100).Value = LabelRules.Cut(job.PaperName, 100);
        command.Parameters.Add("@printer", SqlDbType.NVarChar, 260).Value = (object?)LabelRules.Cut(job.PrinterName, 260) ?? DBNull.Value;
        command.Parameters.Add("@labels", SqlDbType.Int).Value = lines.Sum(line => line.Count);
        command.Parameters.Add("@items", SqlDbType.Int).Value = lines.Count;
        command.Parameters.Add("@lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(lines, LabelRules.Json);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new { saved = true };
    }

    /// <summary>سجل الفرع، الأحدث أولاً. before: لتحميل ما قبله.</summary>
    public async Task<object> JobsAsync(PosDeviceContext actor, DateTime? before, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var jobs = new List<object>();
        if (!await ReadyAsync(connection, cancellationToken)) return new { jobs, more = false };
        await using var command = new SqlCommand(
            """
            SELECT TOP (@max) job.JobID, job.UserName, job.Status, job.StatusNote, job.PaperName, job.PrinterName, job.LabelCount, job.ItemCount,
                   job.LinesJson, job.CreatedAt, device.DeviceName
            FROM dbo.LabelPrintJobs AS job
            LEFT JOIN dbo.Devices AS device ON device.DeviceID = job.DeviceID
            WHERE job.BusinessID = @business AND job.BranchID = @branch AND (@before IS NULL OR job.CreatedAt < @before)
            ORDER BY job.CreatedAt DESC;
            """,
            connection);
        command.Parameters.Add("@max", SqlDbType.Int).Value = JobsPage + 1;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
        var at = command.Parameters.Add("@before", SqlDbType.DateTime2);
        at.Scale = 3;
        at.Value = before is DateTime value ? value.ToUniversalTime() : DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            jobs.Add(new
            {
                jobId = reader.GetGuid(0),
                userName = reader.GetString(1),
                status = reader.GetString(2),
                statusNote = Text(3),
                paperName = reader.GetString(4),
                printerName = Text(5),
                labelCount = reader.GetInt32(6),
                itemCount = reader.GetInt32(7),
                lines = JsonSerializer.Deserialize<List<LabelJobLine>>(reader.GetString(8), LabelRules.Json) ?? [],
                createdAt = DateTime.SpecifyKind(reader.GetDateTime(9), DateTimeKind.Utc),
                deviceName = Text(10),
            });
        }

        return new { jobs = jobs.Take(JobsPage), more = jobs.Count > JobsPage };
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> ReadyAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.LabelPrintJobs', N'U') IS NULL THEN 0 ELSE 1 END;", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }
}
