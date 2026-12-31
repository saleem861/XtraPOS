using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Operations;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Customers;

public sealed record CustomerPurchaseQuery(Guid CustomerId, DateOnly? From, DateOnly? To, string? ItemNumber, int Skip, int Take);

/// <summary>
/// «مشتريات الزبون»: فواتير الزبون من `Sales`/`SaleItems` في كل الفروع (المركز أولاً بمهلة قصيرة، ثم الفرع)،
/// مع النجوم من `CustomerStarThresholds`. الصفوف تُجلب صفحة صفحة، والمجاميع والنجوم باستعلامات تجميع.
/// الجهاز المنفرد (بلا مركز محفوظ) يقرأ قاعدته فقط ولا يرى أي ملاحظة.
/// </summary>
public sealed class CustomerPurchasesService(
    SqlConnectionFactory connections,
    SyncEndpointStore endpoints,
    ILogger<CustomerPurchasesService> logger)
{
    public const string ThresholdsOperationType = "CustomerStarThresholds";
    public const int PageSize = 50;
    internal static readonly TimeSpan CentralTimeout = TimeSpan.FromSeconds(6);

    internal const string CentralUnreachableNotice =
        "تعذر الوصول إلى الإدارة المركزية. تظهر مشتريات الزبون في هذا الفرع فقط.";

    // ------------------------------------------------------------------
    // المشتريات
    // ------------------------------------------------------------------

    public async Task<object> PurchasesAsync(PosDeviceContext actor, bool seeTotals, CustomerPurchaseQuery query, CancellationToken cancellationToken)
    {
        var (connection, source, notice) = await OpenReadAsync(cancellationToken);
        if (source != "central")
        {
            await using var lease = connection;
            return await PurchasesFromAsync(connection, source, notice, actor, seeTotals, query, cancellationToken);
        }

        // المركز أجاب على الاتصال لكن تعطل الاستعلام (انقطاع أو مهلة): نكمل من قاعدة الفرع بدل الخطأ.
        try
        {
            await using var lease = connection;
            return await PurchasesFromAsync(connection, source, notice, actor, seeTotals, query, cancellationToken);
        }
        catch (Exception exception) when (
            exception is SqlException or InvalidOperationException or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation(exception, "Central customer purchases query failed; using the branch database.");
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        return await PurchasesFromAsync(local, "local", CentralUnreachableNotice, actor, seeTotals, query, cancellationToken);
    }

    private async Task<object> PurchasesFromAsync(
        SqlConnection connection,
        string source,
        string? notice,
        PosDeviceContext actor,
        bool seeTotals,
        CustomerPurchaseQuery query,
        CancellationToken cancellationToken)
    {
        var customer = await ReadCustomerAsync(connection, actor.BusinessId, query.CustomerId, cancellationToken);
        if (customer is null && source == "central")
        {
            await using var local = await OpenLocalAsync(cancellationToken);
            customer = await ReadCustomerAsync(local, actor.BusinessId, query.CustomerId, cancellationToken);
        }

        if (customer is null)
        {
            throw new CustomerStarException("الزبون غير موجود.");
        }

        var profit = await ProfitExpressionAsync(connection, cancellationToken);
        var where = new List<string>
        {
            "sale.Status = N'Completed'",
            "sale.BusinessID = @business",
            "sale.CustomerID IN (SELECT c.CustomerID FROM dbo.Customers AS c WHERE c.BusinessID = @business AND (c.CustomerID = @customer OR (@number IS NOT NULL AND c.CustomerNumber = @number)))",
        };
        var parameters = new List<SqlParameter>
        {
            new("@business", SqlDbType.UniqueIdentifier) { Value = actor.BusinessId },
            new("@customer", SqlDbType.UniqueIdentifier) { Value = customer.CustomerId },
            new("@number", SqlDbType.NVarChar, 50) { Value = (object?)customer.CustomerNumber ?? DBNull.Value },
        };
        if (query.From is not null || query.To is not null)
        {
            var (start, end) = SalesInquiryLocal.LocalDayBounds(
                query.From ?? new DateOnly(2000, 1, 1),
                query.To ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)),
                XtraPOS.Api.Endpoints.SalesInquiryEndpoints.BusinessZone());
            where.Add("sale.CompletedAt >= @fromUtc AND sale.CompletedAt < @toUtc");
            parameters.Add(new("@fromUtc", SqlDbType.DateTime2) { Value = start });
            parameters.Add(new("@toUtc", SqlDbType.DateTime2) { Value = end });
        }

        var item = string.IsNullOrWhiteSpace(query.ItemNumber) ? null : query.ItemNumber.Trim();
        if (item is not null)
        {
            where.Add("EXISTS (SELECT 1 FROM dbo.SaleItems AS hit WHERE hit.SaleID = sale.SaleID AND hit.ItemNumberSnapshot = @item)");
            parameters.Add(new("@item", SqlDbType.NVarChar, 100) { Value = item });
        }

        var filter = string.Join(" AND ", where);

        // المجاميع: استعلام تجميع واحد، لا يقرأ الصفوف.
        int count;
        decimal salesTotal;
        decimal? earnTotal = null;
        decimal? itemQuantity = null;
        decimal? itemTotal = null;
        string? itemName = null;
        await using (var totals = new SqlCommand(
            $"""
             SELECT COUNT(*), COALESCE(SUM(sale.Total), 0)
             FROM dbo.Sales AS sale
             WHERE {filter};
             """,
            connection))
        {
            AddAll(totals, parameters);
            await using var reader = await totals.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            count = reader.GetInt32(0);
            salesTotal = reader.GetDecimal(1);
        }

        if ((seeTotals && profit is not null) || item is not null)
        {
            await using var lineTotals = new SqlCommand(
                $"""
                 SELECT {(seeTotals && profit is not null ? $"SUM({profit})" : "CAST(NULL AS decimal(19, 4))")},
                        {(item is not null ? "SUM(CASE WHEN line.ItemNumberSnapshot = @item THEN line.Quantity ELSE 0 END)" : "CAST(NULL AS decimal(19, 4))")},
                        {(item is not null ? "SUM(CASE WHEN line.ItemNumberSnapshot = @item THEN line.LineTotal ELSE 0 END)" : "CAST(NULL AS decimal(19, 4))")},
                        {(item is not null ? "MAX(CASE WHEN line.ItemNumberSnapshot = @item THEN line.ItemNameSnapshot END)" : "CAST(NULL AS nvarchar(500))")}
                 FROM dbo.SaleItems AS line
                 INNER JOIN dbo.Sales AS sale ON sale.SaleID = line.SaleID
                 WHERE {filter};
                 """,
                connection);
            AddAll(lineTotals, parameters);
            await using var reader = await lineTotals.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                earnTotal = reader.IsDBNull(0) ? null : reader.GetDecimal(0);
                itemQuantity = reader.IsDBNull(1) ? null : reader.GetDecimal(1);
                itemTotal = reader.IsDBNull(2) ? null : reader.GetDecimal(2);
                itemName = reader.IsDBNull(3) ? null : reader.GetString(3);
            }
        }

        // أرشيف مبيعات النظام القديم (على المركز فقط، والجهاز التابع يقرأ المركز مباشرة): فواتير الزبون قبل VellPOS،
        // بالفلاتر نفسها، بعد مبيعات VellPOS.
        LegacyFilter? legacy = null;
        if (await LegacyArchiveExistsAsync(connection, cancellationToken))
        {
            legacy = BuildLegacyFilter(actor.BusinessId, customer, query.From, query.To, item);
        }

        var legacyLineTotal = 0;
        if (legacy is not null)
        {
            var archive = await LegacyTotalsAsync(connection, legacy, item is not null, cancellationToken);
            count += archive.Count;
            salesTotal += archive.Sales;
            if (seeTotals) earnTotal = (earnTotal ?? 0m) + archive.Earn;
            if (item is not null)
            {
                itemQuantity = (itemQuantity ?? 0m) + archive.ItemQuantity;
                itemTotal = (itemTotal ?? 0m) + archive.ItemTotal;
                itemName ??= archive.ItemName;
            }

            legacyLineTotal = archive.Lines;
        }

        // صفحة واحدة من أسطر الأصناف (لا الفواتير): أسطر VellPOS الأحدث أولاً ثم أسطر الأرشيف القديم.
        // مع رقم صنف تُعرض أسطر هذا الصنف وحده.
        var skip = Math.Max(0, query.Skip);
        var take = Math.Clamp(query.Take, 1, PageSize);
        var lines = new List<object>();
        var lineFilter = item is not null ? " AND line.ItemNumberSnapshot = @item" : "";
        int newLineTotal;
        await using (var countLines = new SqlCommand(
            $"""
             SELECT COUNT(*)
             FROM dbo.SaleItems AS line
             INNER JOIN dbo.Sales AS sale ON sale.SaleID = line.SaleID
             WHERE {filter}{lineFilter};
             """,
            connection))
        {
            AddAll(countLines, parameters);
            newLineTotal = Convert.ToInt32(await countLines.ExecuteScalarAsync(cancellationToken));
        }

        var lineTotal = newLineTotal + legacyLineTotal;
        var (newSkip, newTake, legacySkip, legacyTake) = XtraPOS.Api.Sales.LegacySalesInquiry.SplitPage(newLineTotal, skip, take);
        if (newTake > 0)
        {
            await using var page = new SqlCommand(
                $"""
                 SELECT line.SaleItemID, sale.SaleID, sale.SaleNumber, sale.CompletedAt, branch.BranchName, station.StationNumber, station.StationName,
                        COALESCE(cashier.DisplayName, N''), line.ItemNumberSnapshot, line.ItemNameSnapshot, line.Quantity, line.UnitPrice, line.LineTotal,
                        {(seeTotals && profit is not null ? profit : "CAST(NULL AS decimal(19, 4))")} AS Earn
                 FROM dbo.SaleItems AS line
                 INNER JOIN dbo.Sales AS sale ON sale.SaleID = line.SaleID
                 LEFT JOIN dbo.Branches AS branch ON branch.BranchID = sale.BranchID
                 LEFT JOIN dbo.POSStations AS station ON station.StationID = sale.POSStationID
                 LEFT JOIN dbo.Users AS cashier ON cashier.UserID = sale.CashierUserID
                 WHERE {filter}{lineFilter}
                 ORDER BY sale.CompletedAt DESC, sale.SaleNumber DESC, line.LineNumber
                 OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                 """,
                connection);
            AddAll(page, parameters);
            page.Parameters.Add(new SqlParameter("@skip", SqlDbType.Int) { Value = newSkip });
            page.Parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = newTake });
            await using var reader = await page.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add(new
                {
                    lineId = reader.GetGuid(0).ToString(),
                    saleId = (Guid?)reader.GetGuid(1),
                    legacyInvoiceId = (long?)null,
                    legacy = false,
                    saleNumber = reader.GetInt64(2),
                    completedAt = reader.IsDBNull(3) ? (DateTime?)null : reader.GetDateTime(3),
                    branchName = reader.IsDBNull(4) ? null : reader.GetString(4),
                    stationNumber = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5),
                    stationName = reader.IsDBNull(6) ? null : reader.GetString(6),
                    cashier = reader.GetString(7),
                    itemNumber = reader.GetString(8),
                    itemName = reader.GetString(9),
                    quantity = reader.GetDecimal(10),
                    unitPrice = reader.GetDecimal(11),
                    total = reader.GetDecimal(12),
                    earn = reader.IsDBNull(13) ? (decimal?)null : reader.GetDecimal(13),
                });
            }
        }

        if (legacy is not null && legacyTake > 0 && legacyLineTotal > 0)
        {
            lines.AddRange(await LegacyLinesAsync(connection, legacy, seeTotals, legacySkip, legacyTake, cancellationToken));
        }

        var hasMore = skip + lines.Count < lineTotal;
        // النجوم تُحسب مرة مع الصفحة الأولى فقط.
        CustomerStarStanding? stars = null;
        if (skip == 0)
        {
            var thresholds = await ReadThresholdsAsync(connection, actor.BusinessId, cancellationToken) ?? CustomerStarRules.Default;
            stars = await StandingAsync(connection, actor.BusinessId, customer, thresholds, cancellationToken);
            if (!seeTotals)
            {
                // الكاشير يرى النجوم والاتجاه فقط، لا المبالغ.
                stars = stars with { WindowTotal = 0m, PreviousTotal = 0m, NextStarAt = null, NeededForNext = null };
            }
        }

        return new
        {
            source,
            notice,
            customer,
            seeTotals,
            totals = new
            {
                count,
                lineCount = lineTotal,
                salesTotal = seeTotals ? salesTotal : (decimal?)null,
                earnTotal = seeTotals ? earnTotal : null,
                itemNumber = item,
                itemName,
                itemQuantity,
                itemTotal = seeTotals ? itemTotal : null,
            },
            stars,
            skip,
            hasMore,
            lines,
        };
    }

    private static async Task<CustomerStarStanding> StandingAsync(
        SqlConnection connection,
        Guid businessId,
        PurchaseCustomer customer,
        CustomerStarThresholds thresholds,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await using var command = new SqlCommand(
            """
            SELECT COALESCE(SUM(CASE WHEN sale.CompletedAt >= @windowStart THEN sale.Total END), 0),
                   COALESCE(SUM(CASE WHEN sale.CompletedAt < @windowStart THEN sale.Total END), 0)
            FROM dbo.Sales AS sale
            WHERE sale.Status = N'Completed'
              AND sale.BusinessID = @business
              AND sale.CompletedAt >= @previousStart
              AND sale.CustomerID IN (SELECT c.CustomerID FROM dbo.Customers AS c WHERE c.BusinessID = @business AND (c.CustomerID = @customer OR (@number IS NOT NULL AND c.CustomerNumber = @number)));
            """,
            connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = customer.CustomerId;
        command.Parameters.Add("@number", SqlDbType.NVarChar, 50).Value = (object?)customer.CustomerNumber ?? DBNull.Value;
        command.Parameters.Add("@windowStart", SqlDbType.DateTime2).Value = now.AddDays(-thresholds.WindowDays);
        command.Parameters.Add("@previousStart", SqlDbType.DateTime2).Value = now.AddDays(-2 * thresholds.WindowDays);
        decimal window;
        decimal previous;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            window = reader.GetDecimal(0);
            previous = reader.GetDecimal(1);
        }

        // مشتريات النظام القديم (حتى 10 ديسمبر 2026) تدخل في النجوم أيضاً، بتاريخها المحلي.
        if (await LegacyArchiveExistsAsync(connection, cancellationToken))
        {
            await using var archive = new SqlCommand(
                """
                SELECT COALESCE(SUM(CASE WHEN invoice.SaleDate >= @windowDate THEN invoice.ItemsTotal END), 0),
                       COALESCE(SUM(CASE WHEN invoice.SaleDate < @windowDate THEN invoice.ItemsTotal END), 0)
                FROM dbo.LegacySalesInvoices AS invoice
                WHERE invoice.BusinessID = @business
                  AND invoice.SaleDate >= @previousDate
                  AND invoice.CustomerID IN (SELECT c.CustomerID FROM dbo.Customers AS c WHERE c.BusinessID = @business AND (c.CustomerID = @customer OR (@number IS NOT NULL AND c.CustomerNumber = @number)));
                """,
                connection);
            archive.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            archive.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = customer.CustomerId;
            archive.Parameters.Add("@number", SqlDbType.NVarChar, 50).Value = (object?)customer.CustomerNumber ?? DBNull.Value;
            archive.Parameters.Add("@windowDate", SqlDbType.Date).Value = now.AddDays(-thresholds.WindowDays).Date;
            archive.Parameters.Add("@previousDate", SqlDbType.Date).Value = now.AddDays(-2 * thresholds.WindowDays).Date;
            await using var reader = await archive.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            window += reader.GetDecimal(0);
            previous += reader.GetDecimal(1);
        }

        return CustomerStarRules.Standing(window, previous, thresholds);
    }

    /// <summary>
    /// «توجيه التحقق»: مشتريات الزبون (بكل أرقامه) خلال آخر عدد من الأيام لكل مدة مطلوبة: العدد والمجموع والربح وأول وآخر فاتورة.
    /// المركز أولاً (كل الفروع)، وإلا قاعدة الفرع.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, XtraPOS.Api.Membership.CustomerRoutingFacts>> RoutingFactsAsync(
        Guid businessId,
        Guid customerId,
        IEnumerable<int> windows,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, XtraPOS.Api.Membership.CustomerRoutingFacts>();
        var wanted = windows.Distinct().ToArray();
        if (wanted.Length == 0) return result;
        var (connection, source, _) = await OpenReadAsync(cancellationToken);
        await using var lease = connection;
        var customer = await ReadCustomerAsync(connection, businessId, customerId, cancellationToken);
        if (customer is null && source == "central")
        {
            await using var local = await OpenLocalAsync(cancellationToken);
            customer = await ReadCustomerAsync(local, businessId, customerId, cancellationToken);
        }

        if (customer is null)
        {
            foreach (var window in wanted) result[window] = XtraPOS.Api.Membership.CustomerRoutingFacts.Empty;
            return result;
        }

        var profit = await ProfitExpressionAsync(connection, cancellationToken);
        // أرشيف مبيعات النظام القديم موجود على المركز فقط (LegacySalesInvoices)، وأوقاته محلية.
        var legacy = await TableExistsAsync(connection, "dbo.LegacySalesInvoices", cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var window in wanted)
        {
            await using var command = new SqlCommand(
                $"""
                 SELECT COUNT(*), COALESCE(SUM(sale.Total), 0), MIN(sale.CompletedAt), MAX(sale.CompletedAt),
                        {(profit is null ? "CAST(NULL AS decimal(19, 4))" : $"(SELECT SUM({profit}) FROM dbo.SaleItems AS line WHERE line.SaleID IN (SELECT inner_sale.SaleID FROM dbo.Sales AS inner_sale WHERE inner_sale.Status = N'Completed' AND inner_sale.BusinessID = @business AND inner_sale.CompletedAt >= @since AND inner_sale.CustomerID IN (SELECT c.CustomerID FROM dbo.Customers AS c WHERE c.BusinessID = @business AND (c.CustomerID = @customer OR (@number IS NOT NULL AND c.CustomerNumber = @number)))))")}
                 FROM dbo.Sales AS sale
                 WHERE sale.Status = N'Completed'
                   AND sale.BusinessID = @business
                   AND sale.CompletedAt >= @since
                   AND sale.CustomerID IN (SELECT c.CustomerID FROM dbo.Customers AS c WHERE c.BusinessID = @business AND (c.CustomerID = @customer OR (@number IS NOT NULL AND c.CustomerNumber = @number)));
                 """,
                connection);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = customer.CustomerId;
            command.Parameters.Add("@number", SqlDbType.NVarChar, 50).Value = (object?)customer.CustomerNumber ?? DBNull.Value;
            command.Parameters.Add("@since", SqlDbType.DateTime2).Value = now.AddDays(-window);
            XtraPOS.Api.Membership.CustomerRoutingFacts facts;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                facts = new XtraPOS.Api.Membership.CustomerRoutingFacts(
                    reader.GetInt32(0),
                    reader.GetDecimal(1),
                    reader.IsDBNull(4) ? null : reader.GetDecimal(4),
                    reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3));
            }

            if (legacy)
            {
                await using var archive = new SqlCommand(
                    """
                    SELECT COUNT(*), COALESCE(SUM(invoice.ItemsTotal), 0), COALESCE(SUM(invoice.ProfitTotal), 0),
                           MIN(COALESCE(invoice.SoldAtLocal, CAST(invoice.SaleDate AS datetime2(0)))),
                           MAX(COALESCE(invoice.SoldAtLocal, CAST(invoice.SaleDate AS datetime2(0))))
                    FROM dbo.LegacySalesInvoices AS invoice
                    WHERE invoice.BusinessID = @business
                      AND invoice.SaleDate >= @sinceDate
                      AND invoice.CustomerID IN (SELECT c.CustomerID FROM dbo.Customers AS c WHERE c.BusinessID = @business AND (c.CustomerID = @customer OR (@number IS NOT NULL AND c.CustomerNumber = @number)));
                    """,
                    connection);
                archive.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
                archive.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = customer.CustomerId;
                archive.Parameters.Add("@number", SqlDbType.NVarChar, 50).Value = (object?)customer.CustomerNumber ?? DBNull.Value;
                archive.Parameters.Add("@sinceDate", SqlDbType.Date).Value = now.AddDays(-window).Date;
                await using var reader = await archive.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                facts = facts.Plus(new XtraPOS.Api.Membership.CustomerRoutingFacts(
                    reader.GetInt32(0),
                    reader.GetDecimal(1),
                    reader.GetDecimal(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                    reader.IsDBNull(4) ? null : reader.GetDateTime(4)));
            }

            result[window] = facts;
        }

        return result;
    }

    public sealed record PurchaseCustomer(Guid CustomerId, string? CustomerNumber, string Name, string? Phone);

    private static async Task<PurchaseCustomer?> ReadCustomerAsync(SqlConnection connection, Guid businessId, Guid customerId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CustomerID, CustomerNumber, Name, Phone FROM dbo.Customers WHERE CustomerID = @id AND BusinessID = @business;",
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = customerId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new PurchaseCustomer(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    /// <summary>ربح السطر كما حُفظ وقت البيع، أو السعر ناقص تكلفة الوحدة المحفوظة.</summary>
    internal static async Task<string?> ProfitExpressionAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var hasProfit = await ColumnExistsAsync(connection, "dbo.SaleItems", "LineProfitSnapshot", cancellationToken);
        var hasUnitCost = await ColumnExistsAsync(connection, "dbo.SaleItems", "UnitCostSnapshot", cancellationToken);
        return (hasProfit, hasUnitCost) switch
        {
            (true, true) => "COALESCE(line.LineProfitSnapshot, line.LineTotal - line.UnitCostSnapshot * line.Quantity)",
            (true, false) => "line.LineProfitSnapshot",
            (false, true) => "line.LineTotal - line.UnitCostSnapshot * line.Quantity",
            _ => null,
        };
    }

    // ------------------------------------------------------------------
    // حدود النجوم
    // ------------------------------------------------------------------

    public async Task<CustomerStarThresholds> ThresholdsAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        var central = await OpenCentralAsync(cancellationToken);
        if (central is not null)
        {
            await using (central)
            {
                try
                {
                    await CopyNewestFromCentralAsync(central, local, actor.BusinessId, cancellationToken);
                }
                catch (SqlException exception)
                {
                    logger.LogInformation(exception, "Central star thresholds were not readable; using the branch copy.");
                }
            }
        }

        return await ReadThresholdsAsync(local, actor.BusinessId, cancellationToken) ?? CustomerStarRules.Default;
    }

    public async Task<object> SaveThresholdsAsync(PosDeviceContext actor, CustomerStarThresholds wanted, CancellationToken cancellationToken)
    {
        await using var branch = await OpenLocalAsync(cancellationToken);
        if (!await TableExistsAsync(branch, "dbo.CustomerStarThresholds", cancellationToken))
        {
            throw new CustomerStarException("قاعدة هذا الفرع لم تُحدَّث بعد لنجوم الزبائن (الترحيل 052).");
        }

        var id = Guid.NewGuid();
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null)
        {
            // الجهاز التابع بلا قاعدة: تُكتب الحدود على المركز مباشرة مُرحَّلةً، فلا سجل ترحيل.
            await using var direct = (SqlTransaction)await branch.BeginTransactionAsync(cancellationToken);
            await InsertThresholdsAsync(branch, direct, id, actor.BusinessId, wanted, actor.UserId, actor.DisplayName, "Branch", relayed: true, DateTime.UtcNow, cancellationToken);
            await direct.CommitAsync(cancellationToken);
            return new { thresholdId = id, relayed = true, message = "تم حفظ حدود النجوم على الإدارة المركزية مباشرة." };
        }

        await using (var transaction = (SqlTransaction)await branch.BeginTransactionAsync(cancellationToken))
        {
            await InsertThresholdsAsync(branch, transaction, id, actor.BusinessId, wanted, actor.UserId, actor.DisplayName, "Branch", relayed: false, DateTime.UtcNow, cancellationToken);
            await BranchOperationLog.EnqueueAsync(branch, transaction, new BranchOperationDraft(
                id,
                ThresholdsOperationType,
                id.ToString("N"),
                $"حدود نجوم الزبائن — {wanted.WindowDays} يوماً",
                "CustomerStarThresholds",
                id,
                actor.BranchId,
                actor.UserId,
                actor.StationId), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var relayed = false;
        var central = await OpenCentralAsync(cancellationToken);
        if (central is not null)
        {
            await using (central)
            {
                try
                {
                    relayed = await RelayThresholdsAsync(central, branch, id, cancellationToken);
                }
                catch (SqlException exception)
                {
                    logger.LogInformation(exception, "Star thresholds {Id} stay queued for relay.", id);
                }
            }
        }
        else if (await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken) is null)
        {
            // جهاز منفرد: لا مركز يُرحَّل إليه، فلا تبقى العملية معلّقة في سجل الترحيل.
            await BranchOperationLog.MarkAsync(branch, null, id, "Completed", "جهاز منفرد: حُفظت الحدود على هذا الجهاز فقط.", cancellationToken);
        }

        return new
        {
            thresholdId = id,
            relayed,
            message = relayed ? "تم حفظ حدود النجوم ووصلت إلى الإدارة المركزية." : "تم حفظ حدود النجوم على هذا الجهاز.",
        };
    }

    public static async Task<string?> RelayLoggedAsync(SqlConnection central, SqlConnection branch, CancellationToken cancellationToken)
    {
        Guid id;
        await using (var read = new SqlCommand(
            """
            SELECT TOP (1) OperationID FROM dbo.BranchOperationLog
            WHERE Status NOT IN (N'Completed', N'Cancelled') AND OperationType = @type
            ORDER BY Serial;
            """,
            branch))
        {
            read.Parameters.Add("@type", SqlDbType.NVarChar, 40).Value = ThresholdsOperationType;
            if (await read.ExecuteScalarAsync(cancellationToken) is not Guid found) return null;
            id = found;
        }

        try
        {
            return await RelayThresholdsAsync(central, branch, id, cancellationToken) ? "Completed" : "Blocked";
        }
        catch (SqlException exception) when (exception.Number == 208)
        {
            await BranchOperationLog.MarkAsync(branch, null, id, "Blocked", "جدول نجوم الزبائن غير موجود على المركز بعد (الترحيل 037).", cancellationToken);
            return "Blocked";
        }
    }

    private static async Task<bool> RelayThresholdsAsync(SqlConnection central, SqlConnection branch, Guid id, CancellationToken cancellationToken)
    {
        var row = await ReadRowAsync(branch, id, cancellationToken);
        if (row is null)
        {
            await BranchOperationLog.MarkAsync(branch, null, id, "Blocked", "حدود النجوم غير موجودة على هذا الفرع.", cancellationToken);
            return false;
        }

        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken))
        {
            await InsertThresholdsAsync(central, transaction, id, row.BusinessId, row.Thresholds, row.UserId, row.Thresholds.UpdatedByName, "Branch", relayed: true, row.CreatedAt, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await using (var mark = new SqlCommand("UPDATE dbo.CustomerStarThresholds SET RelayedAt = SYSUTCDATETIME() WHERE ThresholdID = @id AND RelayedAt IS NULL;", branch))
        {
            mark.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        await BranchOperationLog.MarkAsync(branch, null, id, "Completed", "تم ترحيل حدود نجوم الزبائن إلى المركز.", cancellationToken);
        return true;
    }

    /// <summary>أحدث صف على المركز يُنسخ إلى الفرع إن لم يكن عنده، فيعمل الفرع بالحدود نفسها حتى بلا اتصال لاحقاً.</summary>
    private static async Task CopyNewestFromCentralAsync(SqlConnection central, SqlConnection local, Guid businessId, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(central, "dbo.CustomerStarThresholds", cancellationToken)
            || !await TableExistsAsync(local, "dbo.CustomerStarThresholds", cancellationToken))
        {
            return;
        }

        Guid? newest;
        await using (var read = new SqlCommand(
            "SELECT TOP (1) ThresholdID FROM dbo.CustomerStarThresholds WHERE BusinessID = @business ORDER BY CreatedAt DESC, ThresholdID DESC;",
            central))
        {
            read.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            newest = await read.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        if (newest is null) return;
        var row = await ReadRowAsync(central, newest.Value, cancellationToken);
        if (row is null) return;
        await using var transaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken);
        await InsertThresholdsAsync(local, transaction, newest.Value, businessId, row.Thresholds, row.UserId, row.Thresholds.UpdatedByName, "Central", relayed: true, row.CreatedAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private sealed record ThresholdRow(Guid BusinessId, CustomerStarThresholds Thresholds, Guid? UserId, DateTime CreatedAt);

    private static async Task<ThresholdRow?> ReadRowAsync(SqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT BusinessID, WindowDays, OneStar, TwoStars, ThreeStars, FourStars, FiveStars, CreatedAt, CreatedByUserID, CreatedByName
            FROM dbo.CustomerStarThresholds WHERE ThresholdID = @id;
            """,
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var thresholds = new CustomerStarThresholds(
            reader.GetInt32(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetDecimal(6),
            false, reader.GetDateTime(7), reader.IsDBNull(9) ? null : reader.GetString(9));
        return new ThresholdRow(reader.GetGuid(0), thresholds, reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetDateTime(7));
    }

    private static async Task<CustomerStarThresholds?> ReadThresholdsAsync(SqlConnection connection, Guid businessId, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "dbo.CustomerStarThresholds", cancellationToken)) return null;
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) WindowDays, OneStar, TwoStars, ThreeStars, FourStars, FiveStars, CreatedAt, CreatedByName
            FROM dbo.CustomerStarThresholds
            WHERE BusinessID = @business
            ORDER BY CreatedAt DESC, ThresholdID DESC;
            """,
            connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new CustomerStarThresholds(
            reader.GetInt32(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5),
            false, reader.GetDateTime(6), reader.IsDBNull(7) ? null : reader.GetString(7));
    }

    private static async Task InsertThresholdsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid id,
        Guid businessId,
        CustomerStarThresholds thresholds,
        Guid? userId,
        string? userName,
        string source,
        bool relayed,
        DateTime createdAt,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.CustomerStarThresholds WITH (UPDLOCK, HOLDLOCK) WHERE ThresholdID = @id)
                INSERT INTO dbo.CustomerStarThresholds
                    (ThresholdID, BusinessID, WindowDays, OneStar, TwoStars, ThreeStars, FourStars, FiveStars, CreatedAt, CreatedByUserID, CreatedByName, Source, RelayedAt)
                VALUES
                    (@id, @business, @window, @one, @two, @three, @four, @five, @created, @user, @userName, @source,
                     CASE WHEN @relayed = 1 THEN SYSUTCDATETIME() ELSE NULL END);
            """,
            connection,
            transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@window", SqlDbType.Int).Value = thresholds.WindowDays;
        AddMoney(command, "@one", thresholds.OneStar);
        AddMoney(command, "@two", thresholds.TwoStars);
        AddMoney(command, "@three", thresholds.ThreeStars);
        AddMoney(command, "@four", thresholds.FourStars);
        AddMoney(command, "@five", thresholds.FiveStars);
        command.Parameters.Add("@created", SqlDbType.DateTime2).Value = createdAt;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = (object?)userId ?? DBNull.Value;
        command.Parameters.Add("@userName", SqlDbType.NVarChar, 200).Value = (object?)userName ?? DBNull.Value;
        command.Parameters.Add("@source", SqlDbType.NVarChar, 20).Value = source;
        command.Parameters.Add("@relayed", SqlDbType.Bit).Value = relayed;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ------------------------------------------------------------------
    // الاتصال
    // ------------------------------------------------------------------

    /// <summary>
    /// المركز أولاً. بلا مركز محفوظ (جهاز منفرد) تُقرأ القاعدة المحلية دون أي ملاحظة،
    /// ومع مركز محفوظ لا يجيب تظهر ملاحظة الانقطاع.
    /// </summary>
    internal async Task<(SqlConnection Connection, string Source, string? Notice)> OpenReadAsync(CancellationToken cancellationToken)
    {
        if (await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken) is null)
        {
            return (await OpenLocalAsync(cancellationToken), "local", null);
        }

        var central = await OpenCentralAsync(cancellationToken);
        return central is null
            ? (await OpenLocalAsync(cancellationToken), "local", CentralUnreachableNotice)
            : (central, "central", null);
    }

    internal async Task<SqlConnection> OpenLocalAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    internal async Task<SqlConnection?> OpenCentralAsync(CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CentralTimeout);
        try
        {
            var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, timeout.Token);
            if (settings is null) return null;
            var builder = new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName))
            {
                ConnectTimeout = XtraPOS.Api.Sync.CentralReachability.ConnectTimeout((int)CentralTimeout.TotalSeconds),
            };
            var connection = new SqlConnection(builder.ConnectionString);
            try
            {
                await connection.OpenAsync(timeout.Token);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
        catch (Exception exception) when (
            exception is SqlException or InvalidOperationException or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation(exception, "Central was not reachable for customer purchases; using the branch database.");
            return null;
        }
    }

    // ------------------------------------------------------------------
    // أرشيف النظام القديم (LegacySalesInvoices/LegacySalesLines على المركز)
    // ------------------------------------------------------------------

    internal sealed record LegacyFilter(string InvoiceWhere, string LineWhere, List<SqlParameter> Parameters);

    private sealed record LegacyTotals(int Count, decimal Sales, decimal Earn, int Lines, decimal ItemQuantity, decimal ItemTotal, string? ItemName);

    /// <summary>
    /// شروط فواتير الزبون في الأرشيف: الزبون نفسه أو أي زبون بالرقم نفسه، تاريخ محلي، وصنف بالرقم تماماً.
    /// الفواتير بلا أسطر (طلبيات المخزن للفروع) لا تُحسب.
    /// </summary>
    internal static LegacyFilter BuildLegacyFilter(Guid businessId, PurchaseCustomer customer, DateOnly? from, DateOnly? to, string? item)
    {
        var clauses = new List<string>
        {
            "invoice.BusinessID = @lgBusiness",
            "invoice.LineCount > 0",
            "invoice.CustomerID IN (SELECT c.CustomerID FROM dbo.Customers AS c WHERE c.BusinessID = @lgBusiness AND (c.CustomerID = @lgCustomer OR (@lgNumber IS NOT NULL AND c.CustomerNumber = @lgNumber)))",
        };
        var parameters = new List<SqlParameter>
        {
            new("@lgBusiness", SqlDbType.UniqueIdentifier) { Value = businessId },
            new("@lgCustomer", SqlDbType.UniqueIdentifier) { Value = customer.CustomerId },
            new("@lgNumber", SqlDbType.NVarChar, 50) { Value = (object?)customer.CustomerNumber ?? DBNull.Value },
        };
        if (from is not null || to is not null)
        {
            clauses.Add("invoice.SaleDate >= @lgFrom AND invoice.SaleDate <= @lgTo");
            parameters.Add(new("@lgFrom", SqlDbType.Date) { Value = (from ?? new DateOnly(2000, 1, 1)).ToDateTime(TimeOnly.MinValue) });
            parameters.Add(new("@lgTo", SqlDbType.Date) { Value = (to ?? new DateOnly(2100, 1, 1)).ToDateTime(TimeOnly.MinValue) });
        }

        var lineWhere = "";
        if (item is not null)
        {
            clauses.Add("EXISTS (SELECT 1 FROM dbo.LegacySalesLines AS hit WHERE hit.LegacyInvoiceID = invoice.LegacyInvoiceID AND hit.ItemNumber = @lgItem)");
            lineWhere = " AND legacyLine.ItemNumber = @lgItem";
            parameters.Add(new("@lgItem", SqlDbType.NVarChar, 200) { Value = item });
        }

        return new LegacyFilter(string.Join(" AND ", clauses), lineWhere, parameters);
    }

    private static async Task<bool> LegacyArchiveExistsAsync(SqlConnection connection, CancellationToken cancellationToken) =>
        await TableExistsAsync(connection, "dbo.LegacySalesInvoices", cancellationToken)
        && await TableExistsAsync(connection, "dbo.LegacySalesLines", cancellationToken);

    private static async Task<LegacyTotals> LegacyTotalsAsync(SqlConnection connection, LegacyFilter filter, bool withItem, CancellationToken cancellationToken)
    {
        int count;
        decimal sales;
        decimal earn;
        await using (var invoices = new SqlCommand(
            $"""
             SELECT COUNT(*), COALESCE(SUM(invoice.ItemsTotal), 0), COALESCE(SUM(invoice.ProfitTotal), 0)
             FROM dbo.LegacySalesInvoices AS invoice
             WHERE {filter.InvoiceWhere};
             """,
            connection) { CommandTimeout = 60 })
        {
            AddAll(invoices, filter.Parameters);
            await using var reader = await invoices.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            count = reader.GetInt32(0);
            sales = reader.GetDecimal(1);
            earn = reader.GetDecimal(2);
        }

        await using var lines = new SqlCommand(
            $"""
             SELECT COUNT(*), COALESCE(SUM(legacyLine.Quantity), 0), COALESCE(SUM(legacyLine.LineTotal), 0), MAX(legacyLine.ItemName)
             FROM dbo.LegacySalesLines AS legacyLine
             INNER JOIN dbo.LegacySalesInvoices AS invoice ON invoice.LegacyInvoiceID = legacyLine.LegacyInvoiceID
             WHERE {filter.InvoiceWhere}{filter.LineWhere};
             """,
            connection) { CommandTimeout = 60 };
        AddAll(lines, filter.Parameters);
        await using var lineReader = await lines.ExecuteReaderAsync(cancellationToken);
        await lineReader.ReadAsync(cancellationToken);
        return new LegacyTotals(
            count,
            sales,
            earn,
            lineReader.GetInt32(0),
            withItem ? lineReader.GetDecimal(1) : 0m,
            withItem ? lineReader.GetDecimal(2) : 0m,
            withItem && !lineReader.IsDBNull(3) ? lineReader.GetString(3) : null);
    }

    private static async Task<List<object>> LegacyLinesAsync(SqlConnection connection, LegacyFilter filter, bool seeTotals, int skip, int take, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
             SELECT legacyLine.LegacyLineID, invoice.LegacyInvoiceID, invoice.LegacyOrderID,
                    COALESCE(invoice.SoldAtLocal, DATEADD(second, COALESCE(DATEDIFF(second, CAST('00:00:00' AS time(0)), invoice.SaleTime), 0), CAST(invoice.SaleDate AS datetime2(0)))),
                    branch.BranchName, invoice.LegacyPOSNumber, COALESCE(cashier.DisplayName, invoice.CashierName, N''),
                    COALESCE(legacyLine.ItemNumber, N''), COALESCE(legacyLine.ItemName, N''), legacyLine.Quantity, COALESCE(legacyLine.UnitPrice, 0),
                    legacyLine.LineTotal, legacyLine.LineProfit
             FROM dbo.LegacySalesLines AS legacyLine
             INNER JOIN dbo.LegacySalesInvoices AS invoice ON invoice.LegacyInvoiceID = legacyLine.LegacyInvoiceID
             LEFT JOIN dbo.Branches AS branch ON branch.BranchID = invoice.BranchID
             LEFT JOIN dbo.Users AS cashier ON cashier.UserID = invoice.CashierUserID
             WHERE {filter.InvoiceWhere}{filter.LineWhere}
             ORDER BY invoice.SaleDate DESC, invoice.SaleTime DESC, invoice.LegacyOrderID DESC, legacyLine.LegacySalesSerial
             OFFSET @lgSkip ROWS FETCH NEXT @lgTake ROWS ONLY;
             """,
            connection) { CommandTimeout = 60 };
        AddAll(command, filter.Parameters);
        command.Parameters.Add(new SqlParameter("@lgSkip", SqlDbType.Int) { Value = skip });
        command.Parameters.Add(new SqlParameter("@lgTake", SqlDbType.Int) { Value = take });
        var zone = XtraPOS.Api.Endpoints.SalesInquiryEndpoints.BusinessZone();
        var lines = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new
            {
                lineId = "legacy-" + reader.GetInt64(0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                saleId = (Guid?)null,
                legacyInvoiceId = (long?)reader.GetInt64(1),
                legacy = true,
                saleNumber = (long)reader.GetInt32(2),
                completedAt = XtraPOS.Api.Sales.LegacySalesInquiry.LocalToUtc(reader.IsDBNull(3) ? null : reader.GetDateTime(3), zone),
                branchName = reader.IsDBNull(4) ? null : reader.GetString(4),
                stationNumber = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5),
                stationName = (string?)null,
                cashier = reader.GetString(6),
                itemNumber = reader.GetString(7),
                itemName = reader.GetString(8),
                quantity = reader.GetDecimal(9),
                unitPrice = reader.GetDecimal(10),
                total = reader.GetDecimal(11),
                earn = seeTotals ? reader.GetDecimal(12) : (decimal?)null,
            });
        }

        return lines;
    }

    /// <summary>تفاصيل فاتورة من أرشيف النظام القديم (للنقر المزدوج في «مشتريات الزبون»)، بشكل تفاصيل الفاتورة نفسه.</summary>
    public async Task<object?> LegacyInvoiceAsync(PosDeviceContext actor, long invoiceId, CancellationToken cancellationToken)
    {
        var (connection, _, _) = await OpenReadAsync(cancellationToken);
        await using var lease = connection;
        if (!await LegacyArchiveExistsAsync(connection, cancellationToken)) return null;
        return await ReadLegacyInvoiceAsync(connection, actor.BusinessId, invoiceId, cancellationToken);
    }

    internal static async Task<object?> ReadLegacyInvoiceAsync(SqlConnection connection, Guid businessId, long invoiceId, CancellationToken cancellationToken)
    {
        await using var header = new SqlCommand(
            """
            SELECT invoice.LegacyOrderID, COALESCE(customer.CustomerNumber, invoice.CustomerPhone), COALESCE(customer.Name, invoice.CustomerName),
                   branch.BranchName, invoice.LegacyPOSNumber, COALESCE(cashier.DisplayName, invoice.CashierName, N''),
                   COALESCE(invoice.SoldAtLocal, DATEADD(second, COALESCE(DATEDIFF(second, CAST('00:00:00' AS time(0)), invoice.SaleTime), 0), CAST(invoice.SaleDate AS datetime2(0)))),
                   invoice.ItemsTotal, invoice.PaymentMethod
            FROM dbo.LegacySalesInvoices AS invoice
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = invoice.BranchID
            LEFT JOIN dbo.Users AS cashier ON cashier.UserID = invoice.CashierUserID
            LEFT JOIN dbo.Customers AS customer ON customer.CustomerID = invoice.CustomerID
            WHERE invoice.LegacyInvoiceID = @invoice AND invoice.BusinessID = @business;
            """,
            connection);
        header.Parameters.Add("@invoice", SqlDbType.BigInt).Value = invoiceId;
        header.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        string saleNumber;
        string? customerNumber;
        string customerName;
        string? branchName;
        int? posNumber;
        string cashier;
        DateTime? when;
        decimal total;
        string? payment;
        await using (var reader = await header.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            saleNumber = reader.GetInt32(0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            customerNumber = reader.IsDBNull(1) ? null : reader.GetString(1);
            customerName = reader.IsDBNull(2) ? "زبون عادي" : reader.GetString(2);
            branchName = reader.IsDBNull(3) ? null : reader.GetString(3);
            posNumber = reader.IsDBNull(4) ? null : reader.GetInt32(4);
            cashier = reader.GetString(5);
            when = XtraPOS.Api.Sales.LegacySalesInquiry.LocalToUtc(reader.IsDBNull(6) ? null : reader.GetDateTime(6), XtraPOS.Api.Endpoints.SalesInquiryEndpoints.BusinessZone());
            total = reader.GetDecimal(7);
            payment = reader.IsDBNull(8) ? null : reader.GetString(8);
        }

        var lines = new List<object>();
        await using var lineCommand = new SqlCommand(
            """
            SELECT COALESCE(ItemNumber, N''), COALESCE(ItemName, N''), Quantity, COALESCE(UnitPrice, 0), LineTotal
            FROM dbo.LegacySalesLines WHERE LegacyInvoiceID = @invoice ORDER BY LegacySalesSerial;
            """,
            connection);
        lineCommand.Parameters.Add("@invoice", SqlDbType.BigInt).Value = invoiceId;
        await using var lineReader = await lineCommand.ExecuteReaderAsync(cancellationToken);
        var number = 0;
        while (await lineReader.ReadAsync(cancellationToken))
        {
            number++;
            lines.Add(new { number, itemNumber = lineReader.GetString(0), name = lineReader.GetString(1), quantity = lineReader.GetDecimal(2), unitPrice = lineReader.GetDecimal(3), total = lineReader.GetDecimal(4) });
        }

        return new
        {
            saleNumber,
            customerNumber,
            customerName,
            branchName,
            posNumber,
            cashier,
            when,
            subtotal = total,
            discount = 0m,
            total,
            notes = "فاتورة من النظام القديم" + (string.IsNullOrWhiteSpace(payment) ? "" : " — الدفع: " + payment),
            lines,
        };
    }

    private static void AddAll(SqlCommand command, IEnumerable<SqlParameter> parameters)
    {
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new SqlParameter(parameter.ParameterName, parameter.SqlDbType, parameter.Size) { Value = parameter.Value });
        }
    }

    internal static async Task<bool> TableExistsAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name, N'U');", connection);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 256).Value = name;
        return await command.ExecuteScalarAsync(cancellationToken) is not (null or DBNull);
    }

    private static async Task<bool> ColumnExistsAsync(SqlConnection connection, string table, string column, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT COL_LENGTH(@table, @column);", connection);
        command.Parameters.Add("@table", SqlDbType.NVarChar, 256).Value = table;
        command.Parameters.Add("@column", SqlDbType.NVarChar, 128).Value = column;
        return await command.ExecuteScalarAsync(cancellationToken) is not (null or DBNull);
    }

    private static void AddMoney(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 19;
        parameter.Scale = 4;
        parameter.Value = value;
    }
}
