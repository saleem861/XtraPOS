using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// فواتير الشراء المدخلة على جهاز مستقل آخر، مقروءة من نسختها في المركز (PurchaseMirror) لتظهر في «استعراض الفواتير»
/// على الموبايل والأجهزة التابعة. للعرض فقط: صاحبتها قاعدة الجهاز الذي أدخلها.
/// </summary>
public sealed partial class PurchaseService
{
    /// <summary>الجهاز التابع يرى كل الفروع كما يرى فواتير المركز، والجهاز المستقل يرى فرعه وحده وبلا نسخة فواتيره هو.</summary>
    private async Task<List<(DateOnly Date, DateTime CreatedAt, ListRow Row)>> ReadMirroredListAsync(
        SqlConnection central, PosDeviceContext actor, ListFilter filter, CancellationToken cancellationToken)
    {
        var rows = new List<(DateOnly, DateTime, ListRow)>();
        if (filter.Status == PurchaseStatuses.Draft || !await TableReadyAsync(central, PurchaseMirror.LinesTable, cancellationToken)) return rows;
        Guid? own = null;
        if (CentralFollowerRoute.Current is null)
        {
            await using var local = await OpenLocalAsync(cancellationToken);
            own = await PurchaseMirror.SourceKeyAsync(local, cancellationToken);
        }

        int? number = int.TryParse(ArabicSearchNormalizer.NormalizeDigits(filter.Text), out var parsed) ? parsed : null;
        await using var command = new SqlCommand(
            $"""
            SELECT invoice.InvoiceID, invoice.InvoiceNumber, invoice.SupplierName, invoice.SupplierInvoiceNumber, invoice.PaymentMethod,
                   invoice.InvoiceDate, invoice.TotalCost, invoice.CreatedByName, invoice.CreatedAt, invoice.ApprovedByName, invoice.ApprovedAt, invoice.Notes,
                   (SELECT COUNT(*) FROM {PurchaseMirror.LinesTable} AS line WHERE line.InvoiceID = invoice.InvoiceID),
                   (SELECT COUNT(*) FROM {PurchaseMirror.LinesTable} AS line WHERE line.InvoiceID = invoice.InvoiceID AND line.Quantity < 0)
            FROM {PurchaseMirror.InvoicesTable} AS invoice
            WHERE invoice.BusinessID = @business
              AND (@own IS NULL OR (invoice.SourceKey <> @own AND invoice.BranchID = @branch))
              AND (@from IS NULL OR invoice.InvoiceDate >= @from)
              AND (@to IS NULL OR invoice.InvoiceDate <= @to)
              AND (@text = N'' OR invoice.InvoiceNumber = @number OR invoice.SupplierInvoiceNumber = @text
                   OR EXISTS (SELECT 1 FROM {PurchaseMirror.LinesTable} AS line WHERE line.InvoiceID = invoice.InvoiceID AND line.ItemNumber = @text))
            ORDER BY invoice.InvoiceDate DESC, invoice.CreatedAt DESC;
            """,
            central);
        Id(command, "@business", actor.BusinessId);
        Id(command, "@branch", actor.BranchId);
        command.Parameters.Add("@own", SqlDbType.UniqueIdentifier).Value = (object?)own ?? DBNull.Value;
        command.Parameters.Add("@from", SqlDbType.Date).Value = (object?)filter.From?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value;
        command.Parameters.Add("@to", SqlDbType.Date).Value = (object?)filter.To?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value;
        Text(command, "@text", filter.Text, 100);
        command.Parameters.Add("@number", SqlDbType.Int).Value = (object?)number ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (rows.Count < 300 && await reader.ReadAsync(cancellationToken))
        {
            var supplier = reader.GetString(2);
            if (filter.SupplierKey.Length > 0 && !PurchaseRules.SupplierKey(supplier).Contains(filter.SupplierKey, StringComparison.OrdinalIgnoreCase)) continue;
            var date = DateOnly.FromDateTime(reader.GetDateTime(5));
            var created = Utc(reader.GetDateTime(8));
            rows.Add((date, created, new ListRow
            {
                InvoiceId = reader.GetGuid(0),
                InvoiceNumber = reader.GetInt32(1),
                SupplierName = supplier,
                SupplierInvoiceNumber = NullableString(reader, 3),
                PaymentMethod = reader.GetString(4),
                InvoiceDate = date,
                Status = PurchaseStatuses.Approved,
                TotalCost = reader.GetDecimal(6),
                CreatedByName = NullableString(reader, 7),
                CreatedAt = created,
                ApprovedByName = NullableString(reader, 9),
                ApprovedAt = reader.IsDBNull(10) ? null : Utc(reader.GetDateTime(10)),
                Notes = NullableString(reader, 11),
                LineCount = reader.GetInt32(12),
                ReturnLines = reader.GetInt32(13),
                OtherDevice = true,
            }));
        }

        return rows;
    }

