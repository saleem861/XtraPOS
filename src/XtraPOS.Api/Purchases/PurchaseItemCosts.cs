using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// «الأصناف ← تكلفة صنف»: كل فواتير الشراء المثبّتة التي ورد فيها الصنف، الأحدث أولاً، مع التاجر والكمية والتكلفة. قراءة فقط.
/// المصادر: فواتير المركز (ومنها المستوردة من النظام القديم)، ونسخة فواتير الأجهزة المستقلة فيه (PurchaseMirror)،
/// وعلى الجهاز المستقل فواتير قاعدته نفسها.
/// </summary>
public sealed partial class PurchaseService
{
    private const int MaxCostRows = 2000;
    private const int MaxCostItems = 60;

    private sealed record CostTables(string Invoices, string Lines, string Number, string Approved, string Legacy);

    private static readonly CostTables OwnInvoices = new(
        "dbo.PurchaseInvoices", "dbo.PurchaseInvoiceLines", "COALESCE(invoice.DocumentNumber, invoice.InvoiceNumber)", "invoice.Status = N'Approved'", "CAST(0 AS bit)");

    private static readonly CostTables OwnInvoicesWithLegacy = OwnInvoices with
    {
        Legacy = "CAST(CASE WHEN invoice.LegacySource IS NULL THEN 0 ELSE 1 END AS bit)",
    };

    private static readonly CostTables MirroredInvoices = new(
        PurchaseMirror.InvoicesTable, PurchaseMirror.LinesTable, "invoice.InvoiceNumber", "(@source IS NULL OR invoice.SourceKey <> @source)", "CAST(0 AS bit)");

    private sealed class CostRow
    {
        public Guid LineId { get; init; }
        public Guid InvoiceId { get; init; }
        public int InvoiceNumber { get; init; }
        public string? SupplierInvoiceNumber { get; init; }
        public string SupplierName { get; init; } = "";
        public DateOnly InvoiceDate { get; init; }
        public DateTime CreatedAt { get; init; }
        public string PaymentMethod { get; init; } = "";
        public string? UserName { get; init; }
        public string? BranchName { get; init; }
        public bool Legacy { get; init; }
        /// <summary>اشتُري بوحدة أخرى من نفس الصنف (علبة أو كرتونة)، والكمية والتكلفة محوّلتان إلى وحدة الصنف المطلوب.</summary>
        public bool OtherUnit { get; init; }
        public string BoughtItemNumber { get; init; } = "";
        public string BoughtItemName { get; init; } = "";
        public decimal BoughtQuantity { get; init; }
        public decimal BoughtUnitCost { get; init; }
        public decimal Quantity { get; init; }
        public decimal UnitCost { get; init; }
        public decimal LineTotal { get; init; }
    }

