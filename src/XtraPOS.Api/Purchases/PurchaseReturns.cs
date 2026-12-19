using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// «مرتجع للتاجر» (قرار المالك 19 ديسمبر 2026): سطر فاتورة الشراء بكمية سالبة. الكمية تُربط بفاتورة أو أكثر من فواتير
/// نفس التاجر المثبّتة التي دخل فيها الصنف (PurchaseReturnLinks)، كما تُربط الدفعة بالفواتير. التثبيت يُخرج الكمية من
/// مخزون الفرع، ويعيد حساب تكلفة الشركة بالمتوسط المتحرك، ويرسل للمركز قيد «مرتجع» سالباً على كل فاتورة أصلية بقيمة ما أُرجع منها.
/// </summary>
public sealed partial class PurchaseService
{
    private const string ReturnLinksTable = "dbo.PurchaseReturnLinks";

    /// <summary>فاتورة أصلية واحدة لمالك مخزون واحد: ما دخل فيها بوحدة المالك وقيمته، وما أُرجع منها بمرتجعات مثبّتة أخرى.</summary>
    private sealed record ReturnSource(
        Guid InvoiceId,
        int Number,
        string? SupplierInvoiceNumber,
        DateOnly Date,
        DateTime CreatedAt,
        bool Legacy,
        Guid OwnerItemId,
        decimal OwnerQuantity,
        decimal OwnerTotal,
        decimal Returned)
    {
        public decimal Available => PurchaseReturnRules.Available(OwnerQuantity, Returned);

        /// <summary>تكلفة وحدة المالك في تلك الفاتورة.</summary>
        public decimal OwnerUnitCost => OwnerQuantity > 0 ? OwnerTotal / OwnerQuantity : 0m;
    }

    private sealed record StoredReturnLink(Guid ItemId, Guid SourceInvoiceId, int SourceInvoiceNumber, string? SourceSupplierInvoiceNumber, DateOnly SourceInvoiceDate, decimal Quantity, decimal UnitCost, decimal? Amount);

    private sealed record ReturnLinkUpdate(Guid ItemId, Guid SourceInvoiceId, int Number, string? SupplierInvoiceNumber, DateOnly Date, decimal UnitCost, decimal Amount);

    private sealed record ReturnPlan(
        List<PurchaseReturnCredit> Credits,
        List<ReturnLinkUpdate> Updates,
        Dictionary<(Guid Source, Guid Owner), decimal> Needed,
        Dictionary<(Guid Source, Guid Owner), ReturnSource> Sources);

    // ------------------------------------------------------------------
    // شاشة اختيار الفواتير
    // ------------------------------------------------------------------

