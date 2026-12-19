using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Inventory;

/// <summary>
/// الحساب اليومي لأرقام الطلب على المركز (المالك 19 ديسمبر 2026). يعمل مرة في اليوم لكل المنشأة، من أول فرع يصل للمركز.
/// المصادر في آخر 60 يوماً (حتى أمس، بتوقيت فلسطين):
///   * قبل بداية VellPOS في الفرع: أرشيف مبيعات النظام القديم (LegacySalesLines)، والعبوة تتحول إلى حبات صنفها الداخلي.
///   * منذ بداية VellPOS: حركات المخزون على المركز (BranchStockMovements) بالرصيد بعد كل حركة، فتُعرف أيام الانقطاع بالضبط.
///   * مدة التوريد: تواريخ فواتير الشراء المعتمدة للصنف أو لتاجره.
/// النتيجة: ItemReorderBranchStats وItemReorderSettings، وسرعة BranchStockSnapshots = متوسط الطلب اليومي للفرع،
/// مقفلة حتى لا تكتب فوقها نسخة الفرع ولا حساب السرعة القديم.
/// </summary>
public static class ReorderStats
{
    public static async Task<bool> IsReadyAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN OBJECT_ID(N'dbo.ItemReorderBranchStats', N'U') IS NOT NULL
                         AND OBJECT_ID(N'dbo.ReorderStatsStatus', N'U') IS NOT NULL
                         AND OBJECT_ID(N'dbo.LegacySalesLines', N'U') IS NOT NULL
                         AND OBJECT_ID(N'dbo.PurchaseInvoices', N'U') IS NOT NULL
                         AND COL_LENGTH(N'dbo.BranchStockSnapshots', N'SalesRateLocked') IS NOT NULL THEN 1 ELSE 0 END;
            """,
            central);
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    /// <summary>هل حُسب اليوم؟ (لا يُعاد الحساب في اليوم نفسه من فرع آخر.)</summary>
    public static async Task<bool> DoneTodayAsync(SqlConnection central, DateOnly today, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT LastComputedDate FROM dbo.ReorderStatsStatus WHERE StatusID = 1;", central);
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime done && DateOnly.FromDateTime(done) >= today;
    }

    public static async Task<int> RecomputeAsync(SqlConnection central, DateOnly today, CancellationToken cancellationToken)
    {
        var end = today.AddDays(-1);
        var start = end.AddDays(-(ReorderRules.WindowDays - 1));
        var startUtc = InventoryCalendar.StartOfDayUtc(start);
        var endUtc = InventoryCalendar.StartOfDayUtc(today);

        // بداية VellPOS لكل فرع: يوم أول حركة مخزون على المركز. قبلها أرشيف النظام القديم.
        var cutover = new Dictionary<Guid, DateOnly>();
        await using (var command = new SqlCommand("SELECT BranchID, MIN(OccurredAt) FROM dbo.BranchStockMovements GROUP BY BranchID;", central) { CommandTimeout = 120 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                cutover[reader.GetGuid(0)] = LocalDate(reader.GetDateTime(1));
            }
        }

        var series = new Dictionary<(Guid Branch, Guid Item), Series>();
        Series For(Guid branch, Guid item)
        {
            if (!series.TryGetValue((branch, item), out var value)) series[(branch, item)] = value = new Series();
            return value;
        }

        // أرشيف النظام القديم: بيع يومي بوحدة الصنف الداخلي (العبوة × عدد حباتها).
        await using (var command = new SqlCommand(
            """
            SELECT line.BranchID, COALESCE(unit.InternalUnitItemID, line.ItemID), line.SaleDate,
                   SUM(line.Quantity * ISNULL(unit.UnitsPerPackage, 1))
            FROM dbo.LegacySalesLines AS line
            OUTER APPLY (SELECT TOP (1) candidate.InternalUnitItemID, candidate.UnitsPerPackage
                         FROM dbo.ItemUnits AS candidate
                         WHERE candidate.ItemID = line.ItemID AND candidate.IsActive = 1
                           AND candidate.InternalUnitItemID IS NOT NULL AND candidate.InternalUnitItemID <> line.ItemID) AS unit
            WHERE line.SaleDate >= @start AND line.SaleDate <= @end
              AND line.ItemID IS NOT NULL AND line.ItemID <> '00000000-0000-0000-0000-000000000000'
            GROUP BY line.BranchID, COALESCE(unit.InternalUnitItemID, line.ItemID), line.SaleDate;
            """,
            central) { CommandTimeout = 300 })
        {
            command.Parameters.Add("@start", SqlDbType.Date).Value = start.ToDateTime(TimeOnly.MinValue);
            command.Parameters.Add("@end", SqlDbType.Date).Value = end.ToDateTime(TimeOnly.MinValue);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var branch = reader.GetGuid(0);
                var date = DateOnly.FromDateTime(reader.GetDateTime(2));
                if (cutover.TryGetValue(branch, out var vell) && date >= vell) continue;
                var sold = For(branch, reader.GetGuid(1)).LegacySold;
                sold[date] = sold.GetValueOrDefault(date) + reader.GetDecimal(3);
            }
        }

        // حركات VellPOS: الرصيد قبل الفترة، ثم كل حركة بالرصيد بعدها.
        await using (var command = new SqlCommand(
            """
            SELECT BranchID, ItemID, ResultingQuantity FROM (
                SELECT BranchID, ItemID, ResultingQuantity,
                       ROW_NUMBER() OVER (PARTITION BY BranchID, ItemID ORDER BY OccurredAt DESC, CreatedAt DESC) AS Position
                FROM dbo.BranchStockMovements WHERE OccurredAt < @from AND ResultingQuantity IS NOT NULL) AS latest
            WHERE Position = 1;
            """,
            central) { CommandTimeout = 300 })
        {
            command.Parameters.Add("@from", SqlDbType.DateTime2).Value = startUtc;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                For(reader.GetGuid(0), reader.GetGuid(1)).OpeningBalance = reader.GetDecimal(2);
            }
        }

        await using (var command = new SqlCommand(
            """
            SELECT BranchID, ItemID, OccurredAt, SourceType, QuantityDelta, PreviousQuantity, ResultingQuantity
            FROM dbo.BranchStockMovements
            WHERE OccurredAt >= @from AND OccurredAt < @to
            ORDER BY BranchID, ItemID, OccurredAt, CreatedAt;
            """,
            central) { CommandTimeout = 300 })
        {
            command.Parameters.Add("@from", SqlDbType.DateTime2).Value = startUtc;
            command.Parameters.Add("@to", SqlDbType.DateTime2).Value = endUtc;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                For(reader.GetGuid(0), reader.GetGuid(1)).Moves.Add(new Move(
                    LocalDate(reader.GetDateTime(2)),
                    reader.GetString(3),
                    reader.GetDecimal(4),
                    reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                    reader.IsDBNull(6) ? null : reader.GetDecimal(6)));
            }
        }

        // الرصيد الحالي للصفوف بلا حركة في الفترة (رصيد ثابت)، وكل صف له سرعة الآن حتى تُصفَّر إن لم يعد يُباع.
        await using (var command = new SqlCommand(
            """
            SELECT BranchID, ItemID, CASE WHEN IsQuantityInitialized = 1 THEN OnHandQuantity END, DailySalesRate
            FROM dbo.BranchStockSnapshots;
            """,
            central) { CommandTimeout = 300 })
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var branch = reader.GetGuid(0);
                var item = reader.GetGuid(1);
                var current = reader.IsDBNull(2) ? (decimal?)null : reader.GetDecimal(2);
                var rate = reader.IsDBNull(3) ? 0m : reader.GetDecimal(3);
                if (series.TryGetValue((branch, item), out var existing))
                {
                    existing.CurrentBalance = current;
                }
                else if (rate > 0)
                {
                    For(branch, item).CurrentBalance = current;
                }
            }
        }

        var now = DateTime.UtcNow;
        var stats = new DataTable();
        foreach (var (name, kind) in new (string, Type)[]
                 {
                     ("BranchID", typeof(Guid)), ("ItemID", typeof(Guid)), ("WindowDays", typeof(int)), ("InStockDays", typeof(int)),
                     ("SoldQuantity", typeof(decimal)), ("DailyDemand", typeof(decimal)), ("SalesStdDev", typeof(decimal)),
                     ("MaxDailySold", typeof(decimal)), ("CappedDays", typeof(int)), ("SafetyStock", typeof(decimal)),
                     ("ReorderPoint", typeof(decimal)), ("ComputedAt", typeof(DateTime)),
                 })
        {
            stats.Columns.Add(name, kind);
        }

        foreach (var ((branch, item), value) in series)
        {
            var days = value.Days(start, end, cutover.TryGetValue(branch, out var vell) ? vell : null);
            var figures = ReorderRules.Branch(days);
            stats.Rows.Add(branch, item, figures.WindowDays, figures.InStockDays, figures.SoldQuantity, figures.DailyDemand,
                figures.SalesStdDev, figures.MaxDailySold, figures.CappedDays, figures.SafetyStock, figures.ReorderPoint, now);
        }

        // مدة التوريد: تواريخ الفواتير المعتمدة لكل صنف داخلي ولكل تاجر في الفترة، وآخر تاجر للصنف في أي وقت.
        var itemDates = new Dictionary<Guid, List<DateOnly>>();
        var supplierDates = new Dictionary<string, List<DateOnly>>(StringComparer.Ordinal);
        var lastSupplier = new Dictionary<Guid, (string Key, string Name)>();
        await using (var command = new SqlCommand(
            """
            SELECT owner.ItemID, invoice.SupplierKey, invoice.SupplierName, invoice.InvoiceDate,
                   ROW_NUMBER() OVER (PARTITION BY owner.ItemID ORDER BY invoice.InvoiceDate DESC, invoice.CreatedAt DESC) AS Position
            FROM dbo.PurchaseInvoices AS invoice
            INNER JOIN dbo.PurchaseInvoiceLines AS line ON line.InvoiceID = invoice.InvoiceID
            CROSS APPLY (SELECT COALESCE(line.OwnerItemID, line.ItemID) AS ItemID) AS owner
            WHERE invoice.Status = N'Approved' AND owner.ItemID <> '00000000-0000-0000-0000-000000000000';
            """,
            central) { CommandTimeout = 300 })
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var item = reader.GetGuid(0);
                var key = reader.GetString(1);
                var date = DateOnly.FromDateTime(reader.GetDateTime(3));
                if (reader.GetInt64(4) == 1) lastSupplier[item] = (key, reader.GetString(2));
                if (date < start || date > end) continue;
                if (!itemDates.TryGetValue(item, out var list)) itemDates[item] = list = [];
                list.Add(date);
                if (!supplierDates.TryGetValue(key, out var supplier)) supplierDates[key] = supplier = [];
                supplier.Add(date);
            }
        }

        var leads = new DataTable();
        foreach (var (name, kind) in new (string, Type)[]
                 {
                     ("ItemID", typeof(Guid)), ("LeadTimeAutoDays", typeof(decimal)), ("LeadTimeSource", typeof(string)),
                     ("SupplierName", typeof(string)), ("Deliveries", typeof(int)),
                 })
        {
            leads.Columns.Add(name, kind);
        }

        foreach (var item in series.Keys.Select(key => key.Item).Concat(lastSupplier.Keys).Distinct())
        {
            var supplier = lastSupplier.TryGetValue(item, out var found) ? found : ((string Key, string Name)?)null;
            var lead = ReorderRules.AutoLeadTime(
                itemDates.GetValueOrDefault(item) ?? [],
                supplier is { } known ? supplierDates.GetValueOrDefault(known.Key) : null);
            leads.Rows.Add(item, lead.Days, lead.Source, (object?)supplier?.Name ?? DBNull.Value, lead.Deliveries);
        }

        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            await Execute(central, transaction,
                """
                CREATE TABLE #stats (
                    BranchID uniqueidentifier NOT NULL, ItemID uniqueidentifier NOT NULL, WindowDays int NOT NULL, InStockDays int NOT NULL,
                    SoldQuantity decimal(18, 4) NOT NULL, DailyDemand decimal(18, 6) NOT NULL, SalesStdDev decimal(18, 6) NOT NULL,
                    MaxDailySold decimal(18, 4) NOT NULL, CappedDays int NOT NULL, SafetyStock decimal(18, 4) NOT NULL,
                    ReorderPoint decimal(18, 4) NOT NULL, ComputedAt datetime2(0) NOT NULL, PRIMARY KEY (BranchID, ItemID));
                CREATE TABLE #leads (
                    ItemID uniqueidentifier NOT NULL PRIMARY KEY, LeadTimeAutoDays decimal(9, 2) NOT NULL, LeadTimeSource nvarchar(20) NOT NULL,
                    SupplierName nvarchar(200) NULL, Deliveries int NOT NULL);
                """,
                cancellationToken);
            await BulkAsync(central, transaction, "#stats", stats, cancellationToken);
            await BulkAsync(central, transaction, "#leads", leads, cancellationToken);
            await Execute(central, transaction,
                """
                DELETE FROM dbo.ItemReorderBranchStats;
                INSERT INTO dbo.ItemReorderBranchStats
                    (BranchID, ItemID, WindowDays, InStockDays, SoldQuantity, DailyDemand, SalesStdDev, MaxDailySold, CappedDays, SafetyStock, ReorderPoint, ComputedAt)
                SELECT BranchID, ItemID, WindowDays, InStockDays, SoldQuantity, DailyDemand, SalesStdDev, MaxDailySold, CappedDays, SafetyStock, ReorderPoint, ComputedAt
                FROM #stats;

                MERGE dbo.ItemReorderSettings AS target
                USING #leads AS source ON source.ItemID = target.ItemID
                WHEN MATCHED THEN UPDATE SET LeadTimeAutoDays = source.LeadTimeAutoDays, LeadTimeSource = source.LeadTimeSource,
                    SupplierName = source.SupplierName, Deliveries = source.Deliveries, ComputedAt = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (ItemID, LeadTimeAutoDays, LeadTimeSource, SupplierName, Deliveries, ComputedAt)
                    VALUES (source.ItemID, source.LeadTimeAutoDays, source.LeadTimeSource, source.SupplierName, source.Deliveries, SYSUTCDATETIME());

                -- سرعة الفرع المستخدمة في النواقص = متوسط الطلب اليومي على أيام التوفر، ومقفلة على المركز.
                UPDATE snapshot
                SET DailySalesRate = ISNULL(stats.DailyDemand, 0), SalesRateLocked = 1
                FROM dbo.BranchStockSnapshots AS snapshot
                LEFT JOIN #stats AS stats ON stats.BranchID = snapshot.BranchID AND stats.ItemID = snapshot.ItemID;

                MERGE dbo.ReorderStatsStatus AS target
                USING (SELECT CAST(1 AS tinyint) AS StatusID) AS source ON source.StatusID = target.StatusID
                WHEN MATCHED THEN UPDATE SET LastComputedDate = @today, LastComputedAt = SYSUTCDATETIME(), ItemCount = @count
                WHEN NOT MATCHED THEN INSERT (StatusID, LastComputedDate, LastComputedAt, ItemCount) VALUES (1, @today, SYSUTCDATETIME(), @count);
                """,
                cancellationToken,
                command =>
                {
                    command.Parameters.Add("@today", SqlDbType.Date).Value = today.ToDateTime(TimeOnly.MinValue);
                    command.Parameters.Add("@count", SqlDbType.Int).Value = stats.Rows.Count;
                });
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        return stats.Rows.Count;
    }

    private static DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(InventoryCalendar.LocalNow(DateTime.SpecifyKind(utc, DateTimeKind.Utc)));

    private static async Task Execute(SqlConnection central, SqlTransaction transaction, string sql, CancellationToken cancellationToken, Action<SqlCommand>? parameters = null)
    {
        await using var command = new SqlCommand(sql, central, transaction) { CommandTimeout = 300 };
        parameters?.Invoke(command);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BulkAsync(SqlConnection central, SqlTransaction transaction, string table, DataTable rows, CancellationToken cancellationToken)
    {
        if (rows.Rows.Count == 0) return;
        using var bulk = new SqlBulkCopy(central, SqlBulkCopyOptions.Default, transaction) { DestinationTableName = table, BulkCopyTimeout = 300 };
        foreach (DataColumn column in rows.Columns) bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        await bulk.WriteToServerAsync(rows, cancellationToken);
    }

    private sealed record Move(DateOnly Date, string SourceType, decimal Delta, decimal? Previous, decimal? Resulting);

    private sealed class Series
    {
        public Dictionary<DateOnly, decimal> LegacySold { get; } = [];
        public List<Move> Moves { get; } = [];
        public decimal? OpeningBalance { get; set; }
        public decimal? CurrentBalance { get; set; }

        /// <summary>
        /// أيام الفترة: قبل بداية VellPOS في الفرع بيع الأرشيف والتوفر غير معروف؛ بعدها التوفر من الرصيد:
        /// متوفر إذا كان رصيد بداية اليوم أو أي رصيد خلاله أكبر من صفر، أو بيع فيه شيء.
        /// </summary>
        public List<ReorderDay> Days(DateOnly start, DateOnly end, DateOnly? vellStart)
        {
            var days = new List<ReorderDay>();
            var balance = OpeningBalance ?? (Moves.Count > 0 ? Moves[0].Previous : CurrentBalance);
            var index = 0;
            for (var date = start; date <= end; date = date.AddDays(1))
            {
                if (vellStart is not DateOnly vell || date < vell)
                {
                    days.Add(new ReorderDay(date, LegacySold.GetValueOrDefault(date), null));
                    continue;
                }

                var available = balance > 0;
                decimal sold = 0m;
                while (index < Moves.Count && Moves[index].Date <= date)
                {
                    var move = Moves[index++];
                    if (move.SourceType is StockSourceTypes.Sale or StockSourceTypes.SaleReturn) sold -= move.Delta;
                    balance = move.Resulting ?? (balance ?? 0m) + move.Delta;
                    available |= balance > 0;
                }

                days.Add(new ReorderDay(date, sold, available || sold > 0));
            }

            return days;
        }
    }
}