    /// <summary>الأصناف المطابقة للرقم أو الاسم. «مطابقة»: الرقم المكتوب نفسه لا الأرقام الشبيهة.</summary>
    public async Task<object> ItemCostSearchAsync(string? text, bool exact, CancellationToken cancellationToken)
    {
        var search = PurchaseItemCostRules.Parse(text, exact);
        if (search.IsEmpty) return new { items = Array.Empty<object>() };
        await using var local = await OpenLocalAsync(cancellationToken);
        await using var central = await TryOpenCentralAsync(cancellationToken);
        var source = central ?? local;

        SqlCommand Command(string sql)
        {
            var command = new SqlCommand(sql, source);
            command.Parameters.Add("@max", SqlDbType.Int).Value = MaxCostItems;
            Text(command, "@text", search.Text, 100);
            Text(command, "@number", search.Number, 100);
            command.Parameters.Add("@numberOnly", SqlDbType.Bit).Value = search.NumberOnly;
            Text(command, "@numberLike", search.NumberLike, 400);
            command.Parameters.Add("@words", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(search.Words);
            return command;
        }

        var items = new List<object>();
        await using (var command = Command(
            """
            SELECT TOP (@max) item.ItemID, item.ItemNumber, item.ItemName, item.IsActive
            FROM dbo.Items AS item
            WHERE item.ItemNumber IN (@text, @number)
               OR (@numberOnly = 0
                   AND (item.ItemNumber LIKE @numberLike ESCAPE N'\'
                        OR (@words <> N'[]' AND NOT EXISTS (
                            SELECT 1 FROM OPENJSON(@words) AS word
                            WHERE ISNULL(item.ItemNameSearchLoose, N'') NOT LIKE N'%' + word.value COLLATE DATABASE_DEFAULT + N'%' ESCAPE N'\'))))
            ORDER BY CASE WHEN item.ItemNumber IN (@text, @number) THEN 0 ELSE 1 END, item.IsActive DESC, LEN(item.ItemNumber), item.ItemName;
            """))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new { itemId = (Guid?)reader.GetGuid(0), itemNumber = reader.GetString(1), itemName = reader.GetString(2), isActive = reader.GetBoolean(3) });
            }
        }

        // أصناف النظام القديم التي لم تدخل جدول الأصناف: فواتيرها موجودة بلا معرّف صنف.
        if (items.Count < MaxCostItems)
        {
            await using var command = Command(
                """
                SELECT TOP (@max) line.ItemNumber, MAX(line.ItemName)
                FROM dbo.PurchaseInvoiceLines AS line
                WHERE line.ItemID = '00000000-0000-0000-0000-000000000000' AND line.ItemNumber <> N''
                  AND NOT EXISTS (SELECT 1 FROM dbo.Items AS item WHERE item.ItemNumber = line.ItemNumber)
                  AND (line.ItemNumber IN (@text, @number)
                       OR (@numberOnly = 0
                           AND (line.ItemNumber LIKE @numberLike ESCAPE N'\'
                                OR (@words <> N'[]' AND NOT EXISTS (
                                    SELECT 1 FROM OPENJSON(@words) AS word
                                    WHERE line.ItemName NOT LIKE N'%' + word.value COLLATE DATABASE_DEFAULT + N'%' ESCAPE N'\')))))
                GROUP BY line.ItemNumber
                ORDER BY LEN(line.ItemNumber), line.ItemNumber;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (items.Count < MaxCostItems && await reader.ReadAsync(cancellationToken))
            {
                items.Add(new { itemId = (Guid?)null, itemNumber = reader.GetString(0), itemName = reader.GetString(1), isActive = false });
            }
        }

        return new { items };
    }

    /// <summary>توريدات صنف واحد، بمعرّفه أو برقمه إن لم يكن في جدول الأصناف. الكمية والتكلفة بوحدة هذا الصنف.</summary>
    public async Task<object> ItemCostsAsync(PosDeviceContext actor, Guid? itemId, string? number, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await using var central = await TryOpenCentralAsync(cancellationToken);
        var source = central ?? local;
        var itemNumber = (number ?? "").Trim();
        var itemName = "";
        var itemFactor = 1m;
        object? card = null;
        var family = new List<PurchasePreviousCost.FamilyMember>();
        if (itemId is Guid id && id != Guid.Empty)
        {
            await using (var command = new SqlCommand("SELECT ItemNumber, ItemName FROM dbo.Items WHERE ItemID = @id;", source))
            {
                Id(command, "@id", id);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) throw new PurchaseException("الصنف غير موجود.", StatusCodes.Status404NotFound);
                itemNumber = reader.GetString(0);
                itemName = reader.GetString(1);
            }

            family = PurchasePreviousCost.Family([id], await ReadLinksAsync(source, null, cancellationToken));
            if (family.FirstOrDefault(member => member.Item == id) is { } self) itemFactor = self.Factor;
            else family = [new PurchasePreviousCost.FamilyMember(id, id, 1m)];
            card = (await ItemInfoAsync(local, central, actor, [id], cancellationToken)).GetValueOrDefault(id);
        }
        else if (itemNumber.Length == 0)
        {
            throw new PurchaseException("اختر الصنف.");
        }

        var rows = new Dictionary<Guid, CostRow>();
        async Task AddAsync(SqlConnection connection, CostTables tables, Guid? exclude)
        {
            foreach (var row in await ReadCostRowsAsync(connection, tables, exclude, actor.BusinessId, itemId, itemNumber, itemFactor, family, cancellationToken))
            {
                rows.TryAdd(row.LineId, row);
            }
        }

        // الجهاز التابع: قاعدته هي المركز نفسه، فلا تُقرأ مرتين.
        var follower = CentralFollowerRoute.Current is not null;
        var centralRead = follower || central is not null;
        if (!follower) await AddAsync(local, await OwnTablesAsync(local, cancellationToken), null);
        try
        {
            if ((follower ? local : central) is { } reachable)
            {
                await AddAsync(reachable, await OwnTablesAsync(reachable, cancellationToken), null);
                if (await TableReadyAsync(reachable, PurchaseMirror.LinesTable, cancellationToken))
                {
                    // فواتير هذا الجهاز قُرئت من قاعدته: نسختها في المركز قد تتأخر عنها لحظات.
                    await AddAsync(reachable, MirroredInvoices, follower ? null : await PurchaseMirror.SourceKeyAsync(local, cancellationToken));
                }
            }
        }
        catch (SqlException) when (!follower)
        {
            centralRead = false;
        }

        var sorted = rows.Values
            .OrderByDescending(row => row.InvoiceDate)
            .ThenByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.InvoiceNumber)
            .ThenBy(row => row.LineId)
            .ToList();
        if (itemName.Length == 0) itemName = sorted.FirstOrDefault()?.BoughtItemName ?? "";
        return new
        {
            itemId,
            itemNumber,
            itemName,
            item = card,
            centralAvailable = centralRead,
            truncated = sorted.Count > MaxCostRows,
            rows = sorted.Take(MaxCostRows),
        };
    }

    /// <summary>«عرض الفاتورة» من سطر التكلفة: الفاتورة للقراءة من حيث وُجدت، ومنها فواتير الأجهزة المستقلة.</summary>
    public async Task<object> ItemCostInvoiceAsync(PosDeviceContext actor, Guid invoiceId, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        if (await ReadCostInvoiceAsync(local, await OwnTablesAsync(local, cancellationToken), actor.BusinessId, invoiceId, cancellationToken) is { } own) return own;
        await using var central = await TryOpenCentralAsync(cancellationToken);
        if (central is not null)
        {
            if (await ReadCostInvoiceAsync(central, await OwnTablesAsync(central, cancellationToken), actor.BusinessId, invoiceId, cancellationToken) is { } stored) return stored;
            if (await TableReadyAsync(central, PurchaseMirror.LinesTable, cancellationToken)
                && await ReadCostInvoiceAsync(central, MirroredInvoices, actor.BusinessId, invoiceId, cancellationToken) is { } mirrored) return mirrored;
        }

        throw new PurchaseException(central is null ? "المركز غير متاح الآن. أعد المحاولة." : NotFound, central is null ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound);
    }

    private static async Task<CostTables> OwnTablesAsync(SqlConnection connection, CancellationToken cancellationToken) =>
        await LegacyColumnAsync(connection, cancellationToken) ? OwnInvoicesWithLegacy : OwnInvoices;

    private static async Task<List<CostRow>> ReadCostRowsAsync(
        SqlConnection connection,
        CostTables tables,
        Guid? excludeSource,
        Guid businessId,
        Guid? itemId,
        string itemNumber,
        decimal itemFactor,
        IReadOnlyList<PurchasePreviousCost.FamilyMember> family,
        CancellationToken cancellationToken)
    {
        var rows = new List<CostRow>();
        await using var command = new SqlCommand(
            $"""
            SELECT TOP (@max) line.LineID, line.ItemID, line.ItemNumber, line.ItemName, line.Quantity, line.UnitCost, line.LineTotal,
                   invoice.InvoiceID, {tables.Number}, invoice.SupplierInvoiceNumber, invoice.SupplierName, invoice.InvoiceDate, invoice.CreatedAt,
                   invoice.PaymentMethod, COALESCE(invoice.ApprovedByName, invoice.CreatedByName), branch.BranchName, {tables.Legacy},
                   family.factor
            FROM {tables.Lines} AS line
            INNER JOIN {tables.Invoices} AS invoice ON invoice.InvoiceID = line.InvoiceID
            LEFT JOIN OPENJSON(@family) WITH (item uniqueidentifier '$.item', factor decimal(19, 6) '$.factor') AS family ON family.item = line.ItemID
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = invoice.BranchID
            WHERE invoice.BusinessID = @business AND {tables.Approved}
              AND (family.item IS NOT NULL
                   OR (line.ItemID = '00000000-0000-0000-0000-000000000000' AND line.ItemNumber = @number))
            ORDER BY invoice.InvoiceDate DESC, invoice.CreatedAt DESC, line.LineNumber;
            """,
            connection);
        command.Parameters.Add("@max", SqlDbType.Int).Value = MaxCostRows + 1;
        Id(command, "@business", businessId);
        command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = (object?)excludeSource ?? DBNull.Value;
        Text(command, "@number", itemNumber, 100);
        command.Parameters.Add("@family", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(family.Select(member => new { item = member.Item, factor = member.Factor }));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var bought = reader.GetGuid(1);
            var quantity = reader.GetDecimal(4);
            var unitCost = reader.GetDecimal(5);
            var converted = PurchaseItemCostRules.InItemUnit(quantity, unitCost, reader.IsDBNull(17) ? itemFactor : reader.GetDecimal(17), itemFactor);
            rows.Add(new CostRow
            {
                LineId = reader.GetGuid(0),
                BoughtItemNumber = reader.GetString(2),
                BoughtItemName = reader.GetString(3),
                BoughtQuantity = quantity,
                BoughtUnitCost = unitCost,
                Quantity = converted.Quantity,
                UnitCost = converted.UnitCost,
                LineTotal = reader.GetDecimal(6),
                OtherUnit = bought != Guid.Empty && bought != itemId,
                InvoiceId = reader.GetGuid(7),
                InvoiceNumber = reader.GetInt32(8),
                SupplierInvoiceNumber = NullableString(reader, 9),
                SupplierName = reader.GetString(10),
                InvoiceDate = DateOnly.FromDateTime(reader.GetDateTime(11)),
                CreatedAt = Utc(reader.GetDateTime(12)),
                PaymentMethod = reader.GetString(13),
                UserName = NullableString(reader, 14),
                BranchName = NullableString(reader, 15),
                Legacy = reader.GetBoolean(16),
            });
        }

        return rows;
    }

    private static async Task<object?> ReadCostInvoiceAsync(SqlConnection connection, CostTables tables, Guid businessId, Guid invoiceId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            SELECT {tables.Number}, invoice.SupplierName, invoice.SupplierInvoiceNumber, invoice.PaymentMethod, invoice.InvoiceDate, invoice.CreatedAt,
                   COALESCE(invoice.ApprovedByName, invoice.CreatedByName), invoice.TotalCost, invoice.Notes, branch.BranchName, {tables.Legacy}
            FROM {tables.Invoices} AS invoice
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = invoice.BranchID
            WHERE invoice.InvoiceID = @id AND invoice.BusinessID = @business AND {tables.Approved};

            SELECT line.LineID, line.ItemID, line.ItemNumber, line.ItemName, line.Quantity, line.UnitCost, line.LineTotal
            FROM {tables.Lines} AS line
            WHERE line.InvoiceID = @id
            ORDER BY line.LineNumber;
            """,
            connection);
        Id(command, "@id", invoiceId);
        Id(command, "@business", businessId);
        command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var number = reader.GetInt32(0);
        var supplier = reader.GetString(1);
        var supplierNumber = NullableString(reader, 2);
        var payment = reader.GetString(3);
        var date = DateOnly.FromDateTime(reader.GetDateTime(4));
        var created = Utc(reader.GetDateTime(5));
        var user = NullableString(reader, 6);
        var total = reader.GetDecimal(7);
        var notes = NullableString(reader, 8);
        var branch = NullableString(reader, 9);
        var legacy = reader.GetBoolean(10);
        await reader.NextResultAsync(cancellationToken);
        var lines = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new
            {
                lineId = reader.GetGuid(0),
                itemId = reader.GetGuid(1),
                itemNumber = reader.GetString(2),
                itemName = reader.GetString(3),
                quantity = reader.GetDecimal(4),
                unitCost = reader.GetDecimal(5),
                lineTotal = reader.GetDecimal(6),
            });
        }

        return new
        {
            invoiceId,
            invoiceNumber = number,
            supplierName = supplier,
            supplierInvoiceNumber = supplierNumber,
            paymentMethod = payment,
            invoiceDate = date,
            createdAt = created,
            userName = user,
            totalCost = total,
            notes,
            branchName = branch,
            legacy,
            lines,
        };
    }
}
