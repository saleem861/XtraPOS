using System.Collections.Concurrent;
using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Inventory;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// نسخة المركز من فواتير الشراء المثبّتة في جهاز مستقل (حاسوب المخزن). المركز كان يصله قيد التاجر بلا أصناف الفاتورة،
/// فلا تظهر تكلفة أحدث التوريدات على الموبايل ولا على الأجهزة التابعة. النسخة للقراءة في «تكلفة صنف» فقط.
/// المطابقة كاملة كل مرة: الناقص والمعدَّل يُرسل، وما أُلغي تثبيته أو حُذف يُزال، لفواتير هذه القاعدة وحدها.
/// </summary>
public static class PurchaseMirror
{
    public const string InvoicesTable = "dbo.BranchPurchaseInvoices";
    public const string LinesTable = "dbo.BranchPurchaseInvoiceLines";

    /// <summary>ما يُرسل وما يُزال حتى تطابق نسخة المركز فواتير الجهاز المثبّتة.</summary>
    public static (List<Guid> Send, List<Guid> Remove) Plan(IReadOnlyDictionary<Guid, DateTime> local, IReadOnlyDictionary<Guid, DateTime> central) =>
        (local.Where(pair => !central.TryGetValue(pair.Key, out var sent) || sent != pair.Value).Select(pair => pair.Key).ToList(),
         central.Keys.Where(id => !local.ContainsKey(id)).ToList());

