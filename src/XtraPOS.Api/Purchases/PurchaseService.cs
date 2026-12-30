using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// «الفواتير والتجار»، المرحلة 1: إدخال فاتورة الشراء وتثبيتها وإلغاء تثبيتها ورصيد التاجر.
/// الفاتورة في قاعدة الجهاز الذي أُدخلت عليه (عادة جهاز المخزن). التثبيت في معاملة محلية واحدة:
/// الكمية عبر StockPostingService (Purchase، وتصل المركز تلقائياً)، وتكلفة واحدة للشركة لكل مالك مخزون
/// محسوبة من كميات كل الفروع على المركز. ثم يُرسل قيد التاجر والتكلفة الجديدة إلى المركز بالترتيب (PurchaseCentralOutbox).
/// </summary>
public sealed partial class PurchaseService(
    SqlConnectionFactory connections,
    StockPostingService stock,
    InventoryCountService counting)
{
    private const string CentralRequired = "المركز غير متاح الآن. التثبيت وإلغاؤه يحتاجان كميات كل الفروع من المركز.";
    private const string CentralNotUpdated = "المركز لم يُحدَّث بعد لفواتير الشراء (الترحيل 049). شغّل النسخة المحدثة على المركز.";
    private const string NotFound = "الفاتورة غير موجودة.";
    private const string LegacyLocked = "فاتورة مستوردة من النظام القديم: تبقى كما هي، فلا يُلغى تثبيتها ولا تُحذف. لتصحيحها أدخل فاتورة مرتجع جديدة.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // فحوص وجود الجداول تُجرى مرة لكل قاعدة: الجداول لا تختفي بعد الترحيل، وكل ذهاب إلى المركز له ثمن.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ReadySchemas = new(StringComparer.OrdinalIgnoreCase);

    private static Task<bool> TableReadyAsync(SqlConnection connection, string table, CancellationToken cancellationToken) =>
        TableReadyAsync(connection, null, table, cancellationToken);

    private static async Task<bool> TableReadyAsync(SqlConnection connection, SqlTransaction? transaction, string table, CancellationToken cancellationToken)
    {
        var key = connection.DataSource + "|" + connection.Database + "|" + table;
        if (ReadySchemas.ContainsKey(key)) return true;
        await using var check = new SqlCommand("SELECT OBJECT_ID(@table, N'U');", connection, transaction);
        check.Parameters.Add("@table", SqlDbType.NVarChar, 256).Value = table;
        if (await check.ExecuteScalarAsync(cancellationToken) is null or DBNull) return false;
        ReadySchemas[key] = true;
        return true;
    }

    // ------------------------------------------------------------------
    // العقود
    // ------------------------------------------------------------------

    public sealed class SaveRequest
    {
        public Guid? InvoiceId { get; set; }
        public string? SupplierName { get; set; }
        public string? SupplierInvoiceNumber { get; set; }
        public string? PaymentMethod { get; set; }
        public DateOnly? InvoiceDate { get; set; }
        public string? Notes { get; set; }
        public List<LineRequest>? Lines { get; set; }
    }

    public sealed class LineRequest
    {
        public Guid? ItemId { get; set; }
        public decimal? Quantity { get; set; }
        public decimal? UnitCost { get; set; }
        /// <summary>الإجمالي كما كتبه المستخدم (اختياري): يُحفظ كما هو ولا يُعاد حسابه من التكلفة المقرّبة.</summary>
        public decimal? LineTotal { get; set; }
        /// <summary>سطر بكمية سالبة (مرتجع للتاجر): الفواتير التي دخل فيها الصنف والكمية من كل واحدة.</summary>
        public List<ReturnLinkRequest>? Links { get; set; }
    }

    public sealed class ReturnLinkRequest
    {
        public Guid? SourceInvoiceId { get; set; }
        public decimal? Quantity { get; set; }
        /// <summary>للعرض في المسودة فقط؛ التثبيت يقرؤها من الفاتورة الأصلية نفسها.</summary>
        public int? SourceInvoiceNumber { get; set; }
        public string? SourceSupplierInvoiceNumber { get; set; }
        public DateOnly? SourceInvoiceDate { get; set; }
        public decimal? UnitCost { get; set; }
    }

    private sealed record InvoiceHeader(
        Guid InvoiceId,
        int InvoiceNumber,
        Guid BusinessId,
        Guid BranchId,
        string SupplierName,
        string SupplierKey,
        string? SupplierInvoiceNumber,
        string PaymentMethod,
        DateOnly InvoiceDate,
        string? Notes,
        string Status,
        decimal TotalCost,
        int ApprovalRound,
        DateTime? ApprovedAt,
        int? DocumentNumber,
        bool Legacy = false)
    {
        /// <summary>رقم الفاتورة الظاهر: رقم الشركة من المركز، أو رقم هذا الجهاز لفاتورة أقدم منه.</summary>
        public int DisplayNumber => DocumentNumber ?? InvoiceNumber;
    }

    private sealed record InvoiceLine(
        Guid LineId,
        int LineNumber,
        Guid ItemId,
        string ItemNumber,
        string ItemName,
        decimal Quantity,
        decimal UnitCost,
        decimal LineTotal,
        Guid? OwnerItemId,
        decimal? OwnerQuantity,
        decimal? OwnerUnitCost,
        decimal? CostBefore,
        decimal? CostAfter,
        decimal? CompanyQuantityBefore,
        decimal? PreviousCost = null);

    private sealed record CostChange(Guid ItemId, decimal UnitCost);

    private sealed record OutboxPayload(
        Guid InvoiceId,
        int InvoiceNumber,
        Guid BusinessId,
        Guid BranchId,
        string SupplierName,
        string SupplierKey,
        string? SupplierInvoiceNumber,
        string PaymentMethod,
        DateOnly EntryDate,
        decimal Amount,
        string? CreatedByName,
        List<CostChange> Costs,
        List<PurchaseReturnCredit>? Returns = null);

    // ------------------------------------------------------------------
    // الاستعراض
    // ------------------------------------------------------------------

    public async Task<object> ListAsync(
        PosDeviceContext actor,
        DateOnly? from,
        DateOnly? to,
        string? supplier,
        string? status,
        string? search,
        CancellationToken cancellationToken)
    {
        // محاولة إرسال ما بقي للمركز بهدوء: الاستعراض لا يفشل إن كان المركز غير متاح.
        await TryPublishAsync(cancellationToken);
        var filter = new ListFilter(from, to, PurchaseRules.SupplierKey(supplier), status, (search ?? "").Trim());
        List<(DateOnly Date, DateTime CreatedAt, ListRow Row)> rows;
        await using (var connection = await OpenLocalAsync(cancellationToken))
        {
            await using (var cleanup = new SqlCommand(
                """
                DELETE FROM dbo.PurchaseInvoices
                WHERE BusinessID = @business AND Status = N'Draft' AND LineCount = 0 AND SupplierName = N''
                  AND CreatedAt < DATEADD(DAY, -1, SYSUTCDATETIME());
                """,
                connection))
            {
                Id(cleanup, "@business", actor.BusinessId);
                await cleanup.ExecuteNonQueryAsync(cancellationToken);
            }

            rows = await ReadListAsync(connection, actor, filter, fromOtherDevice: false, cancellationToken);
        }

        // فواتير الفرع التي لم تُدخل على هذا الجهاز، للعرض: على جهاز له قاعدته تُقرأ من المركز (ما أُدخل من الموبايل والأجهزة
        // التابعة، والمستوردة من النظام القديم)، وعلى الجميع نسخ فواتير الأجهزة المستقلة الأخرى (PurchaseMirror).
        var follower = CentralFollowerRoute.Current is not null;
        try
        {
            await using var central = follower ? await OpenLocalAsync(cancellationToken) : await TryOpenCentralAsync(cancellationToken);
            if (central is not null)
            {
                var others = new List<(DateOnly Date, DateTime CreatedAt, ListRow Row)>();
                if (!follower && await LegacyColumnAsync(central, cancellationToken))
                {
                    others.AddRange(await ReadListAsync(central, actor, filter, fromOtherDevice: true, cancellationToken));
                }

                others.AddRange(await ReadMirroredListAsync(central, actor, filter, cancellationToken));
                var known = rows.Select(row => row.Row.InvoiceId).ToHashSet();
                rows.AddRange(others.Where(row => known.Add(row.Row.InvoiceId)));
            }
        }
        catch (SqlException) when (!follower)
        {
            // المركز غير متاح: تُعرض فواتير هذا الجهاز وحدها.
        }

        var shown = rows
            .OrderByDescending(row => row.Date)
            .ThenByDescending(row => row.CreatedAt)
            .Take(300)
            .Select(row => row.Row)
            .ToList();
        await using (var local = await OpenLocalAsync(cancellationToken))
        {
            var counts = await ReturnCountsAsync(local, shown.Select(row => row.InvoiceId).ToList(), cancellationToken);
            foreach (var row in shown) row.ReturnCount = counts.GetValueOrDefault(row.InvoiceId);
        }

        return new
        {
            invoices = shown.Select(row => new
            {
                invoiceId = row.InvoiceId,
                invoiceNumber = row.InvoiceNumber,
                supplierName = row.SupplierName,
                supplierInvoiceNumber = row.SupplierInvoiceNumber,
                paymentMethod = row.PaymentMethod,
                invoiceDate = row.InvoiceDate,
                status = row.Status,
                totalCost = row.TotalCost,
                lineCount = row.LineCount,
                createdByName = row.CreatedByName,
                createdAt = row.CreatedAt,
                approvedByName = row.ApprovedByName,
                approvedAt = row.ApprovedAt,
                notes = row.Notes,
                centralPending = row.CentralPending,
                centralError = row.CentralError,
                legacy = row.Legacy,
                otherDevice = row.OtherDevice,
                returnLines = row.ReturnLines,
                returnCount = row.ReturnCount,
            }).ToList(),
        };
    }

    /// <summary>سطر في «استعراض الفواتير». ReturnLines: أسطر المرتجع فيها، ReturnCount: مرتجعات مثبّتة مربوطة بها.</summary>
    private sealed class ListRow
    {
        public Guid InvoiceId { get; init; }
        public int InvoiceNumber { get; init; }
        public string SupplierName { get; init; } = "";
        public string? SupplierInvoiceNumber { get; init; }
        public string PaymentMethod { get; init; } = "";
        public DateOnly InvoiceDate { get; init; }
        public string Status { get; init; } = "";
        public decimal TotalCost { get; init; }
        public int LineCount { get; init; }
        public string? CreatedByName { get; init; }
        public DateTime CreatedAt { get; init; }
        public string? ApprovedByName { get; init; }
        public DateTime? ApprovedAt { get; init; }
        public string? Notes { get; init; }
        public int CentralPending { get; init; }
        public string? CentralError { get; init; }
        public bool Legacy { get; init; }
        /// <summary>أُدخلت على جهاز آخر (الموبايل مثلاً): تُعرض هنا، ويُلغى تثبيتها أو تُعدّل من الجهاز الذي أدخلها.</summary>
        public bool OtherDevice { get; init; }
        public int ReturnLines { get; init; }
        public int ReturnCount { get; set; }
    }

    private sealed record ListFilter(DateOnly? From, DateOnly? To, string SupplierKey, string? Status, string Text);

    private static async Task<bool> LegacyColumnAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN COL_LENGTH(N'dbo.PurchaseInvoices', N'LegacySource') IS NULL THEN 0 ELSE 1 END;",
            connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<List<(DateOnly Date, DateTime CreatedAt, ListRow Row)>> ReadListAsync(
        SqlConnection connection,
        PosDeviceContext actor,
        ListFilter filter,
        bool fromOtherDevice,
        CancellationToken cancellationToken)
    {
        var hasLegacy = fromOtherDevice || await LegacyColumnAsync(connection, cancellationToken);
        int? number = int.TryParse(ArabicSearchNormalizer.NormalizeDigits(filter.Text), out var parsed) ? parsed : null;
        var rows = new List<(DateOnly, DateTime, ListRow)>();
        await using var command = new SqlCommand(
            $"""
            SELECT TOP (300) invoice.InvoiceID, COALESCE(invoice.DocumentNumber, invoice.InvoiceNumber), invoice.SupplierName, invoice.SupplierInvoiceNumber,
                   invoice.PaymentMethod, invoice.InvoiceDate, invoice.Status, invoice.TotalCost, invoice.LineCount,
                   invoice.CreatedByName, invoice.CreatedAt, invoice.ApprovedByName, invoice.ApprovedAt, invoice.Notes,
                   (SELECT COUNT(*) FROM dbo.PurchaseCentralOutbox AS pending WHERE pending.InvoiceID = invoice.InvoiceID AND pending.SentAt IS NULL),
                   (SELECT TOP (1) pending.LastError FROM dbo.PurchaseCentralOutbox AS pending
                    WHERE pending.InvoiceID = invoice.InvoiceID AND pending.SentAt IS NULL ORDER BY pending.Sequence),
                   {(hasLegacy ? "CAST(CASE WHEN invoice.LegacySource IS NULL THEN 0 ELSE 1 END AS bit)" : "CAST(0 AS bit)")},
                   (SELECT COUNT(*) FROM dbo.PurchaseInvoiceLines AS negative WHERE negative.InvoiceID = invoice.InvoiceID AND negative.Quantity < 0)
            FROM dbo.PurchaseInvoices AS invoice
            WHERE invoice.BusinessID = @business
              {(fromOtherDevice ? "AND invoice.BranchID = @branch AND (invoice.LegacySource IS NOT NULL OR invoice.Status = N'Approved')" : "")}
              AND NOT (invoice.Status = N'Draft' AND invoice.LineCount = 0 AND invoice.SupplierName = N'')
              AND (@from IS NULL OR invoice.InvoiceDate >= @from)
              AND (@to IS NULL OR invoice.InvoiceDate <= @to)
              AND (@key = N'' OR invoice.SupplierKey LIKE N'%' + @key + N'%')
              AND (@status = N'' OR invoice.Status = @status)
              AND (@text = N''
                   OR COALESCE(invoice.DocumentNumber, invoice.InvoiceNumber) = @number
                   OR invoice.SupplierInvoiceNumber = @text
                   OR EXISTS (SELECT 1 FROM dbo.PurchaseInvoiceLines AS line
                              WHERE line.InvoiceID = invoice.InvoiceID AND line.ItemNumber = @text))
            ORDER BY invoice.InvoiceDate DESC, invoice.CreatedAt DESC;
            """,
            connection);
        Id(command, "@business", actor.BusinessId);
        Id(command, "@branch", actor.BranchId);
        command.Parameters.Add("@from", SqlDbType.Date).Value = (object?)filter.From?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value;
        command.Parameters.Add("@to", SqlDbType.Date).Value = (object?)filter.To?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value;
        command.Parameters.Add("@key", SqlDbType.NVarChar, 200).Value = filter.SupplierKey;
        command.Parameters.Add("@status", SqlDbType.NVarChar, 20).Value =
            filter.Status is PurchaseStatuses.Draft or PurchaseStatuses.Approved ? filter.Status : "";
        command.Parameters.Add("@text", SqlDbType.NVarChar, 100).Value = filter.Text;
        command.Parameters.Add("@number", SqlDbType.Int).Value = (object?)number ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var invoiceDate = DateOnly.FromDateTime(reader.GetDateTime(5));
            var createdAt = Utc(reader.GetDateTime(10));
            rows.Add((invoiceDate, createdAt, new ListRow
            {
                InvoiceId = reader.GetGuid(0),
                InvoiceNumber = reader.GetInt32(1),
                SupplierName = reader.GetString(2),
                SupplierInvoiceNumber = NullableString(reader, 3),
                PaymentMethod = reader.GetString(4),
                InvoiceDate = invoiceDate,
                Status = reader.GetString(6),
                TotalCost = reader.GetDecimal(7),
                LineCount = reader.GetInt32(8),
                CreatedByName = NullableString(reader, 9),
                CreatedAt = createdAt,
                ApprovedByName = NullableString(reader, 11),
                ApprovedAt = reader.IsDBNull(12) ? null : Utc(reader.GetDateTime(12)),
                Notes = NullableString(reader, 13),
                CentralPending = reader.GetInt32(14),
                CentralError = NullableString(reader, 15),
                Legacy = reader.GetBoolean(16),
                OtherDevice = fromOtherDevice && !reader.GetBoolean(16),
                ReturnLines = reader.GetInt32(17),
            }));
        }

        return rows;
    }

    public async Task<object> GetAsync(PosDeviceContext actor, Guid invoiceId, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        if (await ReadHeaderAsync(local, null, actor, invoiceId, lockRow: false, cancellationToken) is not null)
        {
            return await DetailAsync(local, actor, invoiceId, cancellationToken);
        }

        // للعرض: مستوردة من النظام القديم، أو أُدخلت على جهاز آخر (في المركز، أو نسخة جهاز مستقل).
        await using var central = await TryOpenCentralAsync(cancellationToken)
            ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
        if (CentralFollowerRoute.Current is null
            && await LegacyColumnAsync(central, cancellationToken)
            && await ReadHeaderAsync(central, null, actor, invoiceId, lockRow: false, cancellationToken) is { } stored
            && (stored.Legacy || stored.Status == PurchaseStatuses.Approved))
        {
            return await DetailAsync(central, actor, invoiceId, cancellationToken, returnsConnection: stored.Legacy ? local : null, otherDevice: !stored.Legacy);
        }

        return await MirroredDetailAsync(local, central, actor, invoiceId, cancellationToken)
            ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
    }

    // ------------------------------------------------------------------
    // الحفظ والحذف
    // ------------------------------------------------------------------

    /// <summary>
    /// (غير مستعملة من الشاشة بعد 6 ديسمبر) فاتورة فارغة برقم محجوز. الشاشة تحجز الرقم عند أول حفظ في SaveAsync.
    /// </summary>
    public async Task<object> CreateAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        int documentNumber;
        await using (var central = await OpenCentralAsync(cancellationToken))
        {
            documentNumber = await ReserveNumberAsync(central, actor.BusinessId, cancellationToken);
        }

        var invoiceId = Guid.NewGuid();
        await using var connection = await OpenLocalAsync(cancellationToken);
        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.PurchaseInvoices
                (InvoiceID, BusinessID, BranchID, StationID, DeviceID, SupplierName, SupplierKey, PaymentMethod, InvoiceDate,
                 Status, TotalCost, LineCount, CreatedByUserID, CreatedByName, UpdatedByName, DocumentNumber)
            VALUES (@id, @business, @branch, @station, @device, N'', N'', N'Credit', CAST(GETDATE() AS date),
                    N'Draft', 0, 0, @user, @by, @by, @number);
            """,
            connection))
        {
            Id(insert, "@id", invoiceId);
            Id(insert, "@business", actor.BusinessId);
            Id(insert, "@branch", actor.BranchId);
            Id(insert, "@station", actor.StationId);
            Id(insert, "@device", actor.DeviceId);
            Id(insert, "@user", actor.UserId);
            Text(insert, "@by", actor.DisplayName, 200);
            insert.Parameters.Add("@number", SqlDbType.Int).Value = documentNumber;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        return await DetailAsync(connection, actor, invoiceId, cancellationToken);
    }

    private static async Task<int> ReserveNumberAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        if (!await TableReadyAsync(central, "dbo.PurchaseInvoiceCounters", cancellationToken))
        {
            throw new PurchaseException("المركز لم يُحدَّث بعد لأرقام فواتير الشراء (الترحيل 050). شغّل النسخة المحدثة على المركز.", StatusCodes.Status503ServiceUnavailable);
        }

        await using var command = new SqlCommand(
            """
            SET XACT_ABORT ON;
            DECLARE @next int;
            BEGIN TRANSACTION;
            UPDATE dbo.PurchaseInvoiceCounters WITH (UPDLOCK, HOLDLOCK)
            SET @next = LastNumber = LastNumber + 1, UpdatedAt = SYSUTCDATETIME()
            WHERE BusinessID = @business;
            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO dbo.PurchaseInvoiceCounters (BusinessID, LastNumber) VALUES (@business, 1);
                SET @next = 1;
            END;
            COMMIT TRANSACTION;
            SELECT @next;
            """,
            central);
        Id(command, "@business", businessId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>
    /// مسودة: يُحفظ الرأس وكل الأسطر (تُستبدل الأسطر كلها). فاتورة مثبّتة: الملاحظات ورقم فاتورة التاجر وطريقة الدفع فقط،
    /// كما في النظام القديم. لا تُنشأ فاتورة فارغة عند فتح الشاشة (ثغرة في النظام القديم): الحفظ الأول ينشئها.
    /// </summary>
    public async Task<object> SaveAsync(PosDeviceContext actor, SaveRequest request, CancellationToken cancellationToken, bool quick = false)
    {
        var supplierName = PurchaseRules.CleanName(request.SupplierName);
        var payment = PurchasePaymentMethods.Normalize(request.PaymentMethod);
        var supplierInvoice = Limit(PurchaseRules.CleanName(request.SupplierInvoiceNumber), 100);
        var notes = Limit(request.Notes?.Trim(), 1000);
        var lines = request.Lines ?? [];
        var itemIds = lines.Select(line => line.ItemId ?? Guid.Empty).ToList();

        // الأصناف ووحداتها من جدول الأصناف في المركز، ومن قاعدة هذا الجهاز إن كان المركز غير متاح.
        Dictionary<Guid, (string Number, string Name)>? centralItems = null;
        IReadOnlyList<StockUnitLink>? centralLinks = null;
        await using (var central = await TryOpenCentralAsync(cancellationToken))
        {
            if (central is not null)
            {
                (centralItems, centralLinks) = await ReadItemsAndLinksAsync(central, itemIds, cancellationToken);
            }
        }

        await using var connection = await OpenLocalAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            var existing = request.InvoiceId is Guid id
                ? await ReadHeaderAsync(connection, transaction, actor, id, lockRow: true, cancellationToken)
                    ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound)
                : null;

            if (existing is { Status: PurchaseStatuses.Approved })
            {
                await using var update = new SqlCommand(
                    """
                    UPDATE dbo.PurchaseInvoices
                    SET SupplierInvoiceNumber = @supplierInvoice, PaymentMethod = @payment, Notes = @notes,
                        UpdatedByName = @by, UpdatedAt = SYSUTCDATETIME()
                    WHERE InvoiceID = @id;
                    """,
                    connection,
                    transaction);
                Id(update, "@id", existing.InvoiceId);
                Text(update, "@supplierInvoice", supplierInvoice, 100);
                Text(update, "@payment", payment, 20);
                Text(update, "@notes", notes, 1000);
                Text(update, "@by", actor.DisplayName, 200);
                await update.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return await DetailAsync(connection, actor, existing.InvoiceId, cancellationToken, quick ? ItemDetail.None : ItemDetail.Central);
            }

            if (supplierName.Length == 0)
            {
                throw new PurchaseException("اختر التاجر أو اكتب اسمه.");
            }

            if (supplierName.Length > 200)
            {
                throw new PurchaseException("اسم التاجر طويل جداً.");
            }

            if (lines.Count > PurchaseRules.MaxLines)
            {
                throw new PurchaseException($"الحد الأقصى {PurchaseRules.MaxLines} صنف في الفاتورة.");
            }

            // التاجر من سجل الفواتير السابقة: نفس المفتاح يأخذ الكتابة الموجودة، فلا يتكرر التاجر بكتابتين.
            var supplierKey = PurchaseRules.SupplierKey(supplierName);
            supplierName = await ExistingSupplierSpellingAsync(connection, transaction, actor, supplierKey, cancellationToken) ?? supplierName;

            var items = centralItems ?? await ReadItemsAsync(connection, transaction, itemIds, cancellationToken);
            var links = centralLinks ?? await ReadLinksAsync(connection, transaction, cancellationToken);
            var seen = new HashSet<Guid>();
            var prepared = new List<(Guid ItemId, string Number, string Name, decimal Quantity, decimal Cost, decimal Total)>();
            var returnLinks = new List<(Guid ItemId, ReturnLinkRequest Link, decimal Quantity)>();
            var directions = new List<(Guid OwnerItemId, decimal Quantity, string ItemNumber)>();
            foreach (var line in lines)
            {
                var itemId = line.ItemId ?? Guid.Empty;
                if (!items.TryGetValue(itemId, out var item))
                {
                    throw new PurchaseException("صنف في الفاتورة غير موجود أو غير فعال.");
                }

                if (!seen.Add(itemId))
                {
                    throw new PurchaseException($"الصنف {item.Number} مكرر في الفاتورة.");
                }

                PurchaseRules.ValidateLine(line.Quantity, line.UnitCost, item.Number);
                var resolution = Resolve(itemId, links, item.Number);
                var quantity = PurchaseRules.Round4(line.Quantity!.Value);
                var cost = PurchaseRules.Round4(line.UnitCost!.Value);
                prepared.Add((itemId, item.Number, item.Name, quantity, cost, PurchaseRules.LineTotal(quantity, cost, line.LineTotal)));
                directions.Add((resolution.StockOwnerItemId, quantity, item.Number));
                if (quantity < 0)
                {
                    // المسودة تقبل ربطاً ناقصاً (الحفظ التلقائي قبل اختيار الفواتير)؛ التثبيت يطلبه كاملاً.
                    var cleaned = PurchaseReturnRules.Clean(
                        (line.Links ?? []).Select(link => new PurchaseReturnLink(link.SourceInvoiceId ?? Guid.Empty, link.Quantity ?? 0m)),
                        item.Number);
                    PurchaseReturnRules.RequireNotOver(quantity, cleaned, item.Number);
                    foreach (var link in cleaned)
                    {
                        var request0 = (line.Links ?? []).First(candidate => candidate.SourceInvoiceId == link.SourceInvoiceId);
                        returnLinks.Add((itemId, request0, link.Quantity));
                    }
                }
            }

            PurchaseReturnRules.RequireOneDirectionPerOwner(directions);
            if (directions.Any(line => line.Quantity < 0) && !await TableReadyAsync(connection, transaction, "dbo.PurchaseReturnLinks", cancellationToken))
            {
                throw new PurchaseException("قاعدة هذا الجهاز لم تُحدَّث بعد لمرتجع التاجر (الترحيل 085). حدّث التطبيق.", StatusCodes.Status503ServiceUnavailable);
            }

            var invoiceId = existing?.InvoiceId ?? Guid.NewGuid();
            // رقم الفاتورة الموحّد للشركة يُحجز عند أول حفظ فقط (بعد اجتياز كل الفحوص)، فلا تُحجز أرقام لفواتير تُتجاهل.
            int? newNumber = null;
            if (existing is null)
            {
                await using var numberSource = await OpenCentralAsync(cancellationToken);
                newNumber = await ReserveNumberAsync(numberSource, actor.BusinessId, cancellationToken);
            }

            var total = prepared.Sum(line => line.Total);
            var date = request.InvoiceDate ?? existing?.InvoiceDate ?? DateOnly.FromDateTime(DateTime.Now);
            await using (var header = new SqlCommand(
                existing is null
                    ? """
                      INSERT INTO dbo.PurchaseInvoices
                          (InvoiceID, BusinessID, BranchID, StationID, DeviceID, SupplierName, SupplierKey, SupplierInvoiceNumber,
                           PaymentMethod, InvoiceDate, Notes, Status, TotalCost, LineCount, CreatedByUserID, CreatedByName, UpdatedByName, DocumentNumber)
                      VALUES (@id, @business, @branch, @station, @device, @supplier, @key, @supplierInvoice,
                              @payment, @date, @notes, N'Draft', @total, @count, @user, @by, @by, @number);
                      """
                    : """
                      UPDATE dbo.PurchaseInvoices
                      SET SupplierName = @supplier, SupplierKey = @key, SupplierInvoiceNumber = @supplierInvoice,
                          PaymentMethod = @payment, InvoiceDate = @date, Notes = @notes, TotalCost = @total, LineCount = @count,
                          UpdatedByName = @by, UpdatedAt = SYSUTCDATETIME()
                      WHERE InvoiceID = @id;
                      DELETE FROM dbo.PurchaseInvoiceLines WHERE InvoiceID = @id;
                      """,
                connection,
                transaction))
            {
                Id(header, "@id", invoiceId);
                Id(header, "@business", actor.BusinessId);
                Id(header, "@branch", actor.BranchId);
                Id(header, "@station", actor.StationId);
                Id(header, "@device", actor.DeviceId);
                Id(header, "@user", actor.UserId);
                Text(header, "@supplier", supplierName, 200);
                Text(header, "@key", supplierKey, 200);
                Text(header, "@supplierInvoice", supplierInvoice, 100);
                Text(header, "@payment", payment, 20);
                header.Parameters.Add("@date", SqlDbType.Date).Value = date.ToDateTime(TimeOnly.MinValue);
                Text(header, "@notes", notes, 1000);
                Money(header, "@total", total);
                header.Parameters.Add("@count", SqlDbType.Int).Value = prepared.Count;
                Text(header, "@by", actor.DisplayName, 200);
                header.Parameters.Add("@number", SqlDbType.Int).Value = (object?)newNumber ?? DBNull.Value;
                await header.ExecuteNonQueryAsync(cancellationToken);
            }

            // كل الأسطر في أمر واحد (كانت أمراً لكل سطر).
            await using (var insert = new SqlCommand(
                """
                INSERT INTO dbo.PurchaseInvoiceLines (LineID, InvoiceID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, UnitCost, LineTotal)
                SELECT NEWID(), @invoice, line.[no], line.item, line.number, line.name, line.quantity, line.cost, line.total
                FROM OPENJSON(@lines) WITH (
                    [no] int '$.no',
                    item uniqueidentifier '$.item',
                    number nvarchar(100) '$.number',
                    name nvarchar(500) '$.name',
                    quantity decimal(18, 4) '$.quantity',
                    cost decimal(19, 4) '$.cost',
                    total decimal(19, 4) '$.total') AS line;
                """,
                connection,
                transaction))
            {
                Id(insert, "@invoice", invoiceId);
                insert.Parameters.Add("@lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(prepared.Select((line, index) => new
                {
                    no = index + 1,
                    item = line.ItemId,
                    number = Limit(line.Number, 100),
                    name = Limit(line.Name, 500),
                    quantity = line.Quantity,
                    cost = line.Cost,
                    total = line.Total,
                }), Json);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await WriteReturnLinksAsync(connection, transaction, invoiceId, returnLinks, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return await DetailAsync(connection, actor, invoiceId, cancellationToken, quick ? ItemDetail.None : ItemDetail.Central);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// كما في النظام القديم: الفاتورة المثبّتة يُلغى تثبيتها أولاً (تنعكس الكمية والتكلفة وقيد التاجر)، ثم تُحذف.
    /// </summary>
    public async Task<object> DeleteAsync(PosDeviceContext actor, Guid invoiceId, CancellationToken cancellationToken)
    {
        string status;
        await using (var check = await OpenLocalAsync(cancellationToken))
        {
            var current = await ReadHeaderAsync(check, null, actor, invoiceId, lockRow: false, cancellationToken)
                ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
            status = current.Status;
        }

        if (status == PurchaseStatuses.Approved)
        {
            await UnapproveAsync(actor, invoiceId, cancellationToken);
        }

        await using var connection = await OpenLocalAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var header = await ReadHeaderAsync(connection, transaction, actor, invoiceId, lockRow: true, cancellationToken)
            ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
        if (header.Status != PurchaseStatuses.Draft)
        {
            throw new PurchaseException("ألغِ تثبيت الفاتورة أولاً، ثم احذفها.", StatusCodes.Status409Conflict);
        }

        await using (var delete = new SqlCommand("DELETE FROM dbo.PurchaseInvoices WHERE InvoiceID = @id AND Status = N'Draft';", connection, transaction))
        {
            Id(delete, "@id", invoiceId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new { deleted = true, invoiceId };
    }

    // ------------------------------------------------------------------
    // التثبيت وإلغاؤه
    // ------------------------------------------------------------------

    public async Task<object> ApproveAsync(PosDeviceContext actor, Guid invoiceId, CancellationToken cancellationToken)
    {
        InvoiceHeader header;
        List<InvoiceLine> lines;
        IReadOnlyList<StockUnitLink> links;
        Dictionary<Guid, StockOwnerResolution> resolutions;
        List<Guid> owners;
        await using (var local = await OpenLocalAsync(cancellationToken))
        {
            header = await ReadHeaderAsync(local, null, actor, invoiceId, lockRow: false, cancellationToken)
                ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
            lines = await ReadLinesAsync(local, null, invoiceId, cancellationToken);

            if (header.Status != PurchaseStatuses.Draft)
            {
                throw new PurchaseException("الفاتورة مثبّتة مسبقاً.", StatusCodes.Status409Conflict);
            }

            PurchaseRules.RequireApprovable(lines.Select(line => (line.ItemNumber, line.Quantity, line.UnitCost)).ToList());

            links = await ReadLinksAsync(local, null, cancellationToken);
            resolutions = lines.ToDictionary(line => line.LineId, line => Resolve(line.ItemId, links, line.ItemNumber));
            owners = resolutions.Values.Select(resolution => resolution.StockOwnerItemId).Distinct().ToList();

            // الكمية تُرحَّل على قاعدة هذا الجهاز: الصنف يجب أن يكون قد وصلها من المركز.
            var present = await ReadItemsAsync(local, null, owners, cancellationToken);
            var missing = lines.FirstOrDefault(line => !present.ContainsKey(resolutions[line.LineId].StockOwnerItemId));
            if (missing is not null)
            {
                throw new PurchaseException($"الصنف {missing.ItemNumber} لم يصل هذا الجهاز بعد من المركز. انتظر المزامنة ثم ثبّت.", StatusCodes.Status409Conflict);
            }

            PurchaseReturnRules.RequireOneDirectionPerOwner(lines.Select(line => (resolutions[line.LineId].StockOwnerItemId, line.Quantity, line.ItemNumber)));
        }

        // مرتجع للتاجر: كل كمية سالبة مربوطة بفواتيرها الأصلية المثبّتة من نفس التاجر، ولا تتجاوز ما بقي فيها.
        ReturnPlan? returns = null;
        if (lines.Any(line => line.Quantity < 0))
        {
            await using var local = await OpenLocalAsync(cancellationToken);
            returns = await PlanReturnsAsync(local, actor, header, lines, resolutions, links, cancellationToken);
        }

        // كمية الشركة قبل الفاتورة تُقرأ من المركز. التثبيت لا يُكمل بتكلفة محسوبة من فرع واحد.
        Dictionary<Guid, decimal> companyQuantities;
        Dictionary<Guid, decimal> centralCosts;
        Dictionary<Guid, PurchasePreviousCost.Previous> previousCosts;
        await using (var central = await OpenCentralAsync(cancellationToken))
        {
            if (returns is not null) await RequireCentralReturnsAsync(central, cancellationToken);
            (companyQuantities, centralCosts) = await CompanyQuantitiesAndCostsAsync(central, actor.BusinessId, owners, cancellationToken);
            await using var purchases = await OpenLocalAsync(cancellationToken);
            previousCosts = await TryPreviousCostsAsync(purchases, central, actor, links, lines.Select(line => line.ItemId).Distinct().ToList(), invoiceId, null, cancellationToken);
        }

        var ownerLines = lines.Select(line =>
        {
            var resolution = resolutions[line.LineId];
            return new PurchaseOwnerLine(resolution.StockOwnerItemId, line.Quantity * resolution.BaseQuantityFactor, line.LineTotal);
        }).ToList();
        var totals = PurchaseRules.OwnerTotals(ownerLines).ToDictionary(total => total.OwnerItemId);
        var now = DateTime.UtcNow;

        await stock.InTransactionAsync<int>(async (session, token) =>
        {
            var current = await ReadHeaderAsync(session.Connection, session.Transaction, actor, invoiceId, lockRow: true, token)
                ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
            var fresh = await ReadLinesAsync(session.Connection, session.Transaction, invoiceId, token);
            if (current.Status != PurchaseStatuses.Draft
                || current.ApprovalRound != header.ApprovalRound
                || !fresh.Select(line => line.LineId).OrderBy(id => id).SequenceEqual(lines.Select(line => line.LineId).OrderBy(id => id)))
            {
                throw new PurchaseException("تغيّرت الفاتورة على جهاز آخر. أعد فتحها.", StatusCodes.Status409Conflict);
            }

            if (returns is not null) await ConfirmReturnsAsync(session, invoiceId, returns, links, token);

            var localCosts = await LocalOwnerCostsAsync(session, actor.BranchId, owners, token);
            var before = new Dictionary<Guid, decimal?>();
            var after = new Dictionary<Guid, decimal>();
            foreach (var total in totals.Values)
            {
                decimal? cost = localCosts.GetValueOrDefault(total.OwnerItemId);
                if (cost is not > 0m && centralCosts.TryGetValue(total.OwnerItemId, out var centralCost)) cost = centralCost;
                if (cost is not > 0m) cost = null;
                before[total.OwnerItemId] = cost;
                after[total.OwnerItemId] = PurchaseRules.CompanyCost(
                    companyQuantities.GetValueOrDefault(total.OwnerItemId),
                    cost,
                    total.Quantity,
                    total.AverageCost);
            }

            var posted = new List<object>(lines.Count);
            foreach (var line in lines)
            {
                var resolution = resolutions[line.LineId];
                var ownerQuantity = line.Quantity * resolution.BaseQuantityFactor;
                var ownerCost = PurchaseRules.Round4(line.LineTotal / ownerQuantity);
                var postedLineId = Guid.NewGuid();
                // السطر السالب يُخرج الكمية من مخزون الفرع كمرتجع شراء.
                var postType = ownerQuantity < 0 ? StockSourceTypes.PurchaseReturn : StockSourceTypes.Purchase;
                if (CentralFollowerRoute.Current is { } follower)
                {
                    await PostFollowerStockAsync(session, actor, follower, header, resolution.StockOwnerItemId, postedLineId, postType, ownerQuantity, token);
                }
                else
                await stock.PostDeltaAsync(
                    new StockDeltaRequest(
                        actor.BranchId,
                        resolution.StockOwnerItemId,
                        postType,
                        invoiceId,
                        postedLineId,
                        ownerQuantity,
                        ownerCost,
                        now,
                        actor.UserId),
                    session,
                    token);

                posted.Add(new
                {
                    line = line.LineId,
                    owner = resolution.StockOwnerItemId,
                    ownerQuantity,
                    ownerCost,
                    before = before[resolution.StockOwnerItemId],
                    after = after[resolution.StockOwnerItemId],
                    company = companyQuantities.GetValueOrDefault(resolution.StockOwnerItemId),
                    previous = previousCosts.GetValueOrDefault(line.ItemId)?.Cost,
                    posted = postedLineId,
                });
            }

            // بيانات التثبيت لكل الأسطر في أمر واحد (كانت أمراً لكل سطر).
            await using (var update = new SqlCommand(
                """
                UPDATE target
                SET OwnerItemID = source.owner, OwnerQuantity = source.ownerQuantity, OwnerUnitCost = source.ownerCost,
                    CostBefore = source.before, CostAfter = source.after, CompanyQuantityBefore = source.company,
                    PreviousCost = source.previous,
                    PostedLineID = source.posted, ReversalLineID = NULL
                FROM dbo.PurchaseInvoiceLines AS target
                INNER JOIN OPENJSON(@lines) WITH (
                    line uniqueidentifier '$.line',
                    owner uniqueidentifier '$.owner',
                    ownerQuantity decimal(18, 4) '$.ownerQuantity',
                    ownerCost decimal(19, 4) '$.ownerCost',
                    before decimal(19, 4) '$.before',
                    after decimal(19, 4) '$.after',
                    company decimal(18, 4) '$.company',
                    previous decimal(19, 4) '$.previous',
                    posted uniqueidentifier '$.posted') AS source ON source.line = target.LineID
                WHERE target.InvoiceID = @invoice;
                """,
                session.Connection,
                session.Transaction))
            {
                Id(update, "@invoice", invoiceId);
                update.Parameters.Add("@lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(posted, Json);
                await update.ExecuteNonQueryAsync(token);
            }

            // الحركة تحسب متوسط هذا الفرع وحده. تكلفة الشركة تُكتب بعدها لكل مالك، ومنه لكل وحداته.
            // الحاسوب التابع: «الفرع» هو المركز، والتكلفة الجديدة تُكتب لكل فروع المنشأة عند الإرسال (SendAsync) فوراً.
            foreach (var (owner, cost) in CentralFollowerRoute.Current is null ? after : [])
            {
                await stock.SetOwnerCostAsync(session, actor.BranchId, owner, cost, token);
            }

            await using (var approve = new SqlCommand(
                """
                UPDATE dbo.PurchaseInvoices
                SET Status = N'Approved', ApprovalRound = ApprovalRound + 1, ApprovedByName = @by, ApprovedAt = SYSUTCDATETIME(),
                    UpdatedByName = @by, UpdatedAt = SYSUTCDATETIME()
                WHERE InvoiceID = @id;
                """,
                session.Connection,
                session.Transaction))
            {
                Id(approve, "@id", invoiceId);
                Text(approve, "@by", actor.DisplayName, 200);
                await approve.ExecuteNonQueryAsync(token);
            }

            await EnqueueAsync(session, current, "Approve", current.TotalCost, actor.DisplayName, CostChanges(after, links), token, returns?.Credits);
            return 0;
        }, cancellationToken);

        await TryPublishAsync(cancellationToken);
        await using var read = await OpenLocalAsync(cancellationToken);
        // معلومات الأصناف من قاعدة هذا الجهاز: تكفي لعرض الفاتورة المثبّتة وتوفّر ذهابات إلى المركز.
        return await DetailAsync(read, actor, invoiceId, cancellationToken, ItemDetail.Local);
    }

    public async Task<object> UnapproveAsync(PosDeviceContext actor, Guid invoiceId, CancellationToken cancellationToken)
    {
        InvoiceHeader header;
        List<InvoiceLine> lines;
        IReadOnlyList<StockUnitLink> links;
        await using (var connection = await OpenLocalAsync(cancellationToken))
        {
            header = await ReadHeaderAsync(connection, null, actor, invoiceId, lockRow: false, cancellationToken)
                ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
            lines = await ReadLinesAsync(connection, null, invoiceId, cancellationToken);
            links = await ReadLinksAsync(connection, null, cancellationToken);
        }

        if (header.Status != PurchaseStatuses.Approved)
        {
            throw new PurchaseException("الفاتورة غير مثبّتة.", StatusCodes.Status409Conflict);
        }

        if (header.Legacy)
        {
            throw new PurchaseException(LegacyLocked, StatusCodes.Status409Conflict);
        }

        if (lines.Any(line => line.OwnerItemId is null || line.OwnerQuantity is null))
        {
            throw new PurchaseException("بيانات تثبيت الفاتورة ناقصة. لا يمكن إلغاء التثبيت تلقائياً.", StatusCodes.Status409Conflict);
        }

        // فاتورة أصلية عليها مرتجع مثبّت: يُلغى تثبيت المرتجع أولاً، وإلا بقي قيد المرتجع بلا فاتورته.
        List<PurchaseReturnCredit>? credits = null;
        await using (var connection = await OpenLocalAsync(cancellationToken))
        {
            await RequireNoApprovedReturnsAsync(connection, null, invoiceId, cancellationToken);
            if (lines.Any(line => line.Quantity < 0)) credits = await StoredCreditsAsync(connection, null, invoiceId, cancellationToken);
        }

        var totals = PurchaseRules.OwnerTotals(lines.Select(line => new PurchaseOwnerLine(line.OwnerItemId!.Value, line.OwnerQuantity!.Value, line.LineTotal)))
            .ToDictionary(total => total.OwnerItemId);
        var owners = totals.Keys.ToList();
        Dictionary<Guid, decimal> companyQuantities;
        var centralCosts = new Dictionary<Guid, decimal>();
        await using (var central = await OpenCentralAsync(cancellationToken))
        {
            // دفعات التجار (المرحلة 2): الفاتورة الموزَّعة عليها دفعة نشطة لا يُلغى تثبيتها قبل إلغاء الدفعة.
            bool paid;
            (paid, companyQuantities) = await PaymentsAndCompanyQuantitiesAsync(central, invoiceId, actor.BusinessId, owners, cancellationToken);
            if (paid)
            {
                throw new PurchaseException("على هذه الفاتورة دفعات نشطة للتاجر. ألغِ الدفعة أولاً ثم ألغِ تثبيت الفاتورة.", StatusCodes.Status409Conflict);
            }

            // النقطة التابعة للمركز: لا رصيد للصنف في BranchStockBalances غالباً، فالتكلفة الحالية من تكلفة الشركة على المركز.
            if (CentralFollowerRoute.Current is not null)
            {
                (_, centralCosts) = await CompanyQuantitiesAndCostsAsync(central, actor.BusinessId, owners, cancellationToken);
            }
        }

        var now = DateTime.UtcNow;
        await stock.InTransactionAsync<int>(async (session, token) =>
        {
            var current = await ReadHeaderAsync(session.Connection, session.Transaction, actor, invoiceId, lockRow: true, token)
                ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
            if (current.Status != PurchaseStatuses.Approved || current.ApprovalRound != header.ApprovalRound)
            {
                throw new PurchaseException("تغيّرت الفاتورة على جهاز آخر. أعد فتحها.", StatusCodes.Status409Conflict);
            }

            var localCosts = await LocalOwnerCostsAsync(session, actor.BranchId, owners, token);
            var later = await LaterApprovalsAsync(session, invoiceId, current.ApprovedAt, owners, token);
            var restored = new Dictionary<Guid, decimal>();
            foreach (var total in totals.Values)
            {
                var line = lines.First(candidate => candidate.OwnerItemId == total.OwnerItemId);
                var currentCost = localCosts.GetValueOrDefault(total.OwnerItemId);
                if (currentCost is not > 0m && centralCosts.TryGetValue(total.OwnerItemId, out var companyCost)) currentCost = companyCost;
                var next = PurchaseRules.CostAfterUnapproval(
                    currentCost,
                    line.CostBefore,
                    line.CostAfter,
                    later.Contains(total.OwnerItemId),
                    companyQuantities.GetValueOrDefault(total.OwnerItemId),
                    total.Quantity,
                    total.AverageCost);
                if (next is decimal cost && cost != currentCost)
                {
                    restored[total.OwnerItemId] = cost;
                }
            }

            await RequireNoApprovedReturnsAsync(session.Connection, session.Transaction, invoiceId, token);
            var reversals = new List<object>(lines.Count);
            foreach (var line in lines)
            {
                var reversalLineId = Guid.NewGuid();
                // عكس سطر الشراء يُخرج الكمية (مرتجع شراء)، وعكس سطر المرتجع يعيدها إلى المخزون (شراء).
                var reverseType = line.OwnerQuantity!.Value < 0 ? StockSourceTypes.Purchase : StockSourceTypes.PurchaseReturn;
                if (CentralFollowerRoute.Current is { } follower)
                {
                    await PostFollowerStockAsync(session, actor, follower, current, line.OwnerItemId!.Value, reversalLineId, reverseType, -line.OwnerQuantity!.Value, token, reversal: true);
                }
                else
                await stock.PostDeltaAsync(
                    new StockDeltaRequest(
                        actor.BranchId,
                        line.OwnerItemId!.Value,
                        reverseType,
                        invoiceId,
                        reversalLineId,
                        -line.OwnerQuantity!.Value,
                        null,
                        now,
                        actor.UserId),
                    session,
                    token);
                reversals.Add(new { line = line.LineId, reversal = reversalLineId });
            }

            await using (var update = new SqlCommand(
                """
                UPDATE target SET ReversalLineID = source.reversal
                FROM dbo.PurchaseInvoiceLines AS target
                INNER JOIN OPENJSON(@lines) WITH (line uniqueidentifier '$.line', reversal uniqueidentifier '$.reversal') AS source
                    ON source.line = target.LineID
                WHERE target.InvoiceID = @invoice;
                """,
                session.Connection,
                session.Transaction))
            {
                Id(update, "@invoice", invoiceId);
                update.Parameters.Add("@lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(reversals, Json);
                await update.ExecuteNonQueryAsync(token);
            }

            foreach (var (owner, cost) in CentralFollowerRoute.Current is null ? restored : [])
            {
                await stock.SetOwnerCostAsync(session, actor.BranchId, owner, cost, token);
            }

            await using (var reopen = new SqlCommand(
                """
                UPDATE dbo.PurchaseInvoices
                SET Status = N'Draft', UnapprovedByName = @by, UnapprovedAt = SYSUTCDATETIME(),
                    UpdatedByName = @by, UpdatedAt = SYSUTCDATETIME()
                WHERE InvoiceID = @id;
                """,
                session.Connection,
                session.Transaction))
            {
                Id(reopen, "@id", invoiceId);
                Text(reopen, "@by", actor.DisplayName, 200);
                await reopen.ExecuteNonQueryAsync(token);
            }

            await EnqueueAsync(session, current, "Unapprove", -current.TotalCost, actor.DisplayName, CostChanges(restored, links), token, credits);
            return 0;
        }, cancellationToken);

        await TryPublishAsync(cancellationToken);
        await using var read = await OpenLocalAsync(cancellationToken);
        // معلومات الأصناف من قاعدة هذا الجهاز: تكفي لعرض الفاتورة المثبّتة وتوفّر ذهابات إلى المركز.
        return await DetailAsync(read, actor, invoiceId, cancellationToken, ItemDetail.Local);
    }

    // ------------------------------------------------------------------
    // التجار والأصناف
    // ------------------------------------------------------------------

    /// <summary>التجار من سجل الفواتير السابقة (هذا الجهاز ودفتر المركز) بلا تكرار: مفتاح واحد = تاجر واحد.</summary>
    public async Task<object> SuppliersAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var names = new Dictionary<string, (string Name, DateTime Last)>(StringComparer.Ordinal);
        void Add(string key, string name, DateTime last)
        {
            if (!names.TryGetValue(key, out var current) || last > current.Last) names[key] = (name, last);
        }

        await using (var connection = await OpenLocalAsync(cancellationToken))
        await using (var command = new SqlCommand(
            """
            SELECT SupplierKey, SupplierName, UpdatedAt FROM (
                SELECT SupplierKey, SupplierName, UpdatedAt,
                       ROW_NUMBER() OVER (PARTITION BY SupplierKey ORDER BY UpdatedAt DESC) AS Position
                FROM dbo.PurchaseInvoices WHERE BusinessID = @business AND SupplierKey <> N'') AS ranked
            WHERE Position = 1;
            """,
            connection))
        {
            Id(command, "@business", actor.BusinessId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) Add(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2));
        }

        var centralAvailable = false;
        try
        {
            await using var central = await counting.OpenCentralAsync(cancellationToken);
            if (central is not null && await LedgerExistsAsync(central, cancellationToken))
            {
                centralAvailable = true;
                await using var command = new SqlCommand(
                    """
                    SELECT SupplierKey, SupplierName, CreatedAt FROM (
                        SELECT SupplierKey, SupplierName, CreatedAt,
                               ROW_NUMBER() OVER (PARTITION BY SupplierKey ORDER BY CreatedAt DESC) AS Position
                        FROM dbo.SupplierLedger WHERE BusinessID = @business) AS ranked
                    WHERE Position = 1;
                    """,
                    central);
                Id(command, "@business", actor.BusinessId);
                await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                {
                    while (await reader.ReadAsync(cancellationToken)) Add(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2));
                }

                // سجل التجار في المركز (المستورد من النظام القديم، وتجار متابعة النواقص). المفتاح نفسه يمنع التكرار.
                await using var registered = new SqlCommand(
                    """
                    IF OBJECT_ID(N'dbo.Suppliers', N'U') IS NOT NULL
                        SELECT SupplierName, UpdatedAt FROM dbo.Suppliers
                        WHERE BusinessID = @business AND IsActive = 1 AND LEN(LTRIM(RTRIM(SupplierName))) > 0;
                    """,
                    central);
                Id(registered, "@business", actor.BusinessId);
                await using var rows = await registered.ExecuteReaderAsync(cancellationToken);
                while (await rows.ReadAsync(cancellationToken))
                {
                    var name = PurchaseRules.CleanName(rows.GetString(0));
                    var key = PurchaseRules.SupplierKey(name);
                    // كتابة الفواتير السابقة تُقدَّم على كتابة السجل.
                    if (key.Length > 0 && !names.ContainsKey(key)) names[key] = (name, DateTime.MinValue);
                }
            }
        }
        catch (SqlException)
        {
            centralAvailable = false;
        }

        return new
        {
            centralAvailable,
            suppliers = names.Values.Select(value => value.Name).OrderBy(name => name, StringComparer.CurrentCulture).ToList(),
        };
    }

    /// <summary>
    /// بحث صنف للفاتورة: الرقم تماماً أولاً، ثم الاسم. مع التكلفة والكمية الحاليتين في هذا الفرع،
    /// وسعر البيع الأساسي (للتحذير إن كان أقل من التكلفة)، وآخر تكلفة شراء وتاجرها.
    /// </summary>
    public async Task<object> ItemsAsync(PosDeviceContext actor, string? search, CancellationToken cancellationToken)
    {
        var text = (search ?? "").Trim();
        if (text.Length == 0) return new { items = Array.Empty<object>() };
        var digits = ArabicSearchNormalizer.NormalizeDigits(text);
        var strict = ArabicSearchNormalizer.NormalizeStrict(text);
        var loose = ArabicSearchNormalizer.NormalizeLoose(text);
        await using var connection = await OpenLocalAsync(cancellationToken);
        await using var central = await TryOpenCentralAsync(cancellationToken);
        var source = central ?? connection;
        var ids = new List<Guid>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (30) ItemID FROM dbo.Items
            WHERE IsActive = 1
              AND (ItemNumber = @text OR ItemNumber = @digits
                   OR (LEN(@strict) >= 2 AND (ItemNameSearchStrict LIKE N'%' + @strict + N'%' OR ItemNameSearchLoose LIKE N'%' + @loose + N'%'))
                   OR (LEN(@digits) >= 3 AND ItemNumber LIKE @digits + N'%'))
            ORDER BY CASE WHEN ItemNumber = @text OR ItemNumber = @digits THEN 0
                          WHEN ItemNameSearchStrict LIKE @strict + N'%' THEN 1 ELSE 2 END,
                     ItemName;
            """,
            source))
        {
            Text(command, "@text", text, 100);
            Text(command, "@digits", digits, 100);
            Text(command, "@strict", strict, 500);
            Text(command, "@loose", loose, 500);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        }

        var info = await ItemInfoAsync(connection, central, actor, ids, cancellationToken);
        return new { items = ids.Where(info.ContainsKey).Select(id => info[id]).ToList() };
    }

    /// <summary>
    /// رصيد التاجر من دفتر المركز: الفاتورة والدفعة العكسية موجبتان، والدفعة والإلغاء سالبان. القيود الأحدث أولاً.
    /// القيود التي لم تصل المركز بعد من هذا الجهاز تظهر «بانتظار الإرسال».
    /// </summary>
    public async Task<object> SupplierBalanceAsync(PosDeviceContext actor, string? supplier, CancellationToken cancellationToken)
    {
        var key = PurchaseRules.SupplierKey(supplier);
        if (key.Length == 0) throw new PurchaseException("اختر التاجر.");
        await TryPublishAsync(cancellationToken);

        var pending = new List<object>();
        decimal pendingTotal = 0;
        await using (var local = await OpenLocalAsync(cancellationToken))
        await using (var command = new SqlCommand(
            "SELECT Payload, CreatedAt, LastError FROM dbo.PurchaseCentralOutbox WHERE SentAt IS NULL ORDER BY Sequence;",
            local))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var payload = JsonSerializer.Deserialize<OutboxPayload>(reader.GetString(0), Json);
                if (payload is null || payload.SupplierKey != key || payload.BusinessId != actor.BusinessId) continue;
                pendingTotal += payload.Amount;
                pending.Add(new
                {
                    invoiceId = payload.InvoiceId,
                    invoiceNumber = payload.InvoiceNumber,
                    amount = payload.Amount,
                    entryDate = payload.EntryDate,
                    createdAt = Utc(reader.GetDateTime(1)),
                    error = NullableString(reader, 2),
                });
            }
        }

        await using var central = await OpenCentralAsync(cancellationToken);
        var hasPayments = await PaymentTablesExistAsync(central, cancellationToken);
        var payments = hasPayments
            ? await LedgerPaymentsAsync(central, actor.BusinessId, key, cancellationToken)
            : new Dictionary<Guid, object>();
        var entries = new List<object>();
        decimal balance = 0;
        string? name = null;
        var hasNotes = await LedgerNotesExistAsync(central, cancellationToken);
        bool hasMethods;
        await using (var check = new SqlCommand(
            "SELECT CASE WHEN COL_LENGTH(N'dbo.SupplierPayments', N'ChequeSource') IS NOT NULL AND OBJECT_ID(N'dbo.SupplierPaymentImages', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
            central))
        {
            hasMethods = Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) == 1;
        }

        bool hasReturns;
        await using (var check = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.SupplierLedger', N'ReturnInvoiceID') IS NULL THEN 0 ELSE 1 END;", central))
        {
            hasReturns = Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) == 1;
        }

        await using (var command = new SqlCommand(
            $"""
            SELECT ledger.EntryID, ledger.EntryType, ledger.Amount, ledger.InvoiceID, ledger.InvoiceNumber, ledger.SupplierInvoiceNumber,
                   ledger.PaymentMethod, ledger.EntryDate, ledger.CreatedByName, ledger.CreatedAt, branch.BranchName, ledger.SupplierName,
                   {(hasPayments ? "ledger.PaymentID" : "CAST(NULL AS uniqueidentifier)")},
                   {(hasNotes ? "ledger.Notes" : "CAST(NULL AS nvarchar(1000))")},
                   {(hasReturns ? "ledger.ReturnInvoiceID, ledger.ReturnInvoiceNumber" : "CAST(NULL AS uniqueidentifier), CAST(NULL AS int)")}
            FROM dbo.SupplierLedger AS ledger
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = ledger.BranchID
            WHERE ledger.BusinessID = @business AND ledger.SupplierKey = @key
            ORDER BY ledger.EntryDate, ledger.CreatedAt, ledger.EntryID;
            """,
            central))
        {
            Id(command, "@business", actor.BusinessId);
            Text(command, "@key", key, 200);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var amount = reader.GetDecimal(2);
                balance += amount;
                name = reader.GetString(11);
                entries.Add(new
                {
                    entryId = reader.GetGuid(0),
                    entryType = reader.GetString(1),
                    amount,
                    balance,
                    invoiceId = reader.IsDBNull(3) ? (Guid?)null : reader.GetGuid(3),
                    invoiceNumber = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4),
                    supplierInvoiceNumber = NullableString(reader, 5),
                    paymentMethod = NullableString(reader, 6),
                    entryDate = DateOnly.FromDateTime(reader.GetDateTime(7)),
                    createdByName = NullableString(reader, 8),
                    createdAt = Utc(reader.GetDateTime(9)),
                    branchName = NullableString(reader, 10),
                    payment = reader.IsDBNull(12) ? null : payments.GetValueOrDefault(reader.GetGuid(12)),
                    notes = NullableString(reader, 13),
                    returnInvoiceId = reader.IsDBNull(14) ? (Guid?)null : reader.GetGuid(14),
                    returnInvoiceNumber = reader.IsDBNull(15) ? (int?)null : reader.GetInt32(15),
                });
            }
        }

        // الأحدث أولاً (التاريخ والوقت). الرصيد الجاري حُسب بالترتيب التصاعدي أعلاه.
        entries.Reverse();
        return new
        {
            supplierName = name ?? PurchaseRules.CleanName(supplier),
            balance,
            pendingTotal,
            entries,
            pending,
        };
    }

    /// <summary>أعمدة استيراد النظام القديم في دفتر التاجر ودفعاته (ترحيل المركز 070).</summary>
    private static async Task<bool> LedgerNotesExistAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN COL_LENGTH(N'dbo.SupplierLedger', N'Notes') IS NOT NULL
                         AND COL_LENGTH(N'dbo.SupplierPayments', N'Notes') IS NOT NULL THEN 1 ELSE 0 END;
            """,
            central);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    /// <summary>جداول الدفعات (ترحيل المركز 051): بدونها يُعرض الكشف بلا تفاصيل الدفعات.</summary>
    private static async Task<bool> PaymentTablesExistAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NOT NULL
                         AND OBJECT_ID(N'dbo.SupplierPaymentAllocations', N'U') IS NOT NULL
                         AND OBJECT_ID(N'dbo.Banks', N'U') IS NOT NULL
                         AND COL_LENGTH(N'dbo.SupplierLedger', N'PaymentID') IS NOT NULL THEN 1 ELSE 0 END;
            """,
            central);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    /// <summary>
    /// تفاصيل دفعات التاجر لكشفه: البنك ورقم الشيك وتاريخ استحقاقه والمستلم والحالة والفواتير التي غطّتها بمبالغها.
    /// تُربط بقيدَي الدفعة وإلغائها عبر PaymentID.
    /// </summary>
    private static async Task<Dictionary<Guid, object>> LedgerPaymentsAsync(SqlConnection central, Guid businessId, string key, CancellationToken cancellationToken)
    {
        var lines = new Dictionary<Guid, List<object>>();
        await using (var command = new SqlCommand(
            """
            SELECT alloc.PaymentID, alloc.InvoiceID, alloc.Amount, invoice.InvoiceNumber, invoice.SupplierInvoiceNumber
            FROM dbo.SupplierPaymentAllocations AS alloc
            INNER JOIN dbo.SupplierPayments AS pay ON pay.PaymentID = alloc.PaymentID
            OUTER APPLY (
                SELECT TOP (1) ledger.InvoiceNumber, ledger.SupplierInvoiceNumber
                FROM dbo.SupplierLedger AS ledger
                WHERE ledger.BusinessID = pay.BusinessID AND ledger.InvoiceID = alloc.InvoiceID AND ledger.InvoiceNumber IS NOT NULL
                ORDER BY ledger.CreatedAt DESC) AS invoice
            WHERE pay.BusinessID = @business AND pay.SupplierKey = @key
            ORDER BY invoice.InvoiceNumber;
            """,
            central))
        {
            Id(command, "@business", businessId);
            Text(command, "@key", key, 200);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var paymentId = reader.GetGuid(0);
                if (!lines.TryGetValue(paymentId, out var list)) lines[paymentId] = list = [];
                list.Add(new
                {
                    invoiceId = reader.GetGuid(1),
                    amount = reader.GetDecimal(2),
                    invoiceNumber = reader.IsDBNull(3) ? (int?)null : reader.GetInt32(3),
                    supplierInvoiceNumber = NullableString(reader, 4),
                });
            }
        }

        var payments = new Dictionary<Guid, object>();
        var hasNotes = await LedgerNotesExistAsync(central, cancellationToken);
        bool hasMethods;
        await using (var check = new SqlCommand(
            "SELECT CASE WHEN COL_LENGTH(N'dbo.SupplierPayments', N'ChequeSource') IS NOT NULL AND OBJECT_ID(N'dbo.SupplierPaymentImages', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
            central))
        {
            hasMethods = Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) == 1;
        }

        await using (var command = new SqlCommand(
            $"""
            SELECT pay.PaymentID, pay.Method, {(hasMethods ? "COALESCE(bank.BankName, pay.ExternalBankName)" : "bank.BankName")},
                   pay.ChequeNumber, pay.DueDate, pay.ReceiverName, pay.Status, pay.ReverseReason,
                   {(hasNotes ? "pay.Notes" : "CAST(NULL AS nvarchar(1000))")},
                   {(hasMethods ? "pay.ChequeSource, CASE WHEN img.PaymentID IS NULL THEN 0 ELSE 1 END" : "CAST(NULL AS nvarchar(200)), 0")},
                   pay.Amount, pay.PaymentDate, pay.CreatedByName, pay.CreatedAt, pay.ReversedByName, pay.ReversedAt
            FROM dbo.SupplierPayments AS pay
            LEFT JOIN dbo.Banks AS bank ON bank.BankID = pay.BankID
            {(hasMethods ? "LEFT JOIN dbo.SupplierPaymentImages AS img ON img.PaymentID = pay.PaymentID" : "")}
            WHERE pay.BusinessID = @business AND pay.SupplierKey = @key;
            """,
            central))
        {
            Id(command, "@business", businessId);
            Text(command, "@key", key, 200);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var paymentId = reader.GetGuid(0);
                payments[paymentId] = new
                {
                    paymentId,
                    method = reader.GetString(1),
                    bankName = NullableString(reader, 2),
                    chequeNumber = NullableString(reader, 3),
                    dueDate = reader.IsDBNull(4) ? (DateOnly?)null : DateOnly.FromDateTime(reader.GetDateTime(4)),
                    receiverName = NullableString(reader, 5),
                    status = reader.GetString(6),
                    reverseReason = NullableString(reader, 7),
                    notes = NullableString(reader, 8),
                    chequeSource = NullableString(reader, 9),
                    hasImage = Convert.ToInt32(reader.GetValue(10)) == 1,
                    amount = reader.GetDecimal(11),
                    paymentDate = DateOnly.FromDateTime(reader.GetDateTime(12)),
                    createdByName = NullableString(reader, 13),
                    createdAt = DateTime.SpecifyKind(reader.GetDateTime(14), DateTimeKind.Utc),
                    reversedByName = NullableString(reader, 15),
                    reversedAt = reader.IsDBNull(16) ? (DateTime?)null : DateTime.SpecifyKind(reader.GetDateTime(16), DateTimeKind.Utc),
                    invoices = lines.GetValueOrDefault(paymentId) ?? [],
                };
            }
        }

        return payments;
    }

    /// <summary>إعادة إرسال ما لم يصل المركز، بالترتيب. يتوقف عند أول خطأ ويحفظه.</summary>
    public async Task<object> RetryCentralAsync(CancellationToken cancellationToken)
    {
        var (sent, remaining, error) = await PublishAsync(cancellationToken);
        return new { sent, remaining, error };
    }

    // ------------------------------------------------------------------
    // الإرسال إلى المركز
    // ------------------------------------------------------------------

    internal async Task TryPublishAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PublishAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is SqlException or PurchaseException or InvalidOperationException or JsonException)
        {
            // يُعاد لاحقاً: من الاستعراض أو زر «إعادة الإرسال».
        }
    }

    private async Task<(int Sent, int Remaining, string? Error)> PublishAsync(CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        var pending = new List<(Guid Id, string Kind, string Payload)>();
        await using (var command = new SqlCommand(
            "SELECT TOP (200) OutboxID, Kind, Payload FROM dbo.PurchaseCentralOutbox WHERE SentAt IS NULL ORDER BY Sequence;",
            local))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) pending.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        }

        if (pending.Count == 0) return (0, 0, null);

        SqlConnection? central = null;
        var sent = 0;
        try
        {
            central = await counting.OpenCentralAsync(cancellationToken);
            if (central is null)
            {
                await MarkFailedAsync(local, pending[0].Id, "المركز غير متاح.", cancellationToken);
                return (0, pending.Count, "المركز غير متاح.");
            }

            if (!await LedgerExistsAsync(central, cancellationToken))
            {
                await MarkFailedAsync(local, pending[0].Id, CentralNotUpdated, cancellationToken);
                return (0, pending.Count, CentralNotUpdated);
            }

            foreach (var row in pending)
            {
                var payload = JsonSerializer.Deserialize<OutboxPayload>(row.Payload, Json)
                    ?? throw new InvalidOperationException("Purchase outbox payload is empty.");
                try
                {
                    await SendAsync(central, row.Id, row.Kind, payload, cancellationToken);
                }
                catch (SqlException exception)
                {
                    await MarkFailedAsync(local, row.Id, Limit(exception.Message, 1000), cancellationToken);
                    return (sent, pending.Count - sent, "تعذر الإرسال إلى المركز. سيُعاد لاحقاً.");
                }

                await using var mark = new SqlCommand(
                    "UPDATE dbo.PurchaseCentralOutbox SET SentAt = SYSUTCDATETIME(), Attempts = Attempts + 1, LastError = NULL WHERE OutboxID = @id;",
                    local);
                Id(mark, "@id", row.Id);
                await mark.ExecuteNonQueryAsync(cancellationToken);
                sent++;
            }

            return (sent, 0, null);
        }
        finally
        {
            if (central is not null) await central.DisposeAsync();
        }
    }

    /// <summary>
    /// قيد واحد في معاملة واحدة على المركز: سطر الدفتر، ثم التكلفة في كل فروع المنشأة، ثم ItemCosts في SyncChangeLog
    /// لتسحبها الفروع (CentralChangeApply.ApplyItemCostAsync). EntryID = OutboxID، فإعادة الإرسال لا تكرر شيئاً.
    /// </summary>
    private static async Task SendAsync(SqlConnection central, Guid entryId, string kind, OutboxPayload payload, CancellationToken cancellationToken)
    {
        // القيد كله في ذهاب واحد إلى المركز (كان ذهاباً لكل تكلفة صنف ووحدة): معاملة داخل الدفعة، وأي خطأ يعيدها كلها.
        await using var command = new SqlCommand(
            """
            SET XACT_ABORT ON;
            SET NOCOUNT ON;
            BEGIN TRANSACTION;
            IF EXISTS (SELECT 1 FROM dbo.SupplierLedger WITH (UPDLOCK, HOLDLOCK) WHERE EntryID = @id)
            BEGIN
                COMMIT TRANSACTION;
                RETURN;
            END;

            IF @hasOwnRow = 1
                INSERT INTO dbo.SupplierLedger
                    (EntryID, BusinessID, BranchID, SupplierName, SupplierKey, EntryType, Amount, InvoiceID, InvoiceNumber,
                     SupplierInvoiceNumber, PaymentMethod, EntryDate, CreatedByName)
                VALUES (@id, @business, @branch, @supplier, @key, @type, @amount, @invoice, @number,
                        @supplierInvoice, @payment, @date, @by);

            -- مرتجع للتاجر: قيد لكل فاتورة أصلية على تلك الفاتورة نفسها، يسمّي فاتورة المرتجع.
            IF @returnsJson IS NOT NULL
                EXEC sp_executesql
                    N'INSERT INTO dbo.SupplierLedger
                          (EntryID, BusinessID, BranchID, SupplierName, SupplierKey, EntryType, Amount, InvoiceID, InvoiceNumber,
                           SupplierInvoiceNumber, PaymentMethod, EntryDate, CreatedByName, ReturnInvoiceID, ReturnInvoiceNumber)
                      SELECT row.entry, @business, @branch, @supplier, @key, @returnType, row.amount, row.source, row.number,
                             row.supplierInvoice, @payment, @date, @by, @invoice, @number
                      FROM OPENJSON(@returnsJson) WITH (
                          entry uniqueidentifier ''$.entry'',
                          amount decimal(19, 4) ''$.amount'',
                          source uniqueidentifier ''$.source'',
                          number int ''$.number'',
                          supplierInvoice nvarchar(100) ''$.supplierInvoice'') AS row;',
                    N'@business uniqueidentifier, @branch uniqueidentifier, @supplier nvarchar(200), @key nvarchar(200), @returnType nvarchar(20),
                      @payment nvarchar(20), @date date, @by nvarchar(200), @invoice uniqueidentifier, @number int, @returnsJson nvarchar(max)',
                    @business = @business, @branch = @branch, @supplier = @supplier, @key = @key, @returnType = @returnType,
                    @payment = @payment, @date = @date, @by = @by, @invoice = @invoice, @number = @number, @returnsJson = @returnsJson;

            DECLARE @costs TABLE (Seq int NOT NULL PRIMARY KEY, ItemID uniqueidentifier NOT NULL, UnitCost decimal(19, 4) NOT NULL, Payload nvarchar(max) NOT NULL);
            INSERT INTO @costs (Seq, ItemID, UnitCost, Payload)
            SELECT seq, item, cost, payload
            FROM OPENJSON(@costsJson) WITH (seq int '$.seq', item uniqueidentifier '$.item', cost decimal(19, 4) '$.cost', payload nvarchar(max) '$.payload');

            UPDATE inventory SET UnitCost = cost.UnitCost, UpdatedAt = SYSUTCDATETIME()
            FROM dbo.ItemBranchInventory AS inventory
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = inventory.BranchID
            INNER JOIN @costs AS cost ON cost.ItemID = inventory.ItemID
            WHERE branch.BusinessID = @business;

            IF OBJECT_ID(N'dbo.BranchStockBalances', N'U') IS NOT NULL
                UPDATE balance SET UnitCost = cost.UnitCost, UpdatedAt = SYSUTCDATETIME()
                FROM dbo.BranchStockBalances AS balance
                INNER JOIN dbo.Branches AS branch ON branch.BranchID = balance.BranchID
                INNER JOIN @costs AS cost ON cost.ItemID = balance.ItemID
                WHERE branch.BusinessID = @business;

            IF OBJECT_ID(N'dbo.SyncChangeLog', N'U') IS NOT NULL
                INSERT INTO dbo.SyncChangeLog (EntityType, EntityId, Operation, Payload, ChangedByUserID)
                SELECT N'ItemCosts', ItemID, N'Upsert', Payload, NULL FROM @costs ORDER BY Seq;

            COMMIT TRANSACTION;
            """,
            central);
        var rows = PurchaseReturnLedger.Rows(entryId, kind == "Approve", payload.Amount, payload.Returns);
        Id(command, "@id", rows.AnchorId);
        Id(command, "@business", payload.BusinessId);
        Id(command, "@branch", payload.BranchId);
        Text(command, "@supplier", payload.SupplierName, 200);
        Text(command, "@key", payload.SupplierKey, 200);
        Text(command, "@type", kind == "Approve" ? "Invoice" : "InvoiceReversal", 20);
        Text(command, "@returnType", kind == "Approve" ? "Return" : "ReturnReversal", 20);
        Money(command, "@amount", rows.OwnAmount);
        command.Parameters.Add("@hasOwnRow", SqlDbType.Bit).Value = rows.HasOwnRow;
        command.Parameters.Add("@returnsJson", SqlDbType.NVarChar, -1).Value = rows.Returns.Count == 0
            ? DBNull.Value
            : JsonSerializer.Serialize(rows.Returns.Select(row => new
            {
                entry = row.EntryId,
                amount = row.Amount,
                source = row.SourceInvoiceId,
                number = row.SourceInvoiceNumber,
                supplierInvoice = Limit(row.SourceSupplierInvoiceNumber, 100),
            }), Json);
        Id(command, "@invoice", payload.InvoiceId);
        command.Parameters.Add("@number", SqlDbType.Int).Value = payload.InvoiceNumber;
        Text(command, "@supplierInvoice", payload.SupplierInvoiceNumber, 100);
        Text(command, "@payment", payload.PaymentMethod, 20);
        command.Parameters.Add("@date", SqlDbType.Date).Value = payload.EntryDate.ToDateTime(TimeOnly.MinValue);
        Text(command, "@by", payload.CreatedByName, 200);
        // صنف واحد = تكلفة واحدة: آخر قيمة له هي التي كانت تبقى عند التحديث سطراً سطراً.
        var costs = payload.Costs
            .Select((change, index) => (change, index))
            .GroupBy(pair => pair.change.ItemId)
            .Select(group => group.Last())
            .OrderBy(pair => pair.index)
            .Select((pair, seq) => new
            {
                seq = seq + 1,
                item = pair.change.ItemId,
                cost = pair.change.UnitCost,
                payload = CentralChangeApply.Serialize(new { unitCost = pair.change.UnitCost }),
            });
        command.Parameters.Add("@costsJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(costs, Json);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MarkFailedAsync(SqlConnection local, Guid outboxId, string error, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE dbo.PurchaseCentralOutbox SET Attempts = Attempts + 1, LastError = @error WHERE OutboxID = @id;",
            local);
        Id(command, "@id", outboxId);
        Text(command, "@error", error, 1000);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// الحاسوب التابع بلا قاعدة (قرار المالك 12 ديسمبر): الكمية تُثبَّت على رصيد المركز فوراً بالفارق،
    /// وحاسوب الفرع الرئيسي يأخذها في أول مزامنة (طلب تصحيح)، كما في البيع من الحاسوب التابع.
    /// </summary>
    private static async Task PostFollowerStockAsync(
        StockPostingSession session,
        PosDeviceContext actor,
        CentralFollowerRoute follower,
        InvoiceHeader header,
        Guid ownerItemId,
        Guid requestId,
        string sourceType,
        decimal delta,
        CancellationToken cancellationToken,
        bool reversal = false)
    {
        await CentralStock.RequireReadyAsync(session.Connection, session.Transaction, cancellationToken);
        var (counted, expected) = XtraPOS.Api.Sales.FollowerSaleStock.CorrectionFor(delta);
        var reason = reversal
            ? $"إلغاء تثبيت فاتورة شراء {header.DisplayNumber} من النقطة التابعة {follower.PosNumber}"
            : delta < 0
                ? $"مرتجع للتاجر في فاتورة شراء {header.DisplayNumber} من النقطة التابعة {follower.PosNumber}"
                : $"فاتورة شراء {header.DisplayNumber} من النقطة التابعة {follower.PosNumber}";
        await CentralStock.PostCorrectionAsync(
            session.Connection,
            session.Transaction,
            new CentralStock.CorrectionInput(
                actor.BranchId,
                ownerItemId,
                requestId,
                sourceType,
                header.InvoiceId,
                counted,
                expected,
                reason,
                actor.UserId,
                actor.DisplayName),
            cancellationToken);
    }

    private static async Task EnqueueAsync(
        StockPostingSession session,
        InvoiceHeader header,
        string kind,
        decimal amount,
        string? by,
        List<CostChange> costs,
        CancellationToken cancellationToken,
        List<PurchaseReturnCredit>? returns = null)
    {
        var payload = new OutboxPayload(
            header.InvoiceId,
            header.DisplayNumber,
            header.BusinessId,
            header.BranchId,
            header.SupplierName,
            header.SupplierKey,
            header.SupplierInvoiceNumber,
            header.PaymentMethod,
            header.InvoiceDate,
            amount,
            by,
            costs,
            returns is { Count: > 0 } ? returns : null);
        await using var command = new SqlCommand(
            "INSERT INTO dbo.PurchaseCentralOutbox (OutboxID, InvoiceID, Kind, Payload) VALUES (NEWID(), @invoice, @kind, @payload);",
            session.Connection,
            session.Transaction);
        Id(command, "@invoice", header.InvoiceId);
        Text(command, "@kind", kind, 20);
        command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(payload, Json);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>تكلفة المالك ولكل وحدة تعود إليه (الكرتونة = تكلفة المالك × عدد الوحدات)، لتُنشر على كل الفروع.</summary>
    private static List<CostChange> CostChanges(IReadOnlyDictionary<Guid, decimal> ownerCosts, IReadOnlyList<StockUnitLink> links)
    {
        var changes = new List<CostChange>();
        if (ownerCosts.Count == 0) return changes;
        var candidates = new HashSet<Guid>(ownerCosts.Keys);
        foreach (var link in links)
        {
            candidates.Add(link.ItemId);
            candidates.Add(link.InternalUnitItemId);
        }

        foreach (var itemId in candidates)
        {
            StockOwnerResolution resolution;
            try
            {
                resolution = StockOwnership.Resolve(itemId, links);
            }
            catch (StockOwnershipException)
            {
                continue;
            }

            if (ownerCosts.TryGetValue(resolution.StockOwnerItemId, out var cost))
            {
                changes.Add(new CostChange(itemId, PurchaseRules.Round4(cost * resolution.BaseQuantityFactor)));
            }
        }

        // المالك أولاً ثم وحداته، بترتيب ثابت.
        return changes
            .OrderBy(change => ownerCosts.ContainsKey(change.ItemId) ? 0 : 1)
            .ThenBy(change => change.ItemId)
            .ToList();
    }

    // ------------------------------------------------------------------
    // القراءة
    // ------------------------------------------------------------------

    /// <summary>معلومات الأصناف في رد الفاتورة: من المركز (فتح الفاتورة)، من قاعدة هذا الجهاز، أو بلا (الحفظ التلقائي).</summary>
    private enum ItemDetail
    {
        Central,
        Local,
        None,
    }

    private async Task<object> DetailAsync(
        SqlConnection connection,
        PosDeviceContext actor,
        Guid invoiceId,
        CancellationToken cancellationToken,
        ItemDetail items = ItemDetail.Central,
        SqlConnection? returnsConnection = null,
        bool otherDevice = false)
    {
        var header = await ReadHeaderAsync(connection, null, actor, invoiceId, lockRow: false, cancellationToken)
            ?? throw new PurchaseException(NotFound, StatusCodes.Status404NotFound);
        var lines = await ReadLinesAsync(connection, null, invoiceId, cancellationToken);
        Dictionary<Guid, object> info;
        if (items == ItemDetail.None)
        {
            info = [];
        }
        else if (items == ItemDetail.Local)
        {
            info = await ItemInfoAsync(connection, null, actor, lines.Select(line => line.ItemId).Distinct().ToList(), cancellationToken, invoiceId);
        }
        else
        {
            await using var central = await TryOpenCentralAsync(cancellationToken);
            info = await ItemInfoAsync(connection, central, actor, lines.Select(line => line.ItemId).Distinct().ToList(), cancellationToken, invoiceId);
        }

        string? createdBy = null, approvedBy = null, unapprovedBy = null;
        DateTime? createdAt = null, approvedAt = null, unapprovedAt = null;
        int centralPending = 0;
        string? centralError = null;
        await using (var command = new SqlCommand(
            """
            SELECT CreatedByName, CreatedAt, ApprovedByName, ApprovedAt, UnapprovedByName, UnapprovedAt,
                   (SELECT COUNT(*) FROM dbo.PurchaseCentralOutbox WHERE InvoiceID = @id AND SentAt IS NULL),
                   (SELECT TOP (1) LastError FROM dbo.PurchaseCentralOutbox WHERE InvoiceID = @id AND SentAt IS NULL ORDER BY Sequence)
            FROM dbo.PurchaseInvoices WHERE InvoiceID = @id;
            """,
            connection))
        {
            Id(command, "@id", invoiceId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                createdBy = NullableString(reader, 0);
                createdAt = Utc(reader.GetDateTime(1));
                approvedBy = NullableString(reader, 2);
                approvedAt = reader.IsDBNull(3) ? null : Utc(reader.GetDateTime(3));
                unapprovedBy = NullableString(reader, 4);
                unapprovedAt = reader.IsDBNull(5) ? null : Utc(reader.GetDateTime(5));
                centralPending = reader.GetInt32(6);
                centralError = NullableString(reader, 7);
            }
        }

        // «التكلفة قبل» لفاتورة ثُبّتت قبل حفظها في السطر: تُحسب كما كانت لحظة التثبيت (للعرض فقط، لا تُكتب).
        var computedPrevious = new Dictionary<Guid, PurchasePreviousCost.Previous>();
        if (header.Status == PurchaseStatuses.Approved && !header.Legacy && lines.Any(line => line.PreviousCost is null && line.Quantity > 0))
        {
            var unitLinks = await ReadLinksAsync(connection, null, cancellationToken);
            var missingItems = lines.Where(line => line.PreviousCost is null && line.Quantity > 0).Select(line => line.ItemId).Distinct().ToList();
            computedPrevious = await TryPreviousCostsAsync(connection, null, actor, unitLinks, missingItems, invoiceId, header.ApprovedAt ?? approvedAt, cancellationToken);
        }

        // المرتجع: روابط أسطره السالبة بفواتيرها. الفاتورة الأصلية: المرتجعات المربوطة بها وكمية كل صنف أُرجعت منها.
        // روابط المرتجعات في قاعدة هذا الجهاز دائماً، حتى للفاتورة المستوردة المقروءة من المركز.
        var linkSource = returnsConnection ?? connection;
        var ownLinks = await ReadReturnLinksAsync(connection, null, invoiceId, cancellationToken);
        var returnsOf = await ReturnsOfSourceAsync(linkSource, invoiceId, cancellationToken);
        var returnedByItem = new Dictionary<Guid, decimal>();
        if (returnsOf.Count > 0)
        {
            var unitLinks = await ReadLinksAsync(linkSource, null, cancellationToken);
            var returnedOwner = await ReturnedOwnerQuantitiesAsync(linkSource, null, [invoiceId], null, unitLinks, lockRows: false, cancellationToken);
            foreach (var line in lines.Where(line => line.Quantity > 0))
            {
                var owner = line.OwnerItemId ?? TryResolve(line.ItemId, unitLinks)?.StockOwnerItemId;
                var factor = TryResolve(line.ItemId, unitLinks)?.BaseQuantityFactor ?? 1m;
                if (owner is Guid found && returnedOwner.TryGetValue((invoiceId, found), out var quantity) && factor > 0)
                {
                    returnedByItem[line.ItemId] = PurchaseRules.Round4(quantity / factor);
                    returnedOwner.Remove((invoiceId, found));
                }
            }
        }

        return new
        {
            invoiceId = header.InvoiceId,
            invoiceNumber = header.DisplayNumber,
            localNumber = header.InvoiceNumber,
            returns = returnsOf,
            supplierName = header.SupplierName,
            supplierInvoiceNumber = header.SupplierInvoiceNumber,
            paymentMethod = header.PaymentMethod,
            invoiceDate = header.InvoiceDate,
            notes = header.Notes,
            status = header.Status,
            totalCost = header.TotalCost,
            approvalRound = header.ApprovalRound,
            createdByName = createdBy,
            createdAt,
            approvedByName = approvedBy,
            approvedAt,
            unapprovedByName = unapprovedBy,
            unapprovedAt,
            centralPending,
            centralError,
            legacy = header.Legacy,
            otherDevice,
            lines = lines.Select(line => new
            {
                lineId = line.LineId,
                lineNo = line.LineNumber,
                itemId = line.ItemId,
                itemNumber = line.ItemNumber,
                itemName = line.ItemName,
                quantity = line.Quantity,
                unitCost = line.UnitCost,
                lineTotal = line.LineTotal,
                costBefore = line.CostBefore,
                costAfter = line.CostAfter,
                // «التكلفة قبل ← بعد» بوحدة السطر: آخر تكلفة شراء قبل الفاتورة، وتكلفة الشركة بعدها (تكلفة الحبة × عدد الحبات في الوحدة).
                previousCost = line.PreviousCost ?? (line.Quantity > 0 ? computedPrevious.GetValueOrDefault(line.ItemId)?.Cost : null)
                    ?? (header.Legacy ? line.CostBefore : null),
                costAfterLine = line.CostAfter is decimal after && line.OwnerQuantity is decimal ownerQuantity && line.Quantity != 0
                    ? PurchaseRules.Round4(after * ownerQuantity / line.Quantity)
                    : line.CostAfter,
                companyQuantityBefore = line.CompanyQuantityBefore,
                ownerQuantity = line.OwnerQuantity,
                item = info.GetValueOrDefault(line.ItemId),
                returnedQuantity = returnedByItem.GetValueOrDefault(line.ItemId),
                returnLinks = line.Quantity < 0
                    ? ownLinks.Where(link => link.ItemId == line.ItemId).Select(link => new
                    {
                        sourceInvoiceId = link.SourceInvoiceId,
                        sourceInvoiceNumber = link.SourceInvoiceNumber,
                        sourceSupplierInvoiceNumber = link.SourceSupplierInvoiceNumber,
                        sourceInvoiceDate = link.SourceInvoiceDate,
                        quantity = link.Quantity,
                        unitCost = link.UnitCost,
                        amount = link.Amount,
                    }).ToList()
                    : null,
            }).ToList(),
        };
    }

    /// <summary>
    /// معلومات الصنف الحية من جدول الأصناف في المركز (ومن قاعدة الجهاز إن كان المركز غير متاح):
    /// الوحدة الداخلية، التكلفة، كمية هذا الفرع وكمية الشركة، سعر البيع الأساسي. وآخر تكلفة شراء من فواتير هذا الجهاز.
    /// </summary>
    private static async Task<Dictionary<Guid, object>> ItemInfoAsync(
        SqlConnection local,
        SqlConnection? central,
        PosDeviceContext actor,
        IReadOnlyList<Guid> itemIds,
        CancellationToken cancellationToken,
        Guid? excludeInvoice = null)
    {
        var result = new Dictionary<Guid, object>();
        if (itemIds.Count == 0) return result;
        var source = central ?? local;
        var list = string.Join(",", itemIds.Select(id => id.ToString("D")));
        var links = new List<StockUnitLink>();
        var rows = new List<(Guid Id, string Number, string Name, decimal? Cost, decimal? Price)>();
        // وحدات الأصناف والأصناف المطلوبة في ذهاب واحد (المركز بعيد).
        await using (var command = new SqlCommand(
            LinksSql + """

            SELECT item.ItemID, item.ItemNumber, item.ItemName,
                   inventory.UnitCost,
                   (SELECT TOP (1) price.Price FROM dbo.ItemPrices AS price
                    INNER JOIN dbo.PriceTypes AS type ON type.PriceTypeID = price.PriceTypeID
                    WHERE price.ItemID = item.ItemID AND price.IsActive = 1 AND type.PriceCode = N'Price0'
                      AND (price.BranchID IS NULL OR price.BranchID = @branch)
                    ORDER BY CASE WHEN price.BranchID = @branch THEN 0 ELSE 1 END)
            FROM dbo.Items AS item
            LEFT JOIN dbo.ItemBranchInventory AS inventory ON inventory.ItemID = item.ItemID AND inventory.BranchID = @branch
            WHERE item.ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
            """,
            source))
        {
            Id(command, "@branch", actor.BranchId);
            command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = list;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                    reader.IsDBNull(4) ? null : reader.GetDecimal(4)));
            }
        }

        // آخر تكلفة: آخر شراء مثبّت لهذا الصنف بأي من وحداته (محوّلة لوحدته)، وإلا تكلفة بطاقة الصنف.
        var last = await TryPreviousCostsAsync(local, central, actor, links, itemIds, excludeInvoice, null, cancellationToken);

        var resolutions = new Dictionary<Guid, StockOwnerResolution?>();
        foreach (var row in rows)
        {
            try
            {
                resolutions[row.Id] = StockOwnership.Resolve(row.Id, links);
            }
            catch (StockOwnershipException)
            {
                resolutions[row.Id] = null;
            }
        }

        var owners = resolutions.Values.Where(value => value is not null).Select(value => value!.StockOwnerItemId).Distinct().ToList();
        var balances = new Dictionary<Guid, (decimal? Quantity, decimal? Cost, decimal? Company, string Number, string Name)>();
        if (owners.Count > 0)
        {
            // على المركز: كمية الفرع من BranchStockSnapshots (مرجع الكميات) وكمية الشركة مجموع الأرصدة الموجبة.
            await using var balance = new SqlCommand(
                central is not null
                    ? """
                      SELECT owner.ItemID,
                             ISNULL((SELECT CASE WHEN snapshot.IsQuantityInitialized = 1 THEN snapshot.OnHandQuantity END
                              FROM dbo.BranchStockSnapshots AS snapshot WHERE snapshot.ItemID = owner.ItemID AND snapshot.BranchID = @branch), 0),
                             COALESCE(stock.UnitCost,
                                      (SELECT TOP (1) other.UnitCost FROM dbo.BranchStockBalances AS other
                                       INNER JOIN dbo.Branches AS branch ON branch.BranchID = other.BranchID
                                       WHERE other.ItemID = owner.ItemID AND branch.BusinessID = @business AND other.UnitCost > 0
                                       ORDER BY other.UpdatedAt DESC)),
                             (SELECT SUM(CASE WHEN snapshot.OnHandQuantity > 0 THEN snapshot.OnHandQuantity ELSE 0 END)
                              FROM dbo.BranchStockSnapshots AS snapshot
                              INNER JOIN dbo.Branches AS branch ON branch.BranchID = snapshot.BranchID
                              WHERE snapshot.ItemID = owner.ItemID AND branch.BusinessID = @business AND snapshot.IsQuantityInitialized = 1),
                             owner.ItemNumber, owner.ItemName
                      FROM dbo.Items AS owner
                      LEFT JOIN dbo.BranchStockBalances AS stock ON stock.ItemID = owner.ItemID AND stock.BranchID = @branch
                      WHERE owner.ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
                      """
                    : """
                      SELECT owner.ItemID, ISNULL(CASE WHEN stock.IsQuantityInitialized = 1 THEN stock.OnHandQuantity END, 0), stock.UnitCost,
                             CAST(NULL AS decimal(18, 4)), owner.ItemNumber, owner.ItemName
                      FROM dbo.Items AS owner
                      LEFT JOIN dbo.BranchStockBalances AS stock ON stock.ItemID = owner.ItemID AND stock.BranchID = @branch
                      WHERE owner.ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
                      """,
                source);
            Id(balance, "@branch", actor.BranchId);
            Id(balance, "@business", actor.BusinessId);
            balance.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", owners.Select(id => id.ToString("D")));
            await using var reader = await balance.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                balances[reader.GetGuid(0)] = (
                    reader.IsDBNull(1) ? null : reader.GetDecimal(1),
                    reader.IsDBNull(2) ? null : reader.GetDecimal(2),
                    reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                    reader.GetString(4),
                    reader.GetString(5));
            }
        }

        foreach (var row in rows)
        {
            var resolution = resolutions[row.Id];
            var factor = resolution?.BaseQuantityFactor ?? 1m;
            (decimal? Quantity, decimal? Cost, decimal? Company, string Number, string Name) owner =
                resolution is not null && balances.TryGetValue(resolution.StockOwnerItemId, out var found)
                    ? found
                    : (null, null, null, row.Number, row.Name);
            var currentCost = row.Cost ?? (owner.Cost is decimal ownerCost ? PurchaseRules.Round4(ownerCost * factor) : null);
            var hasLast = last.TryGetValue(row.Id, out var previous);
            result[row.Id] = new
            {
                itemId = row.Id,
                itemNumber = row.Number,
                itemName = row.Name,
                valid = resolution is not null,
                ownerItemId = resolution?.StockOwnerItemId,
                ownerItemNumber = owner.Number,
                ownerItemName = owner.Name,
                unitsPerItem = factor,
                currentCost,
                onHand = owner.Quantity is decimal quantity && factor > 0 ? PurchaseRules.Round4(quantity / factor) : (decimal?)null,
                ownerOnHand = owner.Quantity,
                companyOnHand = owner.Company is decimal company && factor > 0 ? PurchaseRules.Round4(company / factor) : (decimal?)null,
                salePrice = row.Price,
                lastCost = hasLast ? previous!.Cost : (decimal?)null,
                lastSupplier = hasLast ? previous!.Supplier : null,
                lastDate = hasLast && previous!.Date is DateTime lastDate ? DateOnly.FromDateTime(lastDate) : (DateOnly?)null,
                lastFromItemCard = hasLast && previous!.FromItemCard,
                fromCentral = central is not null,
            };
        }

        return result;
    }

    private static async Task<InvoiceHeader?> ReadHeaderAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        PosDeviceContext actor,
        Guid invoiceId,
        bool lockRow,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            SELECT InvoiceID, InvoiceNumber, BusinessID, BranchID, SupplierName, SupplierKey, SupplierInvoiceNumber, PaymentMethod,
                   InvoiceDate, Notes, Status, TotalCost, ApprovalRound, ApprovedAt, DocumentNumber
            FROM dbo.PurchaseInvoices {(lockRow ? "WITH (UPDLOCK, ROWLOCK)" : "")}
            WHERE InvoiceID = @id AND BusinessID = @business;
            """,
            connection,
            transaction);
        Id(command, "@id", invoiceId);
        Id(command, "@business", actor.BusinessId);
        InvoiceHeader header;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            header = ReadHeaderRow(reader);
        }

        return header with { Legacy = await IsLegacyAsync(connection, transaction, invoiceId, cancellationToken) };
    }

    private static InvoiceHeader ReadHeaderRow(SqlDataReader reader) =>
        new InvoiceHeader(
            reader.GetGuid(0),
            reader.GetInt32(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.GetString(4),
            reader.GetString(5),
            NullableString(reader, 6),
            reader.GetString(7),
            DateOnly.FromDateTime(reader.GetDateTime(8)),
            NullableString(reader, 9),
            reader.GetString(10),
            reader.GetDecimal(11),
            reader.GetInt32(12),
            reader.IsDBNull(13) ? null : reader.GetDateTime(13),
            reader.IsDBNull(14) ? null : reader.GetInt32(14));

    /// <summary>
    /// فاتورة مستوردة من النظام القديم (swstore): تُعرض وتدخل في الرصيد والبحث، ولم تُرحِّل مخزوناً ولا تكلفة،
    /// فلا يُلغى تثبيتها ولا تُحذف. العمود موجود في المركز فقط (ترحيل 070)، وقاعدة الفرع بدونه لا تحوي فواتير مستوردة.
    /// </summary>
    private static async Task<bool> IsLegacyAsync(SqlConnection connection, SqlTransaction? transaction, Guid invoiceId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF COL_LENGTH(N'dbo.PurchaseInvoices', N'LegacySource') IS NULL
                SELECT CAST(0 AS bit);
            ELSE
                EXEC sp_executesql N'SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.PurchaseInvoices WHERE InvoiceID = @id AND LegacySource IS NOT NULL) THEN 1 ELSE 0 END AS bit);',
                    N'@id uniqueidentifier', @id = @id;
            """,
            connection,
            transaction);
        Id(command, "@id", invoiceId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<List<InvoiceLine>> ReadLinesAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        var lines = new List<InvoiceLine>();
        await using var command = new SqlCommand(
            """
            SELECT LineID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, UnitCost, LineTotal,
                   OwnerItemID, OwnerQuantity, OwnerUnitCost, CostBefore, CostAfter, CompanyQuantityBefore, PreviousCost
            FROM dbo.PurchaseInvoiceLines WHERE InvoiceID = @id ORDER BY LineNumber;
            """,
            connection,
            transaction);
        Id(command, "@id", invoiceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new InvoiceLine(
                reader.GetGuid(0),
                reader.GetInt32(1),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                reader.GetDecimal(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetDecimal(9),
                reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                reader.IsDBNull(14) ? null : reader.GetDecimal(14)));
        }

        return lines;
    }

    private static async Task<Dictionary<Guid, (string Number, string Name)>> ReadItemsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        IReadOnlyList<Guid> itemIds,
        CancellationToken cancellationToken)
    {
        var items = new Dictionary<Guid, (string Number, string Name)>();
        if (itemIds.Count == 0) return items;
        await using var command = new SqlCommand(
            """
            SELECT ItemID, ItemNumber, ItemName FROM dbo.Items
            WHERE IsActive = 1 AND ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
            """,
            connection,
            transaction);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", itemIds.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2));
        return items;
    }

    private const string LinksSql =
        "SELECT ItemID, InternalUnitItemID, UnitsPerPackage FROM dbo.ItemUnits WHERE IsActive = 1 AND InternalUnitItemID IS NOT NULL AND UnitsPerPackage > 0;";

    /// <summary>الأصناف المطلوبة ووحدات كل الأصناف في ذهاب واحد (للحفظ من المركز).</summary>
    private static async Task<(Dictionary<Guid, (string Number, string Name)> Items, IReadOnlyList<StockUnitLink> Links)> ReadItemsAndLinksAsync(
        SqlConnection connection,
        IReadOnlyList<Guid> itemIds,
        CancellationToken cancellationToken)
    {
        var items = new Dictionary<Guid, (string Number, string Name)>();
        var links = new List<StockUnitLink>();
        await using var command = new SqlCommand(
            """
            SELECT ItemID, ItemNumber, ItemName FROM dbo.Items
            WHERE IsActive = 1 AND ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));

            """ + LinksSql,
            connection);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", itemIds.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
        return (items, links);
    }

    private static async Task<IReadOnlyList<StockUnitLink>> ReadLinksAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var links = new List<StockUnitLink>();
        await using var command = new SqlCommand(LinksSql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
        return links;
    }

    private static StockOwnerResolution Resolve(Guid itemId, IReadOnlyList<StockUnitLink> links, string itemNumber)
    {
        try
        {
            return StockOwnership.Resolve(itemId, links);
        }
        catch (StockOwnershipException)
        {
            throw new PurchaseException($"سلسلة وحدات الصنف {itemNumber} غير صالحة. صحّح وحداته أولاً.", StatusCodes.Status409Conflict);
        }
    }

    private static async Task<string?> ExistingSupplierSpellingAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PosDeviceContext actor,
        string key,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT TOP (1) SupplierName FROM dbo.PurchaseInvoices WHERE BusinessID = @business AND SupplierKey = @key AND SupplierKey <> N'' ORDER BY CreatedAt;",
            connection,
            transaction);
        Id(command, "@business", actor.BusinessId);
        Text(command, "@key", key, 200);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<Dictionary<Guid, decimal?>> LocalOwnerCostsAsync(
        StockPostingSession session,
        Guid branchId,
        IReadOnlyList<Guid> owners,
        CancellationToken cancellationToken)
    {
        var costs = new Dictionary<Guid, decimal?>();
        await using var command = new SqlCommand(
            """
            SELECT ItemID, UnitCost FROM dbo.BranchStockBalances WITH (UPDLOCK, HOLDLOCK)
            WHERE BranchID = @branch AND ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
            """,
            session.Connection,
            session.Transaction);
        Id(command, "@branch", branchId);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", owners.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) costs[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetDecimal(1);
        return costs;
    }

    /// <summary>أصناف ثُبّتت لها فاتورة أخرى على هذا الجهاز بعد هذه: التكلفة تغيّرت بعدها فلا تُستعاد كما كانت.</summary>
    private static async Task<HashSet<Guid>> LaterApprovalsAsync(
        StockPostingSession session,
        Guid invoiceId,
        DateTime? approvedAt,
        IReadOnlyList<Guid> owners,
        CancellationToken cancellationToken)
    {
        var later = new HashSet<Guid>();
        if (approvedAt is null) return later;
        await using var command = new SqlCommand(
            """
            SELECT DISTINCT line.OwnerItemID
            FROM dbo.PurchaseInvoiceLines AS line
            INNER JOIN dbo.PurchaseInvoices AS invoice ON invoice.InvoiceID = line.InvoiceID
            WHERE invoice.Status = N'Approved' AND invoice.InvoiceID <> @id AND invoice.ApprovedAt >= @at
              AND line.OwnerItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
            """,
            session.Connection,
            session.Transaction);
        Id(command, "@id", invoiceId);
        command.Parameters.Add("@at", SqlDbType.DateTime2).Value = approvedAt.Value;
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", owners.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) later.Add(reader.GetGuid(0));
        return later;
    }

    private const string CompanyQuantitiesSql =
        """
        SELECT snapshot.ItemID, SUM(CASE WHEN snapshot.OnHandQuantity > 0 THEN snapshot.OnHandQuantity ELSE 0 END)
        FROM dbo.BranchStockSnapshots AS snapshot
        INNER JOIN dbo.Branches AS branch ON branch.BranchID = snapshot.BranchID
        WHERE branch.BusinessID = @business AND snapshot.IsQuantityInitialized = 1
          AND snapshot.ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','))
        GROUP BY snapshot.ItemID;
        """;

    /// <summary>
    /// في ذهاب واحد إلى المركز: كمية الشركة لكل مالك (مجموع الأرصدة الموجبة المعروفة في كل فروع المنشأة)،
    /// والتكلفة الحالية من المركز عندما لا يعرفها هذا الفرع (آخر تكلفة مسجلة للمالك في أي فرع).
    /// </summary>
    private static async Task<(Dictionary<Guid, decimal> Quantities, Dictionary<Guid, decimal> Costs)> CompanyQuantitiesAndCostsAsync(
        SqlConnection central,
        Guid businessId,
        IReadOnlyList<Guid> owners,
        CancellationToken cancellationToken)
    {
        var quantities = new Dictionary<Guid, decimal>();
        var costs = new Dictionary<Guid, decimal>();
        await using var command = new SqlCommand(
            CompanyQuantitiesSql +
            """

            SELECT ItemID, UnitCost FROM (
                SELECT balance.ItemID, balance.UnitCost,
                       ROW_NUMBER() OVER (PARTITION BY balance.ItemID ORDER BY balance.UpdatedAt DESC) AS Position
                FROM dbo.BranchStockBalances AS balance
                INNER JOIN dbo.Branches AS branch ON branch.BranchID = balance.BranchID
                WHERE branch.BusinessID = @business AND balance.UnitCost > 0
                  AND balance.ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','))) AS ranked
            WHERE Position = 1;

            -- تكلفة الشركة كما كتبها آخر تثبيت في ItemBranchInventory لكل الفروع، حين لا يعرفها BranchStockBalances
            -- (صنف لم يُرحَّل رصيده إلى المركز بعد، كفواتير النقطة التابعة للمركز).
            SELECT ItemID, UnitCost FROM (
                SELECT inventory.ItemID, inventory.UnitCost,
                       ROW_NUMBER() OVER (PARTITION BY inventory.ItemID ORDER BY inventory.UpdatedAt DESC) AS Position
                FROM dbo.ItemBranchInventory AS inventory
                INNER JOIN dbo.Branches AS branch ON branch.BranchID = inventory.BranchID
                WHERE branch.BusinessID = @business AND inventory.UnitCost > 0
                  AND inventory.ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','))) AS ranked
            WHERE Position = 1;
            """,
            central);
        Id(command, "@business", businessId);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", owners.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) quantities[reader.GetGuid(0)] = reader.IsDBNull(1) ? 0m : reader.GetDecimal(1);
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) costs[reader.GetGuid(0)] = reader.GetDecimal(1);
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) costs.TryAdd(reader.GetGuid(0), reader.GetDecimal(1));
        return (quantities, costs);
    }

    /// <summary>
    /// في ذهاب واحد: هل خُصِّص لهذه الفاتورة جزء من دفعة نشطة؟ (يعمل قبل ترحيل المركز 051 أيضاً: بلا الجدول لا توجد دفعات)،
    /// وكمية الشركة لكل مالك.
    /// </summary>
    private static async Task<(bool Paid, Dictionary<Guid, decimal> Quantities)> PaymentsAndCompanyQuantitiesAsync(
        SqlConnection central,
        Guid invoiceId,
        Guid businessId,
        IReadOnlyList<Guid> owners,
        CancellationToken cancellationToken)
    {
        var quantities = new Dictionary<Guid, decimal>();
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.SupplierPaymentAllocations', N'U') IS NULL
                SELECT 0;
            ELSE
                SELECT COUNT(*) FROM dbo.SupplierPaymentAllocations AS alloc
                INNER JOIN dbo.SupplierPayments AS pay ON pay.PaymentID = alloc.PaymentID
                WHERE alloc.InvoiceID = @invoice AND pay.Status = N'Active';

            """ + CompanyQuantitiesSql,
            central);
        Id(command, "@invoice", invoiceId);
        Id(command, "@business", businessId);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", owners.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var paid = await reader.ReadAsync(cancellationToken) && Convert.ToInt32(reader.GetValue(0)) > 0;
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) quantities[reader.GetGuid(0)] = reader.IsDBNull(1) ? 0m : reader.GetDecimal(1);
        return (paid, quantities);
    }

    /// <summary>«التكلفة قبل» لكل صنف (آخر تكلفة شراء بوحدته، وإلا بطاقة الصنف). قراءة للعرض فقط: إن فشلت لا تمنع التثبيت ولا فتح الفاتورة.</summary>
    private static async Task<Dictionary<Guid, PurchasePreviousCost.Previous>> TryPreviousCostsAsync(
        SqlConnection purchases,
        SqlConnection? cards,
        PosDeviceContext actor,
        IReadOnlyList<StockUnitLink> links,
        IReadOnlyCollection<Guid> itemIds,
        Guid? excludeInvoice,
        DateTime? before,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PurchasePreviousCost.ReadAsync(purchases, null, cards, actor.BusinessId, actor.BranchId, links, itemIds, excludeInvoice, before, cancellationToken);
        }
        catch (SqlException)
        {
            return [];
        }
    }

    // ------------------------------------------------------------------
    // الاتصالات والمساعدات
    // ------------------------------------------------------------------

    private async Task<SqlConnection> OpenLocalAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (!await TableReadyAsync(connection, "dbo.PurchaseCentralOutbox", cancellationToken))
            {
                throw new PurchaseException("قاعدة هذا الجهاز لم تُحدَّث بعد لفواتير الشراء (الترحيل 060).", StatusCodes.Status503ServiceUnavailable);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<SqlConnection> OpenCentralAsync(CancellationToken cancellationToken)
    {
        var central = await counting.OpenCentralAsync(cancellationToken)
            ?? throw new PurchaseException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        try
        {
            if (!await CentralStock.IsReadyAsync(central, null, cancellationToken))
            {
                throw new PurchaseException(CentralStock.NotReady, StatusCodes.Status503ServiceUnavailable);
            }

            if (!await LedgerExistsAsync(central, cancellationToken))
            {
                throw new PurchaseException(CentralNotUpdated, StatusCodes.Status503ServiceUnavailable);
            }

            return central;
        }
        catch
        {
            await central.DisposeAsync();
            throw;
        }
    }

    /// <summary>للقراءة فقط: المركز إن كان متاحاً، وإلا null فتُقرأ قاعدة هذا الجهاز.</summary>
    private async Task<SqlConnection?> TryOpenCentralAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await counting.OpenCentralAsync(cancellationToken);
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static Task<bool> LedgerExistsAsync(SqlConnection central, CancellationToken cancellationToken) =>
        TableReadyAsync(central, "dbo.SupplierLedger", cancellationToken);

    private static string? Limit(string? value, int length) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= length ? value : value[..length];

    private static string? NullableString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static void Id(SqlCommand command, string name, Guid value) =>
        command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = value;

    private static void Text(SqlCommand command, string name, string? value, int size) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;

    private static void Money(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 19;
        parameter.Scale = 4;
        parameter.Value = value;
    }

    private static void NullableMoney(SqlCommand command, string name, decimal? value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 19;
        parameter.Scale = 4;
        parameter.Value = (object?)value ?? DBNull.Value;
    }

    private static void Quantity(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 18;
        parameter.Scale = 4;
        parameter.Value = value;
    }
}