    /// <summary>نفس شكل DetailAsync لفاتورة من نسخة جهاز آخر، أو null إن لم توجد.</summary>
    private async Task<object?> MirroredDetailAsync(
        SqlConnection local, SqlConnection central, PosDeviceContext actor, Guid invoiceId, CancellationToken cancellationToken)
    {
        if (!await TableReadyAsync(central, PurchaseMirror.LinesTable, cancellationToken)) return null;
        var lines = new List<(Guid Id, int Number, Guid Item, string ItemNumber, string ItemName, decimal Quantity, decimal Cost, decimal Total)>();
        await using (var command = new SqlCommand(
            $"SELECT LineID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, UnitCost, LineTotal FROM {PurchaseMirror.LinesTable} WHERE InvoiceID = @id ORDER BY LineNumber;", central))
        {
            Id(command, "@id", invoiceId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4), reader.GetDecimal(5), reader.GetDecimal(6), reader.GetDecimal(7)));
            }
        }

        var info = await ItemInfoAsync(local, central, actor, lines.Select(line => line.Item).Distinct().ToList(), cancellationToken, invoiceId);
        await using var header = new SqlCommand(
            $"""
            SELECT InvoiceNumber, SupplierName, SupplierInvoiceNumber, PaymentMethod, InvoiceDate, Notes, TotalCost, CreatedByName, CreatedAt, ApprovedByName, ApprovedAt
            FROM {PurchaseMirror.InvoicesTable} WHERE InvoiceID = @id AND BusinessID = @business;
            """,
            central);
        Id(header, "@id", invoiceId);
        Id(header, "@business", actor.BusinessId);
        await using var row = await header.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken)) return null;
        return new
        {
            invoiceId,
            invoiceNumber = row.GetInt32(0),
            localNumber = row.GetInt32(0),
            returns = Array.Empty<object>(),
            supplierName = row.GetString(1),
            supplierInvoiceNumber = NullableString(row, 2),
            paymentMethod = row.GetString(3),
            invoiceDate = DateOnly.FromDateTime(row.GetDateTime(4)),
            notes = NullableString(row, 5),
            status = PurchaseStatuses.Approved,
            totalCost = row.GetDecimal(6),
            approvalRound = 1,
            createdByName = NullableString(row, 7),
            createdAt = Utc(row.GetDateTime(8)),
            approvedByName = NullableString(row, 9),
            approvedAt = row.IsDBNull(10) ? (DateTime?)null : Utc(row.GetDateTime(10)),
            unapprovedByName = (string?)null,
            unapprovedAt = (DateTime?)null,
            centralPending = 0,
            centralError = (string?)null,
            legacy = false,
            otherDevice = true,
            lines = lines.Select(line => new
            {
                lineId = line.Id,
                lineNo = line.Number,
                itemId = line.Item,
                itemNumber = line.ItemNumber,
                itemName = line.ItemName,
                quantity = line.Quantity,
                unitCost = line.Cost,
                lineTotal = line.Total,
                costBefore = (decimal?)null,
                costAfter = (decimal?)null,
                previousCost = (decimal?)null,
                costAfterLine = (decimal?)null,
                companyQuantityBefore = (decimal?)null,
                ownerQuantity = (decimal?)null,
                item = info.GetValueOrDefault(line.Item),
                returnedQuantity = 0m,
                returnLinks = (object?)null,
            }).ToList(),
        };
    }
}