    /// <summary>
    /// الفواتير المثبّتة من هذا التاجر التي دخل فيها الصنف (أي وحدة له)، الأحدث توريداً أولاً، بكمياتها بوحدة الصنف المطلوب:
    /// ما دخل، وما أُرجع منها بمرتجعات مثبّتة أخرى، والمتاح للإرجاع، وتكلفة الوحدة فيها.
    /// </summary>
    public async Task<object> ReturnSourcesAsync(PosDeviceContext actor, string? supplier, Guid? itemId, Guid? excludeInvoiceId, CancellationToken cancellationToken)
    {
        var key = PurchaseRules.SupplierKey(supplier);
        if (key.Length == 0) throw new PurchaseException("اختر التاجر أولاً، ثم اكتب الكمية السالبة.");
        if (itemId is not Guid id || id == Guid.Empty) throw new PurchaseException("اختر الصنف.");

        Dictionary<Guid, (string Number, string Name)>? items = null;
        IReadOnlyList<StockUnitLink>? links = null;
        await using (var central = await TryOpenCentralAsync(cancellationToken))
        {
            if (central is not null) (items, links) = await ReadItemsAndLinksAsync(central, [id], cancellationToken);
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        if (!await TableReadyAsync(local, ReturnLinksTable, cancellationToken))
        {
            throw new PurchaseException("قاعدة هذا الجهاز لم تُحدَّث بعد لمرتجع التاجر (الترحيل 085). حدّث التطبيق.", StatusCodes.Status503ServiceUnavailable);
        }

        items ??= await ReadItemsAsync(local, null, [id], cancellationToken);
        links ??= await ReadLinksAsync(local, null, cancellationToken);
        if (!items.TryGetValue(id, out var item)) throw new PurchaseException("الصنف غير موجود أو غير فعال.", StatusCodes.Status404NotFound);
        var resolution = Resolve(id, links, item.Number);
        var factor = resolution.BaseQuantityFactor > 0 ? resolution.BaseQuantityFactor : 1m;
        var sources = await LoadReturnSourcesAsync(local, null, actor, key, [resolution.StockOwnerItemId], links, excludeInvoiceId, cancellationToken);
        return new
        {
            itemId = id,
            itemNumber = item.Number,
            itemName = item.Name,
            unitsPerItem = factor,
            sources = sources.Values
                .OrderByDescending(source => source.Date)
                .ThenByDescending(source => source.CreatedAt)
                .ThenByDescending(source => source.Number)
                .Take(200)
                .Select(source => new
                {
                    invoiceId = source.InvoiceId,
                    invoiceNumber = source.Number,
                    supplierInvoiceNumber = source.SupplierInvoiceNumber,
                    invoiceDate = source.Date,
                    legacy = source.Legacy,
                    quantity = PurchaseRules.Round4(source.OwnerQuantity / factor),
                    returned = PurchaseRules.Round4(source.Returned / factor),
                    available = PurchaseRules.Round4(source.Available / factor),
                    unitCost = PurchaseRules.Round4(source.OwnerUnitCost * factor),
                })
                .ToList(),
        };
    }

    // ------------------------------------------------------------------
    // التثبيت وإلغاؤه
    // ------------------------------------------------------------------

    /// <summary>قبل معاملة التثبيت: كل سطر سالب مربوط بكامل كميته، بفواتير مثبّتة من نفس التاجر تحوي الصنف، ولا يتجاوز المتاح فيها.</summary>
    private async Task<ReturnPlan> PlanReturnsAsync(
        SqlConnection local,
        PosDeviceContext actor,
        InvoiceHeader header,
        IReadOnlyList<InvoiceLine> lines,
        IReadOnlyDictionary<Guid, StockOwnerResolution> resolutions,
        IReadOnlyList<StockUnitLink> links,
        CancellationToken cancellationToken)
    {
        var stored = await ReadReturnLinksAsync(local, null, header.InvoiceId, cancellationToken);
        var returnLines = lines.Where(line => line.Quantity < 0).ToList();
        foreach (var line in returnLines)
        {
            var mine = stored.Where(link => link.ItemId == line.ItemId).Select(link => new PurchaseReturnLink(link.SourceInvoiceId, link.Quantity)).ToList();
            PurchaseReturnRules.RequireFullyLinked(line.Quantity, mine, line.ItemNumber);
        }

        var owners = returnLines.Select(line => resolutions[line.LineId].StockOwnerItemId).Distinct().ToList();
        var sources = await LoadReturnSourcesAsync(local, null, actor, header.SupplierKey, owners, links, header.InvoiceId, cancellationToken);
        var needed = new Dictionary<(Guid Source, Guid Owner), decimal>();
        var updates = new List<ReturnLinkUpdate>();
        var credits = new List<PurchaseReturnCredit>();
        foreach (var line in returnLines)
        {
            var resolution = resolutions[line.LineId];
            var factor = resolution.BaseQuantityFactor > 0 ? resolution.BaseQuantityFactor : 1m;
            var mine = stored.Where(link => link.ItemId == line.ItemId).ToList();
            foreach (var link in mine)
            {
                if (!sources.TryGetValue((link.SourceInvoiceId, resolution.StockOwnerItemId), out var source))
                {
                    throw new PurchaseException(
                        $"الفاتورة {link.SourceInvoiceNumber} لم تعد فاتورة مثبّتة من {header.SupplierName} تحوي الصنف {line.ItemNumber}. أعد اختيار فواتير المرتجع.",
                        StatusCodes.Status409Conflict);
                }

                var key = (link.SourceInvoiceId, resolution.StockOwnerItemId);
                needed[key] = needed.GetValueOrDefault(key) + (link.Quantity * factor);
                if (needed[key] > source.Available + 0.00005m)
                {
                    throw new PurchaseException(
                        $"المرتجع من الصنف {line.ItemNumber} على الفاتورة {source.Number} ({Quantity4(needed[key] / factor)}) أكبر من المتاح فيها ({Quantity4(source.Available / factor)}).",
                        StatusCodes.Status409Conflict);
                }
            }

            var amounts = PurchaseReturnRules.SplitAmount(-line.LineTotal, mine.Select(link => link.Quantity).ToList());
            for (var index = 0; index < mine.Count; index++)
            {
                var link = mine[index];
                var source = sources[(link.SourceInvoiceId, resolution.StockOwnerItemId)];
                updates.Add(new ReturnLinkUpdate(
                    line.ItemId,
                    link.SourceInvoiceId,
                    source.Number,
                    source.SupplierInvoiceNumber,
                    source.Date,
                    PurchaseRules.Round4(source.OwnerUnitCost * factor),
                    amounts[index]));
                var at = credits.FindIndex(credit => credit.SourceInvoiceId == link.SourceInvoiceId);
                if (at >= 0)
                {
                    credits[at] = credits[at] with { Amount = PurchaseRules.Round4(credits[at].Amount + amounts[index]) };
                }
                else
                {
                    credits.Add(new PurchaseReturnCredit(link.SourceInvoiceId, source.Number, source.SupplierInvoiceNumber, amounts[index]));
                }
            }
        }

        return new ReturnPlan(credits, updates, needed, sources.Where(pair => needed.ContainsKey(pair.Key)).ToDictionary());
    }

    /// <summary>داخل معاملة التثبيت: لم يُثبَّت مرتجع آخر على نفس الفواتير منذ الفحص، ثم تُحفظ قيمة كل ربط.</summary>
    private static async Task ConfirmReturnsAsync(
        StockPostingSession session,
        Guid invoiceId,
        ReturnPlan plan,
        IReadOnlyList<StockUnitLink> links,
        CancellationToken cancellationToken)
    {
        var returned = await ReturnedOwnerQuantitiesAsync(
            session.Connection,
            session.Transaction,
            plan.Sources.Keys.Select(key => key.Source).Distinct().ToList(),
            invoiceId,
            links,
            lockRows: true,
            cancellationToken);
        foreach (var (key, need) in plan.Needed)
        {
            var source = plan.Sources[key];
            if (need > PurchaseReturnRules.Available(source.OwnerQuantity, returned.GetValueOrDefault(key)) + 0.00005m)
            {
                throw new PurchaseException($"ثُبّت مرتجع آخر على الفاتورة {source.Number} قبل قليل. أعد اختيار فواتير المرتجع.", StatusCodes.Status409Conflict);
            }
        }

        await using var command = new SqlCommand(
            """
            UPDATE target
            SET SourceInvoiceNumber = source.number, SourceSupplierInvoiceNumber = source.supplierInvoice,
                SourceInvoiceDate = source.[date], UnitCost = source.cost, Amount = source.amount
            FROM dbo.PurchaseReturnLinks AS target
            INNER JOIN OPENJSON(@links) WITH (
                item uniqueidentifier '$.item',
                src uniqueidentifier '$.source',
                number int '$.number',
                supplierInvoice nvarchar(100) '$.supplierInvoice',
                [date] date '$.date',
                cost decimal(19, 4) '$.cost',
                amount decimal(19, 4) '$.amount') AS source
                ON source.item = target.ItemID AND source.src = target.SourceInvoiceID
            WHERE target.ReturnInvoiceID = @invoice;
            """,
            session.Connection,
            session.Transaction);
        Id(command, "@invoice", invoiceId);
        command.Parameters.Add("@links", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(plan.Updates.Select(update => new
        {
            item = update.ItemId,
            source = update.SourceInvoiceId,
            number = update.Number,
            supplierInvoice = Limit(update.SupplierInvoiceNumber, 100),
            date = update.Date.ToString("yyyy-MM-dd"),
            cost = update.UnitCost,
            amount = update.Amount,
        }), Json);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RequireCentralReturnsAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.SupplierLedger', N'ReturnInvoiceID') IS NULL THEN 0 ELSE 1 END;", central);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 1)
        {
            throw new PurchaseException("المركز لم يُحدَّث بعد لمرتجع التاجر (الترحيل 086). شغّل النسخة المحدثة على المركز.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>فاتورة عليها مرتجع مثبّت لا يُلغى تثبيتها ولا تُحذف قبل إلغاء تثبيت المرتجع.</summary>
    private static async Task RequireNoApprovedReturnsAsync(SqlConnection connection, SqlTransaction? transaction, Guid invoiceId, CancellationToken cancellationToken)
    {
        if (!await TableReadyAsync(connection, transaction, ReturnLinksTable, cancellationToken)) return;
        await using var command = new SqlCommand(
            """
            SELECT DISTINCT COALESCE(returned.DocumentNumber, returned.InvoiceNumber)
            FROM dbo.PurchaseReturnLinks AS link
            INNER JOIN dbo.PurchaseInvoices AS returned ON returned.InvoiceID = link.ReturnInvoiceID
            WHERE link.SourceInvoiceID = @id AND returned.Status = N'Approved' AND returned.InvoiceID <> @id;
            """,
            connection,
            transaction);
        Id(command, "@id", invoiceId);
        var numbers = new List<int>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) numbers.Add(reader.GetInt32(0));
        }

        if (numbers.Count > 0)
        {
            throw new PurchaseException(
                $"على هذه الفاتورة مرتجع مثبّت للتاجر (فاتورة {string.Join("، ", numbers.Order())}). ألغِ تثبيت المرتجع أولاً.",
                StatusCodes.Status409Conflict);
        }
    }

    /// <summary>ما خُصم من كل فاتورة أصلية عند تثبيت هذا المرتجع، ليُعكس كما هو عند إلغاء التثبيت.</summary>
    private static async Task<List<PurchaseReturnCredit>> StoredCreditsAsync(SqlConnection connection, SqlTransaction? transaction, Guid invoiceId, CancellationToken cancellationToken)
    {
        var credits = new List<PurchaseReturnCredit>();
        foreach (var link in await ReadReturnLinksAsync(connection, transaction, invoiceId, cancellationToken))
        {
            var amount = link.Amount ?? 0m;
            var at = credits.FindIndex(credit => credit.SourceInvoiceId == link.SourceInvoiceId);
            if (at >= 0)
            {
                credits[at] = credits[at] with { Amount = PurchaseRules.Round4(credits[at].Amount + amount) };
            }
            else
            {
                credits.Add(new PurchaseReturnCredit(link.SourceInvoiceId, link.SourceInvoiceNumber, link.SourceSupplierInvoiceNumber, amount));
            }
        }

        return credits;
    }

    // ------------------------------------------------------------------
    // القراءة والكتابة
    // ------------------------------------------------------------------

    private static async Task WriteReturnLinksAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid invoiceId,
        IReadOnlyList<(Guid ItemId, ReturnLinkRequest Link, decimal Quantity)> links,
        CancellationToken cancellationToken)
    {
        if (!await TableReadyAsync(connection, transaction, ReturnLinksTable, cancellationToken)) return;
        await using var command = new SqlCommand(
            """
            DELETE FROM dbo.PurchaseReturnLinks WHERE ReturnInvoiceID = @invoice;
            INSERT INTO dbo.PurchaseReturnLinks
                (LinkID, ReturnInvoiceID, ItemID, SourceInvoiceID, SourceInvoiceNumber, SourceSupplierInvoiceNumber, SourceInvoiceDate, Quantity, UnitCost)
            SELECT NEWID(), @invoice, row.item, row.src, row.number, row.supplierInvoice, row.[date], row.quantity, row.cost
            FROM OPENJSON(@links) WITH (
                item uniqueidentifier '$.item',
                src uniqueidentifier '$.source',
                number int '$.number',
                supplierInvoice nvarchar(100) '$.supplierInvoice',
                [date] date '$.date',
                quantity decimal(18, 4) '$.quantity',
                cost decimal(19, 4) '$.cost') AS row;
            """,
            connection,
            transaction);
        Id(command, "@invoice", invoiceId);
        command.Parameters.Add("@links", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(links.Select(row => new
        {
            item = row.ItemId,
            source = row.Link.SourceInvoiceId,
            number = row.Link.SourceInvoiceNumber ?? 0,
            supplierInvoice = Limit(PurchaseRules.CleanName(row.Link.SourceSupplierInvoiceNumber), 100),
            date = (row.Link.SourceInvoiceDate ?? DateOnly.FromDateTime(DateTime.Now)).ToString("yyyy-MM-dd"),
            quantity = row.Quantity,
            cost = PurchaseRules.Round4(Math.Clamp(row.Link.UnitCost ?? 0m, 0m, PurchaseRules.MaxCost)),
        }), Json);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<StoredReturnLink>> ReadReturnLinksAsync(SqlConnection connection, SqlTransaction? transaction, Guid invoiceId, CancellationToken cancellationToken)
    {
        var links = new List<StoredReturnLink>();
        if (!await TableReadyAsync(connection, transaction, ReturnLinksTable, cancellationToken)) return links;
        await using var command = new SqlCommand(
            """
            SELECT ItemID, SourceInvoiceID, SourceInvoiceNumber, SourceSupplierInvoiceNumber, SourceInvoiceDate, Quantity, UnitCost, Amount
            FROM dbo.PurchaseReturnLinks WHERE ReturnInvoiceID = @invoice
            ORDER BY SourceInvoiceDate DESC, SourceInvoiceNumber DESC;
            """,
            connection,
            transaction);
        Id(command, "@invoice", invoiceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            links.Add(new StoredReturnLink(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt32(2),
                NullableString(reader, 3),
                DateOnly.FromDateTime(reader.GetDateTime(4)),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                reader.IsDBNull(7) ? null : reader.GetDecimal(7)));
        }

        return links;
    }

    /// <summary>
    /// فواتير التاجر المثبّتة التي دخل فيها أي من المُلّاك المطلوبين، من قاعدة هذا الجهاز، ومن المركز للفواتير المستوردة
    /// من النظام القديم لهذا الفرع. السطر السالب في فاتورة مستوردة مرتجع قديم فيُطرح منها؛ في فاتورة جديدة هو مرتجع مستقل له ربطه.
    /// </summary>
    private async Task<Dictionary<(Guid Source, Guid Owner), ReturnSource>> LoadReturnSourcesAsync(
        SqlConnection local,
        SqlTransaction? transaction,
        PosDeviceContext actor,
        string supplierKey,
        IReadOnlyCollection<Guid> owners,
        IReadOnlyList<StockUnitLink> links,
        Guid? excludeReturn,
        CancellationToken cancellationToken)
    {
        var ownerSet = owners.ToHashSet();
        var candidates = new HashSet<Guid>(ownerSet);
        foreach (var link in links)
        {
            foreach (var id in new[] { link.ItemId, link.InternalUnitItemId })
            {
                if (TryResolve(id, links) is { } resolution && ownerSet.Contains(resolution.StockOwnerItemId)) candidates.Add(id);
            }
        }

        var rows = new List<SourceLineRow>();
        rows.AddRange(await ReadSourceLinesAsync(local, transaction, actor, supplierKey, candidates, excludeReturn, legacyBranchOnly: false, cancellationToken));
        if (CentralFollowerRoute.Current is null && !await LegacyColumnAsync(local, cancellationToken))
        {
            try
            {
                await using var central = await TryOpenCentralAsync(cancellationToken);
                if (central is not null && await LegacyColumnAsync(central, cancellationToken))
                {
                    rows.AddRange(await ReadSourceLinesAsync(central, null, actor, supplierKey, candidates, excludeReturn, legacyBranchOnly: true, cancellationToken));
                }
            }
            catch (SqlException)
            {
                // المركز غير متاح: فواتير هذا الجهاز وحدها.
            }
        }

        var totals = new Dictionary<(Guid Source, Guid Owner), (SourceLineRow Head, decimal Quantity, decimal Total)>();
        foreach (var row in rows)
        {
            Guid owner;
            decimal quantity;
            if (row.OwnerItemId is Guid stockOwner && row.OwnerQuantity is decimal ownerQuantity)
            {
                owner = stockOwner;
                quantity = ownerQuantity;
            }
            else if (TryResolve(row.ItemId, links) is { } resolution)
            {
                owner = resolution.StockOwnerItemId;
                quantity = row.Quantity * resolution.BaseQuantityFactor;
            }
            else
            {
                continue;
            }

            if (!ownerSet.Contains(owner)) continue;
            var key = (row.InvoiceId, owner);
            var current = totals.TryGetValue(key, out var found) ? found : (Head: row, Quantity: 0m, Total: 0m);
            totals[key] = (current.Head, current.Quantity + quantity, current.Total + row.LineTotal);
        }

        var returned = await ReturnedOwnerQuantitiesAsync(local, transaction, totals.Keys.Select(key => key.Source).Distinct().ToList(), excludeReturn, links, lockRows: false, cancellationToken);
        return totals
            .Where(pair => pair.Value.Quantity > 0)
            .ToDictionary(
                pair => pair.Key,
                pair => new ReturnSource(
                    pair.Key.Source,
                    pair.Value.Head.Number,
                    pair.Value.Head.SupplierInvoiceNumber,
                    pair.Value.Head.Date,
                    pair.Value.Head.CreatedAt,
                    pair.Value.Head.Legacy,
                    pair.Key.Owner,
                    PurchaseRules.Round4(pair.Value.Quantity),
                    PurchaseRules.Round4(pair.Value.Total),
                    PurchaseRules.Round4(returned.GetValueOrDefault(pair.Key))));
    }

    private sealed record SourceLineRow(Guid InvoiceId, int Number, string? SupplierInvoiceNumber, DateOnly Date, DateTime CreatedAt, bool Legacy, Guid ItemId, Guid? OwnerItemId, decimal? OwnerQuantity, decimal Quantity, decimal LineTotal);

    private static async Task<List<SourceLineRow>> ReadSourceLinesAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        PosDeviceContext actor,
        string supplierKey,
        IReadOnlyCollection<Guid> items,
        Guid? excludeReturn,
        bool legacyBranchOnly,
        CancellationToken cancellationToken)
    {
        var rows = new List<SourceLineRow>();
        if (items.Count == 0) return rows;
        var hasLegacy = legacyBranchOnly || await LegacyColumnAsync(connection, cancellationToken);
        var legacy = hasLegacy ? "invoice.LegacySource IS NOT NULL" : "1 = 0";
        await using var command = new SqlCommand(
            $"""
            SELECT invoice.InvoiceID, COALESCE(invoice.DocumentNumber, invoice.InvoiceNumber), invoice.SupplierInvoiceNumber, invoice.InvoiceDate, invoice.CreatedAt,
                   CAST(CASE WHEN {legacy} THEN 1 ELSE 0 END AS bit),
                   line.ItemID, line.OwnerItemID, line.OwnerQuantity, line.Quantity, line.LineTotal
            FROM dbo.PurchaseInvoices AS invoice
            INNER JOIN dbo.PurchaseInvoiceLines AS line ON line.InvoiceID = invoice.InvoiceID
            WHERE invoice.BusinessID = @business AND invoice.SupplierKey = @key AND invoice.Status = N'Approved'
              AND (@exclude IS NULL OR invoice.InvoiceID <> @exclude)
              {(legacyBranchOnly ? "AND invoice.BranchID = @branch AND invoice.LegacySource IS NOT NULL" : "")}
              AND (line.Quantity > 0 OR {legacy})
              AND (line.ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','))
                   OR line.OwnerItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N',')));
            """,
            connection,
            transaction);
        Id(command, "@business", actor.BusinessId);
        Id(command, "@branch", actor.BranchId);
        Text(command, "@key", supplierKey, 200);
        command.Parameters.Add("@exclude", SqlDbType.UniqueIdentifier).Value = (object?)excludeReturn ?? DBNull.Value;
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", items.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new SourceLineRow(
                reader.GetGuid(0),
                reader.GetInt32(1),
                NullableString(reader, 2),
                DateOnly.FromDateTime(reader.GetDateTime(3)),
                Utc(reader.GetDateTime(4)),
                reader.GetBoolean(5),
                reader.GetGuid(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetDecimal(8),
                reader.GetDecimal(9),
                reader.GetDecimal(10)));
        }

        return rows;
    }

    /// <summary>ما أُرجع من كل فاتورة أصلية (بوحدة المالك) بمرتجعات مثبّتة غير المستثناة.</summary>
    private static async Task<Dictionary<(Guid Source, Guid Owner), decimal>> ReturnedOwnerQuantitiesAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        IReadOnlyCollection<Guid> sources,
        Guid? excludeReturn,
        IReadOnlyList<StockUnitLink> links,
        bool lockRows,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(Guid Source, Guid Owner), decimal>();
        if (sources.Count == 0 || !await TableReadyAsync(connection, transaction, ReturnLinksTable, cancellationToken)) return result;
        await using var command = new SqlCommand(
            $"""
            SELECT link.SourceInvoiceID, link.ItemID, link.Quantity
            FROM dbo.PurchaseReturnLinks AS link {(lockRows ? "WITH (UPDLOCK, HOLDLOCK)" : "")}
            INNER JOIN dbo.PurchaseInvoices AS returned ON returned.InvoiceID = link.ReturnInvoiceID
            WHERE returned.Status = N'Approved' AND (@exclude IS NULL OR returned.InvoiceID <> @exclude)
              AND link.SourceInvoiceID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
            """,
            connection,
            transaction);
        command.Parameters.Add("@exclude", SqlDbType.UniqueIdentifier).Value = (object?)excludeReturn ?? DBNull.Value;
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", sources.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (TryResolve(reader.GetGuid(1), links) is not { } resolution) continue;
            var key = (reader.GetGuid(0), resolution.StockOwnerItemId);
            result[key] = result.GetValueOrDefault(key) + (reader.GetDecimal(2) * resolution.BaseQuantityFactor);
        }

