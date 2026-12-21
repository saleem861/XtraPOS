using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Data;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Transfers;

/// <summary>
/// تحويل البضاعة بين الفروع (قرارات المالك 9 ديسمبر 2026). المستند على المركز (مرجع الكميات):
/// - التثبيت والاستلام وإلغاء التثبيت في معاملة واحدة على المركز: يتغيّر رصيد المركز فوراً، وتُكتب لكل فرع
///   حركة بانتظار التطبيق (StockTransferPostings) يطبّقها الفرع بنفسه في أول مزامنة (TransferPostingApplier).
/// - كميات فقط: لا تكلفة ولا أسعار. العبوة على صنف وحدتها الداخلية × عدد الوحدات.
/// - تأكيد الاستلام إعداد واحد للشركة (StockTransferSettings)، يُحفظ مع كل تحويل لحظة تثبيته.
/// </summary>
public sealed class TransferService(
    SqlConnectionFactory connections,
    InventoryCountService counting,
    TransferPostingApplier applier,
    ILogger<TransferService> logger)
{
    private const string CentralRequired = "التحويل بين الفروع يحتاج المركز، والمركز غير متاح الآن.";
    private const string CentralNotUpdated = "المركز لم يُحدَّث بعد للتحويل بين الفروع (الترحيل 056). يُحدَّث تلقائياً عند تشغيل النسخة المحدثة على المركز.";
    private const string NotFound = "التحويل غير موجود.";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ReadyCentrals = new(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------
    // العقود
    // ------------------------------------------------------------------

    public sealed class SaveRequest
    {
        public Guid? TransferId { get; set; }
        public Guid? FromBranchId { get; set; }
        public Guid? ToBranchId { get; set; }
        /// <summary>نقطة الاستلام في الفرع المستلِم (مطلوبة للتثبيت حين يلزم تأكيد الاستلام).</summary>
        public int? ToPosNumber { get; set; }
        public string? Notes { get; set; }
        public List<LineRequest>? Lines { get; set; }
    }

    public sealed class LineRequest
    {
        public Guid? ItemId { get; set; }
        public decimal? Quantity { get; set; }
    }

    public sealed class ReceiveRequest
    {
        public List<ReceivedLine>? Lines { get; set; }
    }

    public sealed class ReceivedLine
    {
        public Guid LineId { get; set; }
        public decimal? ReceivedQuantity { get; set; }
    }

    public sealed class SettingsRequest
    {
        public bool RequireReceipt { get; set; }
    }

    private sealed record Header(
        Guid TransferId,
        int TransferNumber,
        Guid BusinessId,
        Guid FromBranchId,
        Guid ToBranchId,
        string Status,
        bool RequiresReceipt,
        int SendRound,
        int? ToPosNumber,
        string? ToPosName);

    /// <summary>نقطة بيع في فرع: من سجل نقاط المركز أو محطات الفروع المنسوخة إليه.</summary>
    private sealed record PointRow(Guid BranchId, int PosNumber, string PosName);

    private sealed record LineRow(
        Guid LineId,
        int LineNumber,
        Guid ItemId,
        string ItemNumber,
        string? ItemName,
        decimal Quantity,
        Guid OwnerItemId,
        decimal OwnerFactor,
        decimal? ReceivedQuantity);

    // ------------------------------------------------------------------
    // الإعداد والفروع
    // ------------------------------------------------------------------

    public async Task<object> SetupAsync(PosDeviceContext actor, bool canManageSettings, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        // أسماء غير مكررة: عند تكرار الاسم يبقى فرع الجهاز أو الفرع الذي يعمل فعلاً (قرار المالك 9 ديسمبر).
        var branches = await BranchDirectory.ReadDistinctAsync(central, null, actor.BranchId, actor.BusinessId, cancellationToken);
        var points = await PointsAsync(central, null, actor.BusinessId, cancellationToken);
        return new
        {
            currentBranchId = actor.BranchId,
            currentPosNumber = await ActorPosAsync(actor, cancellationToken),
            points = points.Select(point => new { branchId = point.BranchId, posNumber = point.PosNumber, posName = point.PosName }),
            requireReceipt = await RequireReceiptAsync(central, null, actor.BusinessId, cancellationToken),
            canManageSettings,
            branches = branches.Select(branch => new
            {
                branchId = branch.BranchId,
                branchName = branch.BranchName,
                isCurrent = branch.BranchId == actor.BranchId,
            }),
        };
    }

    public async Task<object> SettingsAsync(PosDeviceContext actor, bool canManage, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT RequireReceipt, UpdatedAt, UpdatedByName FROM dbo.StockTransferSettings WHERE BusinessID = @business;",
            central);
        Id(command, "@business", actor.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new { requireReceipt = false, updatedAt = (DateTime?)null, updatedByName = (string?)null, canManage };
        }

        return new
        {
            requireReceipt = reader.GetBoolean(0),
            updatedAt = (DateTime?)Utc(reader.GetDateTime(1)),
            updatedByName = NullableString(reader, 2),
            canManage,
        };
    }

    public async Task<object> SaveSettingsAsync(PosDeviceContext actor, SettingsRequest request, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await using (var command = new SqlCommand(
            """
            MERGE dbo.StockTransferSettings WITH (HOLDLOCK) AS target
            USING (SELECT @business AS BusinessID) AS source ON target.BusinessID = source.BusinessID
            WHEN MATCHED THEN UPDATE SET RequireReceipt = @require, UpdatedAt = SYSUTCDATETIME(), UpdatedByName = @user
            WHEN NOT MATCHED THEN INSERT (BusinessID, RequireReceipt, UpdatedAt, UpdatedByName)
                VALUES (@business, @require, SYSUTCDATETIME(), @user);
            """,
            central))
        {
            Id(command, "@business", actor.BusinessId);
            command.Parameters.Add("@require", SqlDbType.Bit).Value = request.RequireReceipt;
            Text(command, "@user", Limit(actor.DisplayName, 200), 200);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return await SettingsAsync(actor, true, cancellationToken);
    }

    // ------------------------------------------------------------------
    // الاستعراض
    // ------------------------------------------------------------------

    public async Task<object> ListAsync(
        PosDeviceContext actor,
        DateOnly? from,
        DateOnly? to,
        Guid? branchId,
        string? status,
        bool incoming,
        CancellationToken cancellationToken,
        Guid? fromBranchId = null,
        Guid? toBranchId = null)
    {
        if (!string.IsNullOrEmpty(status) && !TransferStatuses.IsKnown(status))
        {
            throw new TransferException("حالة غير معروفة.");
        }

        await using var central = await OpenCentralAsync(cancellationToken);
        var filters = new List<string> { "transfer.BusinessID = @business" };
        await using var command = new SqlCommand { Connection = central };
        Id(command, "@business", actor.BusinessId);
        if (incoming)
        {
            // الواردة إليّ: إلى هذه النقطة، أو تحويل قديم بلا نقطة إلى هذا الفرع.
            filters.Add("transfer.ToBranchID = @current AND transfer.Status = N'InTransit' AND (transfer.ToPosNumber IS NULL OR transfer.ToPosNumber = @pos)");
            Id(command, "@current", actor.BranchId);
            command.Parameters.Add("@pos", SqlDbType.Int).Value = await ActorPosAsync(actor, cancellationToken);
        }
        else
        {
            if (from is DateOnly start)
            {
                filters.Add("transfer.CreatedAt >= @from");
                command.Parameters.Add("@from", SqlDbType.DateTime2).Value = InventoryCalendar.StartOfDayUtc(start);
            }

            if (to is DateOnly end)
            {
                filters.Add("transfer.CreatedAt < @to");
                command.Parameters.Add("@to", SqlDbType.DateTime2).Value = InventoryCalendar.StartOfDayUtc(end.AddDays(1));
            }

            if (branchId is Guid branch && branch != Guid.Empty)
            {
                filters.Add("(transfer.FromBranchID = @branch OR transfer.ToBranchID = @branch)");
                Id(command, "@branch", branch);
            }

            // «من» و«إلى» في الاستعراض: الفرع المرسِل والفرع المستلِم كلٌّ على حدة.
            if (fromBranchId is Guid sender && sender != Guid.Empty)
            {
                filters.Add("transfer.FromBranchID = @fromBranch");
                Id(command, "@fromBranch", sender);
            }

            if (toBranchId is Guid receiver && receiver != Guid.Empty)
            {
                filters.Add("transfer.ToBranchID = @toBranch");
                Id(command, "@toBranch", receiver);
            }

            if (!string.IsNullOrEmpty(status))
            {
                filters.Add("transfer.Status = @status");
                Text(command, "@status", status, 20);
            }
        }

        command.CommandText =
            $"""
             SELECT TOP (500) transfer.TransferID, transfer.TransferNumber, transfer.CreatedAt,
                    transfer.FromBranchID, fromBranch.BranchName, transfer.ToBranchID, toBranch.BranchName,
                    transfer.Status, transfer.RequiresReceipt, transfer.TotalQuantity, transfer.LineCount, transfer.HasDifference,
                    transfer.CreatedByName, transfer.SentAt, transfer.SentByName, transfer.ReceivedAt, transfer.ReceivedByName,
                    transfer.Notes,
                    (SELECT COUNT(*) FROM dbo.StockTransferPostings AS posting
                     WHERE posting.TransferID = transfer.TransferID AND posting.Status <> N'Applied') AS Waiting,
                    transfer.ToPosNumber, transfer.ToPosName
             FROM dbo.StockTransfers AS transfer
             LEFT JOIN dbo.Branches AS fromBranch ON fromBranch.BranchID = transfer.FromBranchID
             LEFT JOIN dbo.Branches AS toBranch ON toBranch.BranchID = transfer.ToBranchID
             WHERE {string.Join(" AND ", filters)}
             ORDER BY transfer.CreatedAt DESC, transfer.TransferNumber DESC;
             """;
        var rows = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var rowStatus = reader.GetString(7);
            var requires = reader.GetBoolean(8);
            rows.Add(new
            {
                transferId = reader.GetGuid(0),
                transferNumber = reader.GetInt32(1),
                createdAt = Utc(reader.GetDateTime(2)),
                fromBranchId = reader.GetGuid(3),
                fromBranchName = NullableString(reader, 4) ?? "—",
                toBranchId = reader.GetGuid(5),
                toBranchName = NullableString(reader, 6) ?? "—",
                status = rowStatus,
                statusText = TransferRules.StatusText(rowStatus, requires),
                requiresReceipt = requires,
                totalQuantity = reader.GetDecimal(9),
                lineCount = reader.GetInt32(10),
                hasDifference = reader.GetBoolean(11),
                createdByName = NullableString(reader, 12),
                sentAt = reader.IsDBNull(13) ? (DateTime?)null : Utc(reader.GetDateTime(13)),
                sentByName = NullableString(reader, 14),
                receivedAt = reader.IsDBNull(15) ? (DateTime?)null : Utc(reader.GetDateTime(15)),
                receivedByName = NullableString(reader, 16),
                notes = NullableString(reader, 17),
                waitingBranches = reader.GetInt32(18),
                toPosNumber = reader.IsDBNull(19) ? (int?)null : reader.GetInt32(19),
                toPosName = NullableString(reader, 20),
            });
        }

        return new { transfers = rows };
    }

    public async Task<object> GetAsync(PosDeviceContext actor, Guid transferId, bool isAdmin, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        return await DetailAsync(central, null, actor, transferId, isAdmin, cancellationToken);
    }

    // ------------------------------------------------------------------
    // الحفظ والحذف
    // ------------------------------------------------------------------

    /// <summary>
    /// تثبيت تحويل حُفظ دون اتصال على الجهاز التابع (21 ديسمبر 2026): حفظ ثم تثبيت في طلب واحد يرسله الجهاز
    /// (أو عامل الخدمة في الخلفية) برقم تحويل اختاره الجهاز، فإعادة الإرسال لا تُنشئ تحويلاً ثانياً ولا تثبّته مرتين.
    /// «كان وصار» تُحسب هنا من كميات المركز لحظة الوصول.
    /// </summary>
    public async Task<object> OfflineSendAsync(PosDeviceContext actor, Guid transferId, SaveRequest request, bool isAdmin, CancellationToken cancellationToken)
    {
        if (transferId == Guid.Empty) throw new TransferException(NotFound, StatusCodes.Status404NotFound);
        string? status;
        await using (var central = await OpenCentralAsync(cancellationToken))
        await using (var read = new SqlCommand("SELECT Status FROM dbo.StockTransfers WHERE TransferID = @id AND BusinessID = @business;", central))
        {
            Id(read, "@id", transferId);
            Id(read, "@business", actor.BusinessId);
            status = await read.ExecuteScalarAsync(cancellationToken) as string;
        }

        // وصل في محاولة سابقة وانقطع الرد: يُعاد كما هو.
        if (status is not null && status != TransferStatuses.Draft) return await GetAsync(actor, transferId, isAdmin, cancellationToken);
        request.TransferId = status is null ? null : transferId;
        await SaveAsync(actor, request, isAdmin, cancellationToken, status is null ? transferId : null);
        return await SendAsync(actor, transferId, isAdmin, cancellationToken);
    }

    public async Task<object> SaveAsync(PosDeviceContext actor, SaveRequest request, bool isAdmin, CancellationToken cancellationToken, Guid? newTransferId = null)
    {
        var fromBranch = request.FromBranchId ?? Guid.Empty;
        var toBranch = request.ToBranchId ?? Guid.Empty;
        TransferRules.CheckBranches(fromBranch, toBranch);
        var lines = TransferRules.CleanLines((request.Lines ?? []).Select(line => new TransferLineInput(line.ItemId ?? Guid.Empty, line.Quantity ?? 0m)));
        var notes = TransferRules.CleanNotes(request.Notes);

        // المركز بعيد عن الفرع: كل ذهاب وإياب له ثمن. القراءة دفعة واحدة، والكتابة كلها (الرأس والأسطر والمجاميع)
        // في دفعة واحدة بمعاملة واحدة على المركز، بدل أمر لكل سطر.
        await using var central = await OpenCentralAsync(cancellationToken);
        var (branches, links, items) = await SaveLookupsAsync(central, actor.BusinessId, lines.Select(line => line.ItemId).ToList(), cancellationToken);
        if (!branches.ContainsKey(fromBranch)) throw new TransferException("الفرع المرسِل غير موجود أو غير نشط.");
        if (!branches.ContainsKey(toBranch)) throw new TransferException("الفرع المستلِم غير موجود أو غير نشط.");
        PointRow? toPoint = null;
        if (request.ToPosNumber is int wantedPos && wantedPos > 0)
        {
            toPoint = (await PointsAsync(central, null, actor.BusinessId, cancellationToken))
                .FirstOrDefault(point => point.BranchId == toBranch && point.PosNumber == wantedPos)
                ?? throw new TransferException("نقطة الاستلام ليست من الفرع المستلِم أو موقوفة. اخترها من جديد.");
        }

        var rows = new List<object>(lines.Count);
        var number = 0;
        foreach (var line in lines)
        {
            if (!items.TryGetValue(line.ItemId, out var item)) throw new TransferException("صنف في التحويل غير موجود أو موقوف.");
            StockOwnerResolution owner;
            try
            {
                owner = StockOwnership.Resolve(line.ItemId, links);
            }
            catch (StockOwnershipException)
            {
                throw new TransferException($"وحدات الصنف {item.Number} غير صالحة. صحّحها أولاً.");
            }

            rows.Add(new
            {
                no = ++number,
                item = line.ItemId,
                number = Limit(item.Number, 100),
                name = Limit(item.Name, 500),
                quantity = line.Quantity,
                owner = owner.StockOwnerItemId,
                factor = owner.BaseQuantityFactor,
            });
        }

        var existingId = request.TransferId is Guid requested && requested != Guid.Empty ? requested : (Guid?)null;
        var transferId = existingId ?? (newTransferId is Guid chosen && chosen != Guid.Empty ? chosen : Guid.NewGuid());
        await using (var save = new SqlCommand(
            """
            SET XACT_ABORT ON;
            SET NOCOUNT ON;
            BEGIN TRANSACTION;
            IF @existing = 1
            BEGIN
                DECLARE @status nvarchar(20) = (SELECT Status FROM dbo.StockTransfers WITH (UPDLOCK, HOLDLOCK)
                                                WHERE TransferID = @id AND BusinessID = @business);
                IF @status IS NULL BEGIN ROLLBACK TRANSACTION; SELECT -1; RETURN; END;
                IF @status <> N'Draft' BEGIN ROLLBACK TRANSACTION; SELECT -2; RETURN; END;
                UPDATE dbo.StockTransfers
                SET FromBranchID = @from, ToBranchID = @to, ToPosNumber = @toPos, ToPosName = @toPosName, Notes = @notes, UpdatedAt = SYSUTCDATETIME()
                WHERE TransferID = @id;
                DELETE FROM dbo.StockTransferLines WHERE TransferID = @id;
            END
            ELSE
            BEGIN
                DECLARE @number int = ISNULL((SELECT MAX(TransferNumber) FROM dbo.StockTransfers WITH (UPDLOCK, HOLDLOCK)
                                              WHERE BusinessID = @business), 0) + 1;
                INSERT INTO dbo.StockTransfers
                    (TransferID, BusinessID, TransferNumber, FromBranchID, ToBranchID, ToPosNumber, ToPosName, Status, Notes, CreatedByUserID, CreatedByName)
                VALUES (@id, @business, @number, @from, @to, @toPos, @toPosName, N'Draft', @notes, @user, @userName);
            END;

            INSERT INTO dbo.StockTransferLines
                (LineID, TransferID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, OwnerItemID, OwnerFactor)
            SELECT NEWID(), @id, line.[no], line.item, line.number, line.name, line.quantity, line.owner, line.factor
            FROM OPENJSON(@lines) WITH (
                [no] int '$.no',
                item uniqueidentifier '$.item',
                number nvarchar(100) '$.number',
                name nvarchar(500) '$.name',
                quantity decimal(18, 4) '$.quantity',
                owner uniqueidentifier '$.owner',
                factor decimal(18, 6) '$.factor') AS line;

            UPDATE dbo.StockTransfers
            SET TotalQuantity = ISNULL((SELECT SUM(Quantity) FROM dbo.StockTransferLines WHERE TransferID = @id), 0),
                LineCount = (SELECT COUNT(*) FROM dbo.StockTransferLines WHERE TransferID = @id)
            WHERE TransferID = @id;
            COMMIT TRANSACTION;
            SELECT 1;
            """,
            central))
        {
            Id(save, "@id", transferId);
            save.Parameters.Add("@existing", SqlDbType.Bit).Value = existingId is not null;
            Id(save, "@business", actor.BusinessId);
            Id(save, "@from", fromBranch);
            Id(save, "@to", toBranch);
            save.Parameters.Add("@toPos", SqlDbType.Int).Value = (object?)toPoint?.PosNumber ?? DBNull.Value;
            Text(save, "@toPosName", Limit(toPoint?.PosName, 200), 200);
            Text(save, "@notes", notes, TransferRules.MaxNotes);
            Id(save, "@user", actor.UserId);
            Text(save, "@userName", Limit(actor.DisplayName, 200), 200);
            save.Parameters.Add("@lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(rows);
            switch (Convert.ToInt32(await save.ExecuteScalarAsync(cancellationToken)))
            {
                case -1: throw new TransferException(NotFound, StatusCodes.Status404NotFound);
                case -2: throw new TransferException("التحويل مثبّت. ألغِ تثبيته أولاً لتعديله.", StatusCodes.Status409Conflict);
            }
        }

        return await DetailAsync(central, null, actor, transferId, isAdmin, cancellationToken);
    }

    /// <summary>الفروع النشطة ووحدات الأصناف والأصناف المطلوبة في ذهاب واحد إلى المركز.</summary>
    private static async Task<(Dictionary<Guid, string> Branches, List<StockUnitLink> Links, Dictionary<Guid, (string Number, string? Name)> Items)> SaveLookupsAsync(
        SqlConnection central, Guid businessId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken)
    {
        var branches = new Dictionary<Guid, string>();
        var links = new List<StockUnitLink>();
        var items = new Dictionary<Guid, (string Number, string? Name)>();
        await using var command = new SqlCommand(
            $"""
             {BranchesSql}
             {LinksSql}
             SELECT ItemID, ItemNumber, ItemName FROM dbo.Items
             WHERE IsActive = 1 AND ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
             """,
            central);
        Id(command, "@business", businessId);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", itemIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) branches[reader.GetGuid(0)] = reader.GetString(1);
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items[reader.GetGuid(0)] = (reader.GetString(1), NullableString(reader, 2));
        return (branches, links, items);
    }

    public async Task<object> DeleteAsync(PosDeviceContext actor, Guid transferId, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            var header = await LockAsync(central, transaction, actor, transferId, cancellationToken);
            if (header.Status != TransferStatuses.Draft) throw new TransferException("التحويل مثبّت. ألغِ تثبيته أولاً.", StatusCodes.Status409Conflict);
            // تحويل ثُبّت مرة: حركاته وعكسها مرتبطة به، فيبقى مسودة للسجل ولا يُحذف.
            if (header.SendRound > 0) throw new TransferException("هذا التحويل ثُبّت سابقاً فلا يُحذف. يبقى مسودة، ويمكن تعديله وتثبيته من جديد.", StatusCodes.Status409Conflict);
            await using var delete = new SqlCommand(
                """
                DELETE FROM dbo.StockTransferLines WHERE TransferID = @id;
                DELETE FROM dbo.StockTransfers WHERE TransferID = @id;
                """,
                central,
                transaction);
            Id(delete, "@id", transferId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }

        return new { deleted = true };
    }

    // ------------------------------------------------------------------
    // التثبيت والاستلام وإلغاء التثبيت
    // ------------------------------------------------------------------

    public async Task<object> SendAsync(PosDeviceContext actor, Guid transferId, bool isAdmin, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                await CentralStock.RequireReadyAsync(central, transaction, cancellationToken);
                var (header, branches, lines, requires, numbers) = await LoadForPostingAsync(central, transaction, actor, transferId, cancellationToken);
                if (header.Status != TransferStatuses.Draft) throw new TransferException("التحويل مثبّت مسبقاً.", StatusCodes.Status409Conflict);
                if (!branches.ContainsKey(header.FromBranchId) || !branches.ContainsKey(header.ToBranchId))
                {
                    throw new TransferException("أحد الفرعين لم يعد نشطاً.");
                }

                if (lines.Count == 0) throw new TransferException("أضف صنفاً واحداً على الأقل.");
                if (requires)
                {
                    // تأكيد الاستلام مفعّل: لا يُثبَّت التحويل إلا لنقطة محددة في الفرع المستلِم، فلا يستلمه غيرها.
                    if (header.ToPosNumber is not int toPos)
                    {
                        throw new TransferException("اختر نقطة الاستلام في الفرع المستلِم قبل التثبيت.");
                    }

                    if (!(await PointsAsync(central, transaction, actor.BusinessId, cancellationToken))
                            .Any(point => point.BranchId == header.ToBranchId && point.PosNumber == toPos))
                    {
                        throw new TransferException("نقطة الاستلام لم تعد نشطة في الفرع المستلِم. اختر نقطة أخرى.");
                    }
                }

                var round = header.SendRound + 1;
                var states = lines.Select(line => State(line, numbers)).ToList();
                var plans = TransferRules.PlanSend(header.FromBranchId, header.ToBranchId, states, requires);
                var results = await ApplyAsync(central, transaction, header.TransferId, round, plans, actor.UserId, cancellationToken);
                var lineValues = lines.Select(line =>
                {
                    var outResult = results.Single(result => result.Plan.LineId == line.LineId && result.Plan.SourceType == StockSourceTypes.TransferOut);
                    var inResult = results.SingleOrDefault(result => result.Plan.LineId == line.LineId && result.Plan.SourceType == StockSourceTypes.TransferIn);
                    return new
                    {
                        line = line.LineId,
                        fromBefore = (decimal?)TransferRules.SellableQuantity(outResult.Previous, line.OwnerFactor),
                        fromAfter = (decimal?)TransferRules.SellableQuantity(outResult.Resulting, line.OwnerFactor),
                        toBefore = inResult is null ? null : (decimal?)TransferRules.SellableQuantity(inResult.Previous, line.OwnerFactor),
                        toAfter = inResult is null ? null : (decimal?)TransferRules.SellableQuantity(inResult.Resulting, line.OwnerFactor),
                        received = requires ? null : (decimal?)line.Quantity,
                    };
                }).ToList();

                // الأسطر ورأس التحويل في ذهاب واحد.
                await using (var header2 = new SqlCommand(
                    """
                    UPDATE target
                    SET FromBefore = source.fromBefore, FromAfter = source.fromAfter,
                        ToBefore = source.toBefore, ToAfter = source.toAfter, ReceivedQuantity = source.received
                    FROM dbo.StockTransferLines AS target
                    INNER JOIN OPENJSON(@lines) WITH (
                        line uniqueidentifier '$.line',
                        fromBefore decimal(18, 4) '$.fromBefore',
                        fromAfter decimal(18, 4) '$.fromAfter',
                        toBefore decimal(18, 4) '$.toBefore',
                        toAfter decimal(18, 4) '$.toAfter',
                        received decimal(18, 4) '$.received') AS source ON source.line = target.LineID
                    WHERE target.TransferID = @id;

                    UPDATE dbo.StockTransfers
                    SET Status = @status, RequiresReceipt = @requires, SendRound = @round, HasDifference = 0,
                        SentAt = SYSUTCDATETIME(), SentByUserID = @user, SentByName = @userName,
                        ReceivedAt = CASE WHEN @requires = 1 THEN NULL ELSE SYSUTCDATETIME() END,
                        ReceivedByUserID = CASE WHEN @requires = 1 THEN NULL ELSE @user END,
                        ReceivedByName = CASE WHEN @requires = 1 THEN NULL ELSE @userName END,
                        UpdatedAt = SYSUTCDATETIME()
                    WHERE TransferID = @id;
                    """,
                    central,
                    transaction))
                {
                    Id(header2, "@id", transferId);
                    Text(header2, "@status", requires ? TransferStatuses.InTransit : TransferStatuses.Received, 20);
                    header2.Parameters.Add("@requires", SqlDbType.Bit).Value = requires;
                    header2.Parameters.Add("@round", SqlDbType.Int).Value = round;
                    Id(header2, "@user", actor.UserId);
                    header2.Parameters.Add("@lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(lineValues);
                    Text(header2, "@userName", Limit(actor.DisplayName, 200), 200);
                    await header2.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }

        await ApplyHereAsync(central, actor, cancellationToken);
        return await DetailAsync(central, null, actor, transferId, isAdmin, cancellationToken);
    }

    public async Task<object> ReceiveAsync(PosDeviceContext actor, Guid transferId, ReceiveRequest request, bool isAdmin, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                await CentralStock.RequireReadyAsync(central, transaction, cancellationToken);
                var (header, _, lines, _, numbers) = await LoadForPostingAsync(central, transaction, actor, transferId, cancellationToken);
                if (header.Status != TransferStatuses.InTransit) throw new TransferException("التحويل ليس بانتظار الاستلام.", StatusCodes.Status409Conflict);
                var receiveProblem = TransferRules.ReceiveProblem(
                    header.ToBranchId, header.ToPosNumber, header.ToPosName, actor.BranchId, await ActorPosAsync(actor, cancellationToken));
                if (receiveProblem is not null)
                {
                    throw new TransferException(receiveProblem, StatusCodes.Status403Forbidden);
                }

                var received = TransferRules.CleanReceived(
                    lines.Select(line => State(line, numbers)),
                    (request.Lines ?? []).Where(line => line.ReceivedQuantity is not null).Select(line => (line.LineId, line.ReceivedQuantity!.Value)));
                var states = lines.Select(line => State(line, numbers) with { ReceivedQuantity = received[line.LineId] }).ToList();
                var plans = TransferRules.PlanReceive(header.ToBranchId, states);
                var results = await ApplyAsync(central, transaction, header.TransferId, header.SendRound, plans, actor.UserId, cancellationToken);
                var lineValues = lines.Select(line =>
                {
                    var result = results.SingleOrDefault(candidate => candidate.Plan.LineId == line.LineId);
                    return new
                    {
                        line = line.LineId,
                        received = received[line.LineId],
                        toBefore = result is null ? null : (decimal?)TransferRules.SellableQuantity(result.Previous, line.OwnerFactor),
                        toAfter = result is null ? null : (decimal?)TransferRules.SellableQuantity(result.Resulting, line.OwnerFactor),
                    };
                }).ToList();

                // الأسطر (سطر لم يُستلم منه شيء يأخذ رصيد المستلِم الحالي قبل وبعد) ورأس التحويل في ذهاب واحد.
                await using (var close = new SqlCommand(
                    """
                    UPDATE target
                    SET ReceivedQuantity = source.received,
                        ToBefore = COALESCE(source.toBefore, ROUND(ISNULL(current_.Quantity, 0) / target.OwnerFactor, 4)),
                        ToAfter = COALESCE(source.toAfter, ROUND(ISNULL(current_.Quantity, 0) / target.OwnerFactor, 4))
                    FROM dbo.StockTransferLines AS target
                    INNER JOIN OPENJSON(@lines) WITH (
                        line uniqueidentifier '$.line',
                        received decimal(18, 4) '$.received',
                        toBefore decimal(18, 4) '$.toBefore',
                        toAfter decimal(18, 4) '$.toAfter') AS source ON source.line = target.LineID
                    OUTER APPLY (SELECT CASE WHEN snapshot.IsQuantityInitialized = 1 THEN snapshot.OnHandQuantity END AS Quantity
                                 FROM dbo.BranchStockSnapshots AS snapshot
                                 WHERE snapshot.BranchID = @branch AND snapshot.ItemID = target.OwnerItemID) AS current_
                    WHERE target.TransferID = @id;

                    UPDATE dbo.StockTransfers
                    SET Status = N'Received', HasDifference = @difference,
                        ReceivedAt = SYSUTCDATETIME(), ReceivedByUserID = @user, ReceivedByName = @userName, UpdatedAt = SYSUTCDATETIME()
                    WHERE TransferID = @id;
                    """,
                    central,
                    transaction))
                {
                    Id(close, "@id", transferId);
                    close.Parameters.Add("@difference", SqlDbType.Bit).Value = TransferRules.HasDifference(states);
                    Id(close, "@branch", header.ToBranchId);
                    close.Parameters.Add("@lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(lineValues);
                    Id(close, "@user", actor.UserId);
                    Text(close, "@userName", Limit(actor.DisplayName, 200), 200);
                    await close.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }

        await ApplyHereAsync(central, actor, cancellationToken);
        return await DetailAsync(central, null, actor, transferId, isAdmin, cancellationToken);
    }

    public async Task<object> UnsendAsync(PosDeviceContext actor, Guid transferId, bool isAdmin, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                await CentralStock.RequireReadyAsync(central, transaction, cancellationToken);
                var header = await LockAsync(central, transaction, actor, transferId, cancellationToken);
                if (header.Status == TransferStatuses.Draft) throw new TransferException("التحويل غير مثبّت.", StatusCodes.Status409Conflict);
                var applied = new List<TransferPostingPlan>();
                await using (var read = new SqlCommand(
                    """
                    SELECT BranchID, ItemID, ItemNumber, SourceType, QuantityDelta
                    FROM dbo.StockTransferPostings
                    WHERE TransferID = @id AND SendRound = @round AND SourceType IN (N'TransferOut', N'TransferIn');
                    """,
                    central,
                    transaction))
                {
                    Id(read, "@id", transferId);
                    read.Parameters.Add("@round", SqlDbType.Int).Value = header.SendRound;
                    await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        applied.Add(new TransferPostingPlan(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetDecimal(4), null));
                    }
                }

                await ApplyAsync(central, transaction, header.TransferId, header.SendRound, TransferRules.PlanReverse(applied), actor.UserId, cancellationToken);
                await using (var reset = new SqlCommand(
                    """
                    UPDATE dbo.StockTransferLines
                    SET ReceivedQuantity = NULL, FromBefore = NULL, FromAfter = NULL, ToBefore = NULL, ToAfter = NULL
                    WHERE TransferID = @id;
                    UPDATE dbo.StockTransfers
                    SET Status = N'Draft', HasDifference = 0,
                        SentAt = NULL, SentByUserID = NULL, SentByName = NULL,
                        ReceivedAt = NULL, ReceivedByUserID = NULL, ReceivedByName = NULL, UpdatedAt = SYSUTCDATETIME()
                    WHERE TransferID = @id;
                    """,
                    central,
                    transaction))
                {
                    Id(reset, "@id", transferId);
                    await reset.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }

        await ApplyHereAsync(central, actor, cancellationToken);
        return await DetailAsync(central, null, actor, transferId, isAdmin, cancellationToken);
    }

    /// <summary>تصدير التحويل إلى Excel: الرأس ثم سطر لكل صنف.</summary>
    public async Task<(string FileName, byte[] Bytes)> ExportAsync(PosDeviceContext actor, Guid transferId, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        int number;
        string fromName;
        string toName;
        string statusText;
        bool requires;
        DateTime createdAt;
        string? notes;
        await using (var command = new SqlCommand(
            """
            SELECT transfer.TransferNumber, fromBranch.BranchName, toBranch.BranchName, transfer.Status, transfer.RequiresReceipt,
                   transfer.CreatedAt, transfer.Notes
            FROM dbo.StockTransfers AS transfer
            LEFT JOIN dbo.Branches AS fromBranch ON fromBranch.BranchID = transfer.FromBranchID
            LEFT JOIN dbo.Branches AS toBranch ON toBranch.BranchID = transfer.ToBranchID
            WHERE transfer.TransferID = @id AND transfer.BusinessID = @business;
            """,
            central))
        {
            Id(command, "@id", transferId);
            Id(command, "@business", actor.BusinessId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new TransferException(NotFound, StatusCodes.Status404NotFound);
            number = reader.GetInt32(0);
            fromName = NullableString(reader, 1) ?? "—";
            toName = NullableString(reader, 2) ?? "—";
            requires = reader.GetBoolean(4);
            statusText = TransferRules.StatusText(reader.GetString(3), requires);
            createdAt = Utc(reader.GetDateTime(5));
            notes = NullableString(reader, 6);
        }

        var lines = await LinesAsync(central, null, transferId, cancellationToken);
        var stored = await StoredAsync(central, null, transferId, cancellationToken);
        static string Q(decimal? value) => value is decimal known ? known.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : "";
        var headers = new List<string> { "#", "رقم الصنف", "اسم الصنف", "الكمية" };
        if (requires) headers.AddRange(["المستلمة", "الفرق"]);
        headers.AddRange(["المرسِل قبل", "المرسِل بعد", "المستلِم قبل", "المستلِم بعد"]);
        var rows = lines.Select(line =>
        {
            stored.TryGetValue(line.LineId, out var quantities);
            var row = new List<string> { line.LineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), line.ItemNumber, line.ItemName ?? "", Q(line.Quantity) };
            if (requires)
            {
                row.Add(Q(line.ReceivedQuantity));
                row.Add(line.ReceivedQuantity is decimal got ? Q(got - line.Quantity) : "");
            }

            row.AddRange([Q(quantities.FromBefore), Q(quantities.FromAfter), Q(quantities.ToBefore), Q(quantities.ToAfter)]);
            return (IReadOnlyList<string>)row;
        }).ToList();
        var local = InventoryCalendar.LocalNow(createdAt);
        var meta = new List<string>
        {
            $"تحويل بضاعة رقم {number}",
            $"من: {fromName} — إلى: {toName}",
            $"التاريخ: {local:dd/MM/yyyy HH:mm} — الحالة: {statusText}",
            $"عدد الأصناف: {lines.Count} — مجموع الكميات: {Q(lines.Sum(line => line.Quantity))}",
        };
        if (!string.IsNullOrWhiteSpace(notes)) meta.Add($"ملاحظات: {notes}");
        return ($"تحويل-{number}.xlsx", XtraPOS.Api.Endpoints.SalesInquiryEndpoints.Workbook(meta, headers, rows));
    }

    // ------------------------------------------------------------------
    // البحث عن صنف
    // ------------------------------------------------------------------

    public async Task<object> ItemsAsync(PosDeviceContext actor, string? search, Guid? fromBranchId, CancellationToken cancellationToken)
    {
        var text = (search ?? "").Trim();
        if (text.Length == 0) return new { items = Array.Empty<object>() };
        var digits = ArabicSearchNormalizer.NormalizeDigits(text);
        var strict = ArabicSearchNormalizer.NormalizeStrict(text);
        var loose = ArabicSearchNormalizer.NormalizeLoose(text);
        await using var central = await OpenCentralAsync(cancellationToken);
        var found = new List<(Guid Id, string Number, string? Name)>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (30) ItemID, ItemNumber, ItemName FROM dbo.Items
            WHERE IsActive = 1
              AND (ItemNumber = @text OR ItemNumber = @digits
                   OR (LEN(@strict) >= 2 AND (ItemNameSearchStrict LIKE N'%' + @strict + N'%' OR ItemNameSearchLoose LIKE N'%' + @loose + N'%'))
                   OR (LEN(@digits) >= 3 AND ItemNumber LIKE @digits + N'%'))
            ORDER BY CASE WHEN ItemNumber = @text OR ItemNumber = @digits THEN 0
                          WHEN ItemNameSearchStrict LIKE @strict + N'%' THEN 1 ELSE 2 END,
                     ItemName;
            """,
            central))
        {
            Text(command, "@text", Limit(text, 100), 100);
            Text(command, "@digits", Limit(digits, 100), 100);
            Text(command, "@strict", Limit(strict, 500), 500);
            Text(command, "@loose", Limit(loose, 500), 500);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.Add((reader.GetGuid(0), reader.GetString(1), NullableString(reader, 2)));
            }
        }

        var links = await LinksAsync(central, null, cancellationToken);
        var owners = new Dictionary<Guid, StockOwnerResolution?>();
        foreach (var item in found)
        {
            try
            {
                owners[item.Id] = StockOwnership.Resolve(item.Id, links);
            }
            catch (StockOwnershipException)
            {
                owners[item.Id] = null;
            }
        }

        var branch = fromBranchId is Guid chosen && chosen != Guid.Empty ? chosen : actor.BranchId;
        var quantities = await SnapshotQuantitiesAsync(central, null, branch, owners.Values.Where(owner => owner is not null).Select(owner => owner!.StockOwnerItemId), cancellationToken);
        var names = await ItemsAsync(central, null, owners.Values.Where(owner => owner is not null).Select(owner => owner!.StockOwnerItemId).Distinct().ToList(), cancellationToken, activeOnly: false);
        return new
        {
            items = found.Select(item =>
            {
                var owner = owners[item.Id];
                var ownerName = owner is not null && names.TryGetValue(owner.StockOwnerItemId, out var name) ? name : default;
                return new
                {
                    itemId = item.Id,
                    itemNumber = item.Number,
                    itemName = item.Name ?? "",
                    valid = owner is not null,
                    ownerItemNumber = owner is null ? "" : ownerName.Number ?? "",
                    ownerItemName = owner is null ? "" : ownerName.Name ?? "",
                    unitsPerItem = owner?.BaseQuantityFactor ?? 1m,
                    onHand = owner is null ? (decimal?)null : TransferRules.SellableQuantity(quantities.GetValueOrDefault(owner.StockOwnerItemId), owner.BaseQuantityFactor),
                };
            }),
        };
    }

    /// <summary>
    /// الكمية الحالية لدى فرع (المستلِم عادةً) لأصناف معينة، بوحدة كل صنف.
    /// استعلام واحد صغير على أرصدة المركز؛ الشاشة تطلبه بالخلفية بعد إدخال الصنف.
    /// </summary>
    public async Task<object> QuantitiesAsync(PosDeviceContext actor, Guid? branchId, string? itemIds, CancellationToken cancellationToken)
    {
        var ids = (itemIds ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Take(500)
            .ToList();
        var quantities = new Dictionary<string, decimal?>();
        if (ids.Count == 0 || branchId is not Guid branch || branch == Guid.Empty) return new { quantities };
        await using var central = await OpenCentralAsync(cancellationToken);
        var links = await LinksAsync(central, null, cancellationToken);
        var owners = new Dictionary<Guid, StockOwnerResolution?>();
        foreach (var id in ids)
        {
            try
            {
                owners[id] = StockOwnership.Resolve(id, links);
            }
            catch (StockOwnershipException)
            {
                owners[id] = null;
            }
        }

        var snapshot = await SnapshotQuantitiesAsync(central, null, branch, owners.Values.Where(owner => owner is not null).Select(owner => owner!.StockOwnerItemId), cancellationToken);
        foreach (var (id, owner) in owners)
        {
            quantities[id.ToString()] = owner is null
                ? null
                : TransferRules.SellableQuantity(snapshot.GetValueOrDefault(owner.StockOwnerItemId), owner.BaseQuantityFactor);
        }

        return new { quantities };
    }

    // ------------------------------------------------------------------
    // التفاصيل
    // ------------------------------------------------------------------

    private async Task<object> DetailAsync(SqlConnection central, SqlTransaction? transaction, PosDeviceContext actor, Guid transferId, bool isAdmin, CancellationToken cancellationToken)
    {
        // الرأس والأسطر مع رصيد الفرعين واسم صنف المالك في ذهاب واحد إلى المركز.
        await using var command = new SqlCommand(
            """
            SELECT transfer.TransferID, transfer.TransferNumber, transfer.FromBranchID, fromBranch.BranchName,
                   transfer.ToBranchID, toBranch.BranchName, transfer.Status, transfer.RequiresReceipt, transfer.Notes,
                   transfer.TotalQuantity, transfer.LineCount, transfer.HasDifference, transfer.SendRound,
                   transfer.CreatedAt, transfer.CreatedByName, transfer.SentAt, transfer.SentByName,
                   transfer.ReceivedAt, transfer.ReceivedByName,
                   (SELECT COUNT(*) FROM dbo.StockTransferPostings AS posting
                    WHERE posting.TransferID = transfer.TransferID AND posting.Status = N'Pending'),
                   (SELECT TOP (1) posting.Message FROM dbo.StockTransferPostings AS posting
                    WHERE posting.TransferID = transfer.TransferID AND posting.Status = N'Failed' ORDER BY posting.AppliedAt DESC),
                   transfer.ToPosNumber, transfer.ToPosName
            FROM dbo.StockTransfers AS transfer
            LEFT JOIN dbo.Branches AS fromBranch ON fromBranch.BranchID = transfer.FromBranchID
            LEFT JOIN dbo.Branches AS toBranch ON toBranch.BranchID = transfer.ToBranchID
            WHERE transfer.TransferID = @id AND transfer.BusinessID = @business;

            SELECT line.LineID, line.LineNumber, line.ItemID, line.ItemNumber, line.ItemName, line.Quantity, line.OwnerItemID, line.OwnerFactor,
                   line.ReceivedQuantity, line.FromBefore, line.FromAfter, line.ToBefore, line.ToAfter,
                   ISNULL((SELECT CASE WHEN snapshot.IsQuantityInitialized = 1 THEN snapshot.OnHandQuantity END
                           FROM dbo.BranchStockSnapshots AS snapshot
                           WHERE snapshot.BranchID = transfer.FromBranchID AND snapshot.ItemID = line.OwnerItemID), 0),
                   ISNULL((SELECT CASE WHEN snapshot.IsQuantityInitialized = 1 THEN snapshot.OnHandQuantity END
                           FROM dbo.BranchStockSnapshots AS snapshot
                           WHERE snapshot.BranchID = transfer.ToBranchID AND snapshot.ItemID = line.OwnerItemID), 0),
                   owner.ItemNumber, owner.ItemName
            FROM dbo.StockTransferLines AS line
            INNER JOIN dbo.StockTransfers AS transfer ON transfer.TransferID = line.TransferID AND transfer.BusinessID = @business
            LEFT JOIN dbo.Items AS owner ON owner.ItemID = line.OwnerItemID
            WHERE line.TransferID = @id
            ORDER BY line.LineNumber;
            """,
            central,
            transaction);
        Id(command, "@id", transferId);
        Id(command, "@business", actor.BusinessId);
        var actorPos = await ActorPosAsync(actor, cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new TransferException(NotFound, StatusCodes.Status404NotFound);
        var toBranch = reader.GetGuid(4);
        int? toPosNumber = reader.IsDBNull(21) ? null : reader.GetInt32(21);
        var toPosName = NullableString(reader, 22);
        var status = reader.GetString(6);
        var requires = reader.GetBoolean(7);
        var header = new
        {
            transferId = reader.GetGuid(0),
            transferNumber = reader.GetInt32(1),
            fromBranchId = reader.GetGuid(2),
            fromBranchName = NullableString(reader, 3) ?? "—",
            toBranchId = toBranch,
            toBranchName = NullableString(reader, 5) ?? "—",
            status,
            statusText = TransferRules.StatusText(status, requires),
            requiresReceipt = requires,
            notes = NullableString(reader, 8),
            totalQuantity = reader.GetDecimal(9),
            lineCount = reader.GetInt32(10),
            hasDifference = reader.GetBoolean(11),
            everSent = reader.GetInt32(12) > 0,
            createdAt = Utc(reader.GetDateTime(13)),
            createdByName = NullableString(reader, 14),
            sentAt = reader.IsDBNull(15) ? (DateTime?)null : Utc(reader.GetDateTime(15)),
            sentByName = NullableString(reader, 16),
            receivedAt = reader.IsDBNull(17) ? (DateTime?)null : Utc(reader.GetDateTime(17)),
            receivedByName = NullableString(reader, 18),
            pendingPostings = reader.GetInt32(19),
            failedMessage = NullableString(reader, 20),
            toPosNumber,
            toPosName,
            canReceive = status == TransferStatuses.InTransit
                && TransferRules.ReceiveProblem(toBranch, toPosNumber, toPosName, actor.BranchId, actorPos) is null,
        };

        await reader.NextResultAsync(cancellationToken);
        var lines = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var factor = reader.GetDecimal(7);
            lines.Add(new
            {
                lineId = reader.GetGuid(0),
                lineNumber = reader.GetInt32(1),
                itemId = reader.GetGuid(2),
                itemNumber = reader.GetString(3),
                itemName = NullableString(reader, 4) ?? "",
                quantity = reader.GetDecimal(5),
                receivedQuantity = NullableDecimal(reader, 8),
                unitsPerItem = factor,
                ownerItemNumber = NullableString(reader, 15) ?? "",
                ownerItemName = NullableString(reader, 16) ?? "",
                fromQuantity = TransferRules.SellableQuantity(reader.GetDecimal(13), factor),
                toQuantity = TransferRules.SellableQuantity(reader.GetDecimal(14), factor),
                fromBefore = NullableDecimal(reader, 9),
                fromAfter = NullableDecimal(reader, 10),
                toBefore = NullableDecimal(reader, 11),
                toAfter = NullableDecimal(reader, 12),
            });
        }

        return new { transfer = header, lines };
    }

    // ------------------------------------------------------------------
    // الحركات على المركز
    // ------------------------------------------------------------------

    private sealed record AppliedPosting(TransferPostingPlan Plan, decimal Previous, decimal Resulting);

    /// <summary>
    /// داخل معاملة المركز: لكل حركة يُقفل رصيد الفرع على المركز ويُضاف الفارق، وتُكتب حركة مركزية
    /// (معرّفها = معرّف الحركة المطلوبة) وصف «بانتظار التطبيق» يأخذه الفرع في أول مزامنة.
    /// </summary>
    private static async Task<List<AppliedPosting>> ApplyAsync(
        SqlConnection central,
        SqlTransaction transaction,
        Guid transferId,
        int round,
        IReadOnlyList<TransferPostingPlan> plans,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var results = new List<AppliedPosting>(plans.Count);
        if (plans.Count == 0) return results;
        // كل الحركات في ذهاب واحد إلى المركز، بنفس الترتيب: حركتان على نفس المالك (قطعة وكرتونتها) تتراكمان كما كانتا.
        await using var command = new SqlCommand(
            """
            SET NOCOUNT ON;
            DECLARE @plans TABLE (Seq int NOT NULL PRIMARY KEY, BranchID uniqueidentifier NOT NULL, ItemID uniqueidentifier NOT NULL,
                                  ItemNumber nvarchar(100) NULL, SourceType nvarchar(40) NOT NULL, Delta decimal(18, 4) NOT NULL);
            INSERT INTO @plans (Seq, BranchID, ItemID, ItemNumber, SourceType, Delta)
            SELECT seq, branch, item, number, source, delta
            FROM OPENJSON(@json) WITH (seq int '$.seq', branch uniqueidentifier '$.branch', item uniqueidentifier '$.item',
                                       number nvarchar(100) '$.number', source nvarchar(40) '$.source', delta decimal(18, 4) '$.delta');
            DECLARE @results TABLE (Seq int NOT NULL PRIMARY KEY, Previous decimal(18, 4) NOT NULL, Resulting decimal(18, 4) NOT NULL);
            DECLARE @now datetime2(0) = SYSUTCDATETIME();
            DECLARE @seq int = 0, @branch uniqueidentifier, @item uniqueidentifier, @number nvarchar(100), @source nvarchar(40),
                    @delta decimal(18, 4), @previous decimal(18, 4), @resulting decimal(18, 4), @id uniqueidentifier;
            WHILE 1 = 1
            BEGIN
                SELECT TOP (1) @seq = Seq, @branch = BranchID, @item = ItemID, @number = ItemNumber, @source = SourceType, @delta = Delta
                FROM @plans WHERE Seq > @seq ORDER BY Seq;
                IF @@ROWCOUNT = 0 BREAK;
                SET @id = NEWID();
                SET @previous = ISNULL((
                    SELECT CASE WHEN IsQuantityInitialized = 1 THEN OnHandQuantity END
                    FROM dbo.BranchStockSnapshots WITH (UPDLOCK, HOLDLOCK)
                    WHERE BranchID = @branch AND ItemID = @item), 0);
                SET @resulting = @previous + @delta;

                UPDATE dbo.BranchStockSnapshots
                SET OnHandQuantity = @resulting, IsQuantityInitialized = 1, LastMovementAt = @now,
                    BalanceUpdatedAt = @now, ReceivedAt = @now
                WHERE BranchID = @branch AND ItemID = @item;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.BranchStockSnapshots
                        (BranchID, ItemID, ItemNumber, OnHandQuantity, IsQuantityInitialized, DailySalesRate, BalanceUpdatedAt, LastMovementAt)
                    VALUES (@branch, @item, @number, @resulting, 1, NULL, @now, @now);

                INSERT INTO dbo.BranchStockMovements
                    (StockMovementID, BranchID, ItemID, ItemNumber, SourceType, SourceDocumentID, SourceLineID, PostingMode,
                     PreviousQuantity, QuantityDelta, ResultingQuantity, OccurredAt, CreatedAt, Origin, AppliedToBalance)
                VALUES (@id, @branch, @item, @number, @source, @transfer, @id, N'Delta',
                        @previous, @delta, @resulting, @now, @now, N'Central', 1);

                INSERT INTO dbo.StockTransferPostings
                    (PostingID, TransferID, SendRound, BranchID, ItemID, ItemNumber, SourceType, QuantityDelta, Status, CreatedAt, CreatedByUserID)
                VALUES (@id, @transfer, @round, @branch, @item, @number, @source, @delta, N'Pending', @now, @user);

                INSERT INTO @results (Seq, Previous, Resulting) VALUES (@seq, @previous, @resulting);
            END;
            SELECT Seq, Previous, Resulting FROM @results ORDER BY Seq;
            """,
            central,
            transaction);
        Id(command, "@transfer", transferId);
        command.Parameters.Add("@round", SqlDbType.Int).Value = round;
        Id(command, "@user", userId);
        command.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(plans.Select((plan, index) => new
        {
            seq = index + 1,
            branch = plan.BranchId,
            item = plan.ItemId,
            number = Limit(plan.ItemNumber, 100),
            source = plan.SourceType,
            delta = plan.QuantityDelta,
        }));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new AppliedPosting(plans[reader.GetInt32(0) - 1], reader.GetDecimal(1), reader.GetDecimal(2)));
        }

        if (results.Count != plans.Count) throw new InvalidOperationException("Transfer postings were not all applied.");
        return results;
    }

    /// <summary>بعد التثبيت على جهاز أحد الفرعين: يطبّق حركته فوراً بدل انتظار المزامنة التالية. فشله لا يُفشل العملية.</summary>
    private async Task ApplyHereAsync(SqlConnection central, PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var connectionString = connections.TryCreateBranchConnectionString();
        if (connectionString is null) return;
        try
        {
            await using var local = new SqlConnection(connectionString);
            await local.OpenAsync(cancellationToken);
            // جهاز المركز نفسه لا يطبّق حركات الفروع على قاعدته.
            if (string.Equals(local.DataSource, central.DataSource, StringComparison.OrdinalIgnoreCase)
                && string.Equals(local.Database, central.Database, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await applier.ApplyPendingAsync(local, central, actor.BranchId, cancellationToken);
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Transfer postings will be applied on the next inventory sync.");
        }
    }

    // ------------------------------------------------------------------
    // القراءات المساعدة
    // ------------------------------------------------------------------

    private static async Task<SqlConnection?> OpenFollowerCentralAsync(CancellationToken cancellationToken)
    {
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not { } route) return null;
        var connection = new SqlConnection(route.ConnectionString);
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

    private async Task<SqlConnection> OpenCentralAsync(CancellationToken cancellationToken)
    {
        // الحاسوب التابع: قاعدة هذا الطلب هي المركز نفسه، فالتحويل يُكتب عليه مباشرة باسم فرع الجهاز.
        var central = await OpenFollowerCentralAsync(cancellationToken)
            ?? await counting.OpenCentralAsync(cancellationToken)
            ?? throw new TransferException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        try
        {
            // الفحص مرة واحدة لكل قاعدة مركز: الجداول لا تختفي بعد الترحيل، وكل ذهاب إلى المركز له ثمن.
            var key = central.DataSource + "|" + central.Database;
            if (ReadyCentrals.ContainsKey(key)) return central;
            await using var check = new SqlCommand("SELECT OBJECT_ID(N'dbo.StockTransferPostings', N'U');", central);
            if (await check.ExecuteScalarAsync(cancellationToken) is null or DBNull)
            {
                throw new TransferException(CentralNotUpdated, StatusCodes.Status503ServiceUnavailable);
            }

            ReadyCentrals[key] = true;
            return central;
        }
        catch
        {
            await central.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// للتثبيت والاستلام، في ذهاب واحد إلى المركز داخل المعاملة: رأس التحويل مقفولاً، الفروع النشطة، الأسطر،
    /// إعداد تأكيد الاستلام، وأرقام أصناف المالك.
    /// </summary>
    private static async Task<(Header Header, Dictionary<Guid, string> Branches, List<LineRow> Lines, bool RequiresReceipt, Dictionary<Guid, (string Number, string? Name)> Owners)>
        LoadForPostingAsync(SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, Guid transferId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
             SELECT TransferID, TransferNumber, BusinessID, FromBranchID, ToBranchID, Status, RequiresReceipt, SendRound, ToPosNumber, ToPosName
             FROM dbo.StockTransfers WITH (UPDLOCK, HOLDLOCK)
             WHERE TransferID = @id AND BusinessID = @business;
             {BranchesSql}
             SELECT LineID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, OwnerItemID, OwnerFactor, ReceivedQuantity
             FROM dbo.StockTransferLines WHERE TransferID = @id ORDER BY LineNumber;
             SELECT RequireReceipt FROM dbo.StockTransferSettings WHERE BusinessID = @business;
             SELECT ItemID, ItemNumber, ItemName FROM dbo.Items
             WHERE ItemID IN (SELECT OwnerItemID FROM dbo.StockTransferLines WHERE TransferID = @id);
             """,
            central,
            transaction);
        Id(command, "@id", transferId);
        Id(command, "@business", actor.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new TransferException(NotFound, StatusCodes.Status404NotFound);
        var header = new Header(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4),
            reader.GetString(5), reader.GetBoolean(6), reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8), NullableString(reader, 9));
        await reader.NextResultAsync(cancellationToken);
        var branches = new Dictionary<Guid, string>();
        while (await reader.ReadAsync(cancellationToken)) branches[reader.GetGuid(0)] = reader.GetString(1);
        await reader.NextResultAsync(cancellationToken);
        var lines = new List<LineRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new LineRow(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetString(3), NullableString(reader, 4),
                reader.GetDecimal(5), reader.GetGuid(6), reader.GetDecimal(7), reader.IsDBNull(8) ? null : reader.GetDecimal(8)));
        }

        await reader.NextResultAsync(cancellationToken);
        var requires = await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) && reader.GetBoolean(0);
        await reader.NextResultAsync(cancellationToken);
        var owners = new Dictionary<Guid, (string Number, string? Name)>();
        while (await reader.ReadAsync(cancellationToken)) owners[reader.GetGuid(0)] = (reader.GetString(1), NullableString(reader, 2));
        return (header, branches, lines, requires, owners);
    }

    private static async Task<Header> LockAsync(SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, Guid transferId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TransferID, TransferNumber, BusinessID, FromBranchID, ToBranchID, Status, RequiresReceipt, SendRound, ToPosNumber, ToPosName
            FROM dbo.StockTransfers WITH (UPDLOCK, HOLDLOCK)
            WHERE TransferID = @id AND BusinessID = @business;
            """,
            central,
            transaction);
        Id(command, "@id", transferId);
        Id(command, "@business", actor.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new TransferException(NotFound, StatusCodes.Status404NotFound);
        return new Header(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4),
            reader.GetString(5), reader.GetBoolean(6), reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8), NullableString(reader, 9));
    }

    private static async Task<List<LineRow>> LinesAsync(SqlConnection central, SqlTransaction? transaction, Guid transferId, CancellationToken cancellationToken)
    {
        var lines = new List<LineRow>();
        await using var command = new SqlCommand(
            """
            SELECT LineID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, OwnerItemID, OwnerFactor, ReceivedQuantity
            FROM dbo.StockTransferLines WHERE TransferID = @id ORDER BY LineNumber;
            """,
            central,
            transaction);
        Id(command, "@id", transferId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new LineRow(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetString(3), NullableString(reader, 4),
                reader.GetDecimal(5), reader.GetGuid(6), reader.GetDecimal(7), reader.IsDBNull(8) ? null : reader.GetDecimal(8)));
        }

        return lines;
    }

    private static async Task<Dictionary<Guid, (decimal? FromBefore, decimal? FromAfter, decimal? ToBefore, decimal? ToAfter)>> StoredAsync(
        SqlConnection central, SqlTransaction? transaction, Guid transferId, CancellationToken cancellationToken)
    {
        var stored = new Dictionary<Guid, (decimal?, decimal?, decimal?, decimal?)>();
        await using var command = new SqlCommand(
            "SELECT LineID, FromBefore, FromAfter, ToBefore, ToAfter FROM dbo.StockTransferLines WHERE TransferID = @id;",
            central,
            transaction);
        Id(command, "@id", transferId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            stored[reader.GetGuid(0)] = (NullableDecimal(reader, 1), NullableDecimal(reader, 2), NullableDecimal(reader, 3), NullableDecimal(reader, 4));
        }

        return stored;
    }

    private static TransferLineState State(LineRow line, IReadOnlyDictionary<Guid, (string Number, string? Name)> owners) =>
        new(line.LineId, line.OwnerItemId, owners.TryGetValue(line.OwnerItemId, out var owner) ? owner.Number : line.ItemNumber,
            line.OwnerFactor, line.Quantity, line.ReceivedQuantity);

    /// <summary>
    /// نقاط البيع النشطة في فروع المنشأة: سجل نقاط المركز (نقاط البيع، لا قواعد المزامنة) ومحطات الفروع المنسوخة للمركز
    /// (محطات الأجهزة التابعة 100000+رقم تظهر من السجل برقمها الحقيقي).
    /// </summary>
    private static async Task<List<PointRow>> PointsAsync(SqlConnection central, SqlTransaction? transaction, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT registry.BranchID, registry.PosNumber, registry.PosName
            FROM dbo.CentralPosRegistry AS registry
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
            WHERE registry.Status = N'Active' AND registry.PointType = N'Sales'
              AND branch.IsActive = 1 AND branch.BusinessID = @business;
            SELECT station.BranchID, station.StationNumber, station.StationName
            FROM dbo.POSStations AS station
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = station.BranchID
            WHERE station.IsActive = 1 AND station.StationNumber > 0 AND station.StationNumber < @followerBase
              AND branch.IsActive = 1 AND branch.BusinessID = @business;
            """,
            central,
            transaction);
        Id(command, "@business", businessId);
        command.Parameters.Add("@followerBase", SqlDbType.Int).Value = XtraPOS.Api.CentralHost.CentralFollowerRoute.StationNumberBase;
        var points = new List<PointRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        do
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var point = new PointRow(reader.GetGuid(0), reader.GetInt32(1), NullableString(reader, 2) ?? "");
                if (!points.Any(known => known.BranchId == point.BranchId && known.PosNumber == point.PosNumber)) points.Add(point);
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        return points
            .Select(point => point with { PosName = string.IsNullOrWhiteSpace(point.PosName) ? $"نقطة {point.PosNumber}" : point.PosName.Trim() })
            .OrderBy(point => point.PosNumber)
            .ToList();
    }

    /// <summary>
    /// رقم نقطة هذا الجهاز: النقطة التابعة من ربطها، وحاسوب الفرع من محطته في قاعدة الفرع. صفر = غير معروف (لا يستلم تحويلاً لنقطة).
    /// </summary>
    private async Task<int> ActorPosAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is { } route) return route.PosNumber;
        var connectionString = connections.TryCreateBranchConnectionString();
        if (connectionString is null) return 0;
        try
        {
            await using var local = new SqlConnection(connectionString);
            await local.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                "SELECT StationNumber FROM dbo.POSStations WHERE StationID = @station;",
                local);
            Id(command, "@station", actor.StationId);
            return await command.ExecuteScalarAsync(cancellationToken) is int number
                ? XtraPOS.Api.Sales.CashTransferService.PointNumber(number)
                : 0;
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Could not read this device's POS number for stock transfer receipt.");
            return 0;
        }
    }

    private const string BranchesSql =
        """
        SELECT BranchID, BranchName FROM dbo.Branches
        WHERE BusinessID = @business AND IsActive = 1
        ORDER BY BranchName;
        """;

    private const string LinksSql =
        """
        SELECT ItemID, InternalUnitItemID, UnitsPerPackage
        FROM dbo.ItemUnits
        WHERE IsActive = 1 AND InternalUnitItemID IS NOT NULL AND InternalUnitItemID <> ItemID AND UnitsPerPackage > 0;
        """;

    private static async Task<bool> RequireReceiptAsync(SqlConnection central, SqlTransaction? transaction, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT RequireReceipt FROM dbo.StockTransferSettings WHERE BusinessID = @business;", central, transaction);
        Id(command, "@business", businessId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<List<StockUnitLink>> LinksAsync(SqlConnection central, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var links = new List<StockUnitLink>();
        await using var command = new SqlCommand(LinksSql, central, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
        }

        return links;
    }

    private static async Task<Dictionary<Guid, (string Number, string? Name)>> ItemsAsync(
        SqlConnection central, SqlTransaction? transaction, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken, bool activeOnly = true)
    {
        var items = new Dictionary<Guid, (string, string?)>();
        if (ids.Count == 0) return items;
        await using var command = new SqlCommand(
            $"""
             SELECT ItemID, ItemNumber, ItemName FROM dbo.Items
             WHERE ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','))
             {(activeOnly ? "AND IsActive = 1" : "")};
             """,
            central,
            transaction);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", ids);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items[reader.GetGuid(0)] = (reader.GetString(1), NullableString(reader, 2));
        }

        return items;
    }

    /// <summary>رصيد مالك المخزون في فرع على المركز. صف غير موجود أو رصيد مجهول = صفر.</summary>
    private static async Task<Dictionary<Guid, decimal>> SnapshotQuantitiesAsync(
        SqlConnection central, SqlTransaction? transaction, Guid branchId, IEnumerable<Guid> owners, CancellationToken cancellationToken)
    {
        var ids = owners.Distinct().ToList();
        var quantities = new Dictionary<Guid, decimal>();
        if (ids.Count == 0 || branchId == Guid.Empty) return quantities;
        await using var command = new SqlCommand(
            """
            SELECT ItemID, ISNULL(CASE WHEN IsQuantityInitialized = 1 THEN OnHandQuantity END, 0)
            FROM dbo.BranchStockSnapshots
            WHERE BranchID = @branch
              AND ItemID IN (SELECT TRY_CONVERT(uniqueidentifier, value) FROM STRING_SPLIT(@ids, N','));
            """,
            central,
            transaction);
        Id(command, "@branch", branchId);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", ids);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            quantities[reader.GetGuid(0)] = reader.GetDecimal(1);
        }

        return quantities;
    }

    private static string? Limit(string? value, int length) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= length ? value : value[..length];

    private static string? NullableString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static decimal? NullableDecimal(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static void Id(SqlCommand command, string name, Guid value) =>
        command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = value;

    private static void Text(SqlCommand command, string name, string? value, int size) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;

    private static void Quantity(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 18;
        parameter.Scale = 4;
        parameter.Value = value;
    }

    private static void NullableQuantity(SqlCommand command, string name, decimal? value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 18;
        parameter.Scale = 4;
        parameter.Value = (object?)value ?? DBNull.Value;
    }

    private static void Factor(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 18;
        parameter.Scale = 6;
        parameter.Value = value;
    }
}