    /// <summary>هوية القاعدة نفسها: جهازان في فرع واحد لكل منهما قاعدته لا يمحو أحدهما فواتير الآخر.</summary>
    public static async Task<Guid> SourceKeyAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT service_broker_guid FROM sys.databases WHERE database_id = DB_ID();", local);
        return (Guid)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>الفواتير المثبّتة في قاعدة الجهاز، أو null إن لم تكن قاعدة فرع مستقل (بلا جداول شراء، أو هي المركز نفسه).</summary>
    public static async Task<Dictionary<Guid, DateTime>?> LocalAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        await using (var check = new SqlCommand(
            $"SELECT CASE WHEN OBJECT_ID(N'dbo.PurchaseInvoices', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.PurchaseInvoices', N'DocumentNumber') IS NOT NULL AND OBJECT_ID(N'{InvoicesTable}', N'U') IS NULL AND OBJECT_ID(N'dbo.SupplierLedger', N'U') IS NULL THEN 1 ELSE 0 END;",
            local))
        {
            if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) != 1) return null;
        }

        await using var command = new SqlCommand("SELECT InvoiceID, UpdatedAt FROM dbo.PurchaseInvoices WHERE Status = N'Approved';", local);
        return await ReadAsync(command, cancellationToken);
    }

    /// <summary>يجعل نسخة المركز مطابقة. null: المركز لم يُحدَّث بعد (الترحيل 109).</summary>
    public static async Task<(int Sent, int Removed)?> SyncAsync(SqlConnection local, SqlConnection central, IReadOnlyDictionary<Guid, DateTime> approved, CancellationToken cancellationToken)
    {
        await using (var check = new SqlCommand($"SELECT OBJECT_ID(N'{LinesTable}', N'U');", central))
        {
            if (await check.ExecuteScalarAsync(cancellationToken) is null or DBNull) return null;
        }

        var source = await SourceKeyAsync(local, cancellationToken);
        Dictionary<Guid, DateTime> stored;
        await using (var command = new SqlCommand($"SELECT InvoiceID, SourceUpdatedAt FROM {InvoicesTable} WHERE SourceKey = @source;", central))
        {
            command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = source;
            stored = await ReadAsync(command, cancellationToken);
        }

        var (send, remove) = Plan(approved, stored);
        foreach (var id in remove)
        {
            await using var command = new SqlCommand($"DELETE FROM {InvoicesTable} WHERE InvoiceID = @id AND SourceKey = @source;", central);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = source;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var sent = 0;
        foreach (var id in send)
        {
            if (await InvoiceJsonAsync(local, id, cancellationToken) is not { } json) continue;
            await SendAsync(central, id, source, json, cancellationToken);
            sent++;
        }

        return (sent, remove.Count);
    }

    /// <summary>الفاتورة وأسطرها في قراءة واحدة، أو null إن أُلغي تثبيتها في هذه الأثناء.</summary>
    private static async Task<string?> InvoiceJsonAsync(SqlConnection local, Guid invoiceId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT (
                SELECT invoice.BusinessID, invoice.BranchID, COALESCE(invoice.DocumentNumber, invoice.InvoiceNumber) AS InvoiceNumber,
                       invoice.SupplierName, invoice.SupplierInvoiceNumber, invoice.PaymentMethod, invoice.InvoiceDate, invoice.Notes, invoice.TotalCost,
                       invoice.CreatedByName, invoice.CreatedAt, invoice.ApprovedByName, invoice.ApprovedAt, invoice.UpdatedAt,
                       (SELECT line.LineID, line.LineNumber, line.ItemID, line.ItemNumber, line.ItemName, line.Quantity, line.UnitCost, line.LineTotal
                        FROM dbo.PurchaseInvoiceLines AS line WHERE line.InvoiceID = invoice.InvoiceID
                        ORDER BY line.LineNumber FOR JSON PATH) AS Lines
                FROM dbo.PurchaseInvoices AS invoice
                WHERE invoice.InvoiceID = @id AND invoice.Status = N'Approved'
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
            """,
            local);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = invoiceId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task SendAsync(SqlConnection central, Guid invoiceId, Guid source, string json, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            SET XACT_ABORT ON;
            SET NOCOUNT ON;
            BEGIN TRANSACTION;
            DELETE FROM {InvoicesTable} WHERE InvoiceID = @id;
            INSERT INTO {InvoicesTable}
                (InvoiceID, SourceKey, SourceUpdatedAt, BusinessID, BranchID, InvoiceNumber, SupplierName, SupplierInvoiceNumber, PaymentMethod,
                 InvoiceDate, Notes, TotalCost, CreatedByName, CreatedAt, ApprovedByName, ApprovedAt)
            SELECT @id, @source, UpdatedAt, BusinessID, BranchID, InvoiceNumber, SupplierName, SupplierInvoiceNumber, PaymentMethod,
                   InvoiceDate, Notes, TotalCost, CreatedByName, CreatedAt, ApprovedByName, ApprovedAt
            FROM OPENJSON(@json) WITH (
                UpdatedAt datetime2(0), BusinessID uniqueidentifier, BranchID uniqueidentifier, InvoiceNumber int,
                SupplierName nvarchar(200), SupplierInvoiceNumber nvarchar(100), PaymentMethod nvarchar(20), InvoiceDate date, Notes nvarchar(1000),
                TotalCost decimal(19, 4), CreatedByName nvarchar(200), CreatedAt datetime2(0), ApprovedByName nvarchar(200), ApprovedAt datetime2(0));
            INSERT INTO {LinesTable} (LineID, InvoiceID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, UnitCost, LineTotal)
            SELECT LineID, @id, LineNumber, ItemID, ItemNumber, ItemName, Quantity, UnitCost, LineTotal
            FROM OPENJSON(@json, '$.Lines') WITH (
                LineID uniqueidentifier, LineNumber int, ItemID uniqueidentifier, ItemNumber nvarchar(100), ItemName nvarchar(500),
                Quantity decimal(18, 4), UnitCost decimal(19, 4), LineTotal decimal(19, 4));
            COMMIT TRANSACTION;
            """,
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = invoiceId;
        command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = source;
        command.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = json;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Dictionary<Guid, DateTime>> ReadAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new Dictionary<Guid, DateTime>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows[reader.GetGuid(0)] = reader.GetDateTime(1);
        return rows;
    }
}

/// <summary>
/// يرسل نسخة فواتير الشراء إلى المركز من كل قاعدة فرع على هذا الجهاز. المركز لا يُسأل إلا عند أول تشغيل
/// أو حين تتغير الفواتير المثبّتة محلياً، والفشل يُعاد في الدورة التالية.
/// </summary>
public sealed class PurchaseMirrorWorker(IServiceProvider services, ILogger<PurchaseMirrorWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromSeconds(90);
    private readonly ConcurrentDictionary<string, string> done = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(20);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken);
                delay = await RunOnceAsync(stoppingToken) ? Idle : AfterFailure;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Purchase invoices were not copied to central; it will retry.");
                delay = AfterFailure;
            }
        }
    }

    private async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var databases = new List<string?> { null };
        databases.AddRange(scope.ServiceProvider.GetRequiredService<DeviceDatabaseDirectory>().Databases());
        var healthy = true;
        foreach (var database in databases.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            BranchDatabaseOverride.Set(database);
            try
            {
                var branchConnection = scope.ServiceProvider.GetRequiredService<SqlConnectionFactory>().TryCreateBranchConnectionString();
                if (branchConnection is null) continue;
                await using var local = new SqlConnection(branchConnection);
                await local.OpenAsync(cancellationToken);
                if (await PurchaseMirror.LocalAsync(local, cancellationToken) is not { } approved) continue;

                var key = $"{local.DataSource}|{local.Database}";
                var state = string.Join(';', approved.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key:N}{pair.Value.Ticks}"));
                if (done.TryGetValue(key, out var last) && last == state) continue;

                await using var central = await scope.ServiceProvider.GetRequiredService<InventoryCountService>().OpenCentralAsync(cancellationToken);
                if (central is null || await PurchaseMirror.SyncAsync(local, central, approved, cancellationToken) is not { } result)
                {
                    healthy = false;
                    continue;
                }

                done[key] = state;
                if (result.Sent + result.Removed > 0)
                {
                    logger.LogInformation("Purchase invoices on central: copied {Sent}, removed {Removed}.", result.Sent, result.Removed);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                healthy = false;
                logger.LogWarning(exception, "Purchase invoices were not copied to central; it will retry.");
            }
            finally
            {
                BranchDatabaseOverride.Set(null);
            }
        }

        return healthy;
    }
}