        return result;
    }

    /// <summary>للفاتورة الأصلية: كل مرتجع رُبط بها (المثبّت والمسودة) بأصنافه وكمياته وقيمته.</summary>
    private static async Task<List<object>> ReturnsOfSourceAsync(SqlConnection connection, Guid invoiceId, CancellationToken cancellationToken)
    {
        var rows = new List<(Guid Id, int Number, string Status, DateOnly Date, Guid ItemId, string ItemNumber, string ItemName, decimal Quantity, decimal? Amount, decimal UnitCost)>();
        if (!await TableReadyAsync(connection, ReturnLinksTable, cancellationToken)) return [];
        await using (var command = new SqlCommand(
            """
            SELECT returned.InvoiceID, COALESCE(returned.DocumentNumber, returned.InvoiceNumber), returned.Status, returned.InvoiceDate,
                   link.ItemID, COALESCE(line.ItemNumber, N''), COALESCE(line.ItemName, N''), link.Quantity, link.Amount, link.UnitCost
            FROM dbo.PurchaseReturnLinks AS link
            INNER JOIN dbo.PurchaseInvoices AS returned ON returned.InvoiceID = link.ReturnInvoiceID
            LEFT JOIN dbo.PurchaseInvoiceLines AS line ON line.InvoiceID = link.ReturnInvoiceID AND line.ItemID = link.ItemID
            WHERE link.SourceInvoiceID = @id AND returned.InvoiceID <> @id
            ORDER BY returned.InvoiceDate, returned.CreatedAt;
            """,
            connection))
        {
            Id(command, "@id", invoiceId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    reader.GetGuid(0),
                    reader.GetInt32(1),
                    reader.GetString(2),
                    DateOnly.FromDateTime(reader.GetDateTime(3)),
                    reader.GetGuid(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetDecimal(7),
                    reader.IsDBNull(8) ? null : reader.GetDecimal(8),
                    reader.GetDecimal(9)));
            }
        }

        return rows
            .GroupBy(row => row.Id)
            .Select(group =>
            {
                var first = group.First();
                return (object)new
                {
                    invoiceId = first.Id,
                    invoiceNumber = first.Number,
                    status = first.Status,
                    invoiceDate = first.Date,
                    amount = PurchaseRules.Round4(group.Sum(row => row.Amount ?? PurchaseRules.LineTotal(row.Quantity, row.UnitCost))),
                    items = group.Select(row => new { itemId = row.ItemId, itemNumber = row.ItemNumber, itemName = row.ItemName, quantity = row.Quantity, amount = row.Amount }).ToList(),
                };
            })
            .ToList();
    }

    /// <summary>عدد المرتجعات المربوطة بكل فاتورة (لعلامة «عليها مرتجع» في الاستعراض).</summary>
    private static async Task<Dictionary<Guid, int>> ReturnCountsAsync(SqlConnection connection, IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, int>();
        if (invoiceIds.Count == 0 || !await TableReadyAsync(connection, ReturnLinksTable, cancellationToken)) return counts;
        await using var command = new SqlCommand(
            """
            SELECT link.SourceInvoiceID, COUNT(DISTINCT link.ReturnInvoiceID)
            FROM dbo.PurchaseReturnLinks AS link
            INNER JOIN dbo.PurchaseInvoices AS returned ON returned.InvoiceID = link.ReturnInvoiceID
            WHERE returned.Status = N'Approved'
              AND link.SourceInvoiceID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','))
            GROUP BY link.SourceInvoiceID;
            """,
            connection);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", invoiceIds.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) counts[reader.GetGuid(0)] = reader.GetInt32(1);
        return counts;
    }

    private static StockOwnerResolution? TryResolve(Guid itemId, IReadOnlyList<StockUnitLink> links)
    {
        if (itemId == Guid.Empty) return null;
        try
        {
            return StockOwnership.Resolve(itemId, links);
        }
        catch (StockOwnershipException)
        {
            return null;
        }
    }

    private static string Quantity4(decimal value) =>
        PurchaseRules.Round4(value).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}
