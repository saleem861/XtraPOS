using System.Data;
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

    // ------------------------------------------------------------------
    // العقود
    // ------------------------------------------------------------------

    public sealed class SaveRequest
    {
        public Guid? TransferId { get; set; }
        public Guid? FromBranchId { get; set; }
        public Guid? ToBranchId { get; set; }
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
        int SendRound);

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
        return new
        {
            currentBranchId = actor.BranchId,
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
        CancellationToken cancellationToken)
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
            filters.Add("transfer.ToBranchID = @current AND transfer.Status = N'InTransit'");
            Id(command, "@current", actor.BranchId);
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
                     WHERE posting.TransferID = transfer.TransferID AND posting.Status <> N'Applied') AS Waiting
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

    public async Task<object> SaveAsync(PosDeviceContext actor, SaveRequest request, bool isAdmin, CancellationToken cancellationToken)
    {
        var fromBranch = request.FromBranchId ?? Guid.Empty;
        var toBranch = request.ToBranchId ?? Guid.Empty;
        TransferRules.CheckBranches(fromBranch, toBranch);
        var lines = TransferRules.CleanLines((request.Lines ?? []).Select(line => new TransferLineInput(line.ItemId ?? Guid.Empty, line.Quantity ?? 0m)));
        var notes = TransferRules.CleanNotes(request.Notes);

        await using var central = await OpenCentralAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        Guid transferId;
        try
        {
            var branches = await BranchesAsync(central, transaction, actor.BusinessId, cancellationToken);
            if (!branches.ContainsKey(fromBranch)) throw new TransferException("الفرع المرسِل غير موجود أو غير نشط.");
            if (!branches.ContainsKey(toBranch)) throw new TransferException("الفرع المستلِم غير موجود أو غير نشط.");

            var links = await LinksAsync(central, transaction, cancellationToken);
            var items = await ItemsAsync(central, transaction, lines.Select(line => line.ItemId).ToList(), cancellationToken);
            var resolved = new List<(TransferLineInput Line, (string Number, string? Name) Item, StockOwnerResolution Owner)>();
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

                resolved.Add((line, item, owner));
            }

            if (request.TransferId is Guid existingId && existingId != Guid.Empty)
            {
                var header = await LockAsync(central, transaction, actor, existingId, cancellationToken);
                if (header.Status != TransferStatuses.Draft) throw new TransferException("التحويل مثبّت. ألغِ تثبيته أولاً لتعديله.", StatusCodes.Status409Conflict);
                transferId = header.TransferId;
                await using var update = new SqlCommand(
                    """
                    UPDATE dbo.StockTransfers
                    SET FromBranchID = @from, ToBranchID = @to, Notes = @notes, UpdatedAt = SYSUTCDATETIME()
                    WHERE TransferID = @id;
                    DELETE FROM dbo.StockTransferLines WHERE TransferID = @id;
                    """,
                    central,
                    transaction);
                Id(update, "@id", transferId);
                Id(update, "@from", fromBranch);
                Id(update, "@to", toBranch);
                Text(update, "@notes", notes, TransferRules.MaxNotes);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                transferId = Guid.NewGuid();
                await using var insert = new SqlCommand(
                    """
                    DECLARE @number int = ISNULL((SELECT MAX(TransferNumber) FROM dbo.StockTransfers WITH (UPDLOCK, HOLDLOCK)
                                                  WHERE BusinessID = @business), 0) + 1;
                    INSERT INTO dbo.StockTransfers
                        (TransferID, BusinessID, TransferNumber, FromBranchID, ToBranchID, Status, Notes, CreatedByUserID, CreatedByName)
                    VALUES (@id, @business, @number, @from, @to, N'Draft', @notes, @user, @userName);
                    """,
                    central,
                    transaction);
                Id(insert, "@id", transferId);
                Id(insert, "@business", actor.BusinessId);
                Id(insert, "@from", fromBranch);
                Id(insert, "@to", toBranch);
                Text(insert, "@notes", notes, TransferRules.MaxNotes);
                Id(insert, "@user", actor.UserId);
                Text(insert, "@userName", Limit(actor.DisplayName, 200), 200);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            var number = 0;
            foreach (var (line, item, owner) in resolved)
            {
                await using var insertLine = new SqlCommand(
                    """
                    INSERT INTO dbo.StockTransferLines
                        (LineID, TransferID, LineNumber, ItemID, ItemNumber, ItemName, Quantity, OwnerItemID, OwnerFactor)
                    VALUES (NEWID(), @transfer, @number, @item, @itemNumber, @itemName, @quantity, @owner, @factor);
                    """,
                    central,
                    transaction);
                Id(insertLine, "@transfer", transferId);
                insertLine.Parameters.Add("@number", SqlDbType.Int).Value = ++number;
                Id(insertLine, "@item", line.ItemId);
                Text(insertLine, "@itemNumber", item.Number, 100);
                Text(insertLine, "@itemName", Limit(item.Name, 500), 500);
                Quantity(insertLine, "@quantity", line.Quantity);
                Id(insertLine, "@owner", owner.StockOwnerItemId);
                Factor(insertLine, "@factor", owner.BaseQuantityFactor);
                await insertLine.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var totals = new SqlCommand(
                """
                UPDATE dbo.StockTransfers
                SET TotalQuantity = ISNULL((SELECT SUM(Quantity) FROM dbo.StockTransferLines WHERE TransferID = @id), 0),
                    LineCount = (SELECT COUNT(*) FROM dbo.StockTransferLines WHERE TransferID = @id)
                WHERE TransferID = @id;
                """,
                central,
                transaction))
            {
                Id(totals, "@id", transferId);
                await totals.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }

        return await DetailAsync(central, null, actor, transferId, isAdmin, cancellationToken);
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
                var header = await LockAsync(central, transaction, actor, transferId, cancellationToken);
                if (header.Status != TransferStatuses.Draft) throw new TransferException("التحويل مثبّت مسبقاً.", StatusCodes.Status409Conflict);
                var branches = await BranchesAsync(central, transaction, actor.BusinessId, cancellationToken);
                if (!branches.ContainsKey(header.FromBranchId) || !branches.ContainsKey(header.ToBranchId))
                {
                    throw new TransferException("أحد الفرعين لم يعد نشطاً.");
                }

                var lines = await LinesAsync(central, transaction, transferId, cancellationToken);
                if (lines.Count == 0) throw new TransferException("أضف صنفاً واحداً على الأقل.");
                var requires = await RequireReceiptAsync(central, transaction, actor.BusinessId, cancellationToken);
                var round = header.SendRound + 1;
                var numbers = await OwnerNumbersAsync(central, transaction, lines, cancellationToken);
                var states = lines.Select(line => State(line, numbers)).ToList();
                var plans = TransferRules.PlanSend(header.FromBranchId, header.ToBranchId, states, requires);
                var results = await ApplyAsync(central, transaction, header.TransferId, round, plans, actor.UserId, cancellationToken);
                foreach (var line in lines)
                {
                    var outResult = results.Single(result => result.Plan.LineId == line.LineId && result.Plan.SourceType == StockSourceTypes.TransferOut);
                    var inResult = results.SingleOrDefault(result => result.Plan.LineId == line.LineId && result.Plan.SourceType == StockSourceTypes.TransferIn);
                    await using var update = new SqlCommand(
                        """
                        UPDATE dbo.StockTransferLines
                        SET FromBefore = @fromBefore, FromAfter = @fromAfter,
                            ToBefore = @toBefore, ToAfter = @toAfter, ReceivedQuantity = @received
                        WHERE LineID = @line;
                        """,
                        central,
                        transaction);
                    Id(update, "@line", line.LineId);
                    NullableQuantity(update, "@fromBefore", TransferRules.SellableQuantity(outResult.Previous, line.OwnerFactor));
                    NullableQuantity(update, "@fromAfter", TransferRules.SellableQuantity(outResult.Resulting, line.OwnerFactor));
                    NullableQuantity(update, "@toBefore", inResult is null ? null : TransferRules.SellableQuantity(inResult.Previous, line.OwnerFactor));
                    NullableQuantity(update, "@toAfter", inResult is null ? null : TransferRules.SellableQuantity(inResult.Resulting, line.OwnerFactor));
                    NullableQuantity(update, "@received", requires ? null : line.Quantity);
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var header2 = new SqlCommand(
                    """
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
                var header = await LockAsync(central, transaction, actor, transferId, cancellationToken);
                if (header.Status != TransferStatuses.InTransit) throw new TransferException("التحويل ليس بانتظار الاستلام.", StatusCodes.Status409Conflict);
                if (header.ToBranchId != actor.BranchId && !isAdmin)
                {
                    throw new TransferException("الاستلام من جهاز في الفرع المستلِم، أو بواسطة المدير.", StatusCodes.Status403Forbidden);
                }

                var lines = await LinesAsync(central, transaction, transferId, cancellationToken);
                var numbers = await OwnerNumbersAsync(central, transaction, lines, cancellationToken);
                var received = TransferRules.CleanReceived(
                    lines.Select(line => State(line, numbers)),
                    (request.Lines ?? []).Where(line => line.ReceivedQuantity is not null).Select(line => (line.LineId, line.ReceivedQuantity!.Value)));
                var states = lines.Select(line => State(line, numbers) with { ReceivedQuantity = received[line.LineId] }).ToList();
                var plans = TransferRules.PlanReceive(header.ToBranchId, states);
                var results = await ApplyAsync(central, transaction, header.TransferId, header.SendRound, plans, actor.UserId, cancellationToken);
                foreach (var line in lines)
                {
                    var result = results.SingleOrDefault(candidate => candidate.Plan.LineId == line.LineId);
                    await using var update = new SqlCommand(
                        """
                        DECLARE @current decimal(18, 4) = ISNULL((SELECT CASE WHEN IsQuantityInitialized = 1 THEN OnHandQuantity END
                                                                  FROM dbo.BranchStockSnapshots WHERE BranchID = @branch AND ItemID = @owner), 0);
                        UPDATE dbo.StockTransferLines
                        SET ReceivedQuantity = @received,
                            ToBefore = COALESCE(@toBefore, ROUND(@current / OwnerFactor, 4)),
                            ToAfter = COALESCE(@toAfter, ROUND(@current / OwnerFactor, 4))
                        WHERE LineID = @line;
                        """,
                        central,
                        transaction);
                    Id(update, "@line", line.LineId);
                    Id(update, "@branch", header.ToBranchId);
                    Id(update, "@owner", line.OwnerItemId);
                    Quantity(update, "@received", received[line.LineId]);
                    NullableQuantity(update, "@toBefore", result is null ? null : TransferRules.SellableQuantity(result.Previous, line.OwnerFactor));
                    NullableQuantity(update, "@toAfter", result is null ? null : TransferRules.SellableQuantity(result.Resulting, line.OwnerFactor));
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var close = new SqlCommand(
                    """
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

    // ------------------------------------------------------------------
    // التفاصيل
    // ------------------------------------------------------------------

    private async Task<object> DetailAsync(SqlConnection central, SqlTransaction? transaction, PosDeviceContext actor, Guid transferId, bool isAdmin, CancellationToken cancellationToken)
    {
        object? header = null;
        Guid fromBranch = Guid.Empty;
        Guid toBranch = Guid.Empty;
        string status = TransferStatuses.Draft;
        await using (var command = new SqlCommand(
            """
            SELECT transfer.TransferID, transfer.TransferNumber, transfer.FromBranchID, fromBranch.BranchName,
                   transfer.ToBranchID, toBranch.BranchName, transfer.Status, transfer.RequiresReceipt, transfer.Notes,
                   transfer.TotalQuantity, transfer.LineCount, transfer.HasDifference, transfer.SendRound,
                   transfer.CreatedAt, transfer.CreatedByName, transfer.SentAt, transfer.SentByName,
                   transfer.ReceivedAt, transfer.ReceivedByName,
                   (SELECT COUNT(*) FROM dbo.StockTransferPostings AS posting
                    WHERE posting.TransferID = transfer.TransferID AND posting.Status = N'Pending'),
                   (SELECT TOP (1) posting.Message FROM dbo.StockTransferPostings AS posting
                    WHERE posting.TransferID = transfer.TransferID AND posting.Status = N'Failed' ORDER BY posting.AppliedAt DESC)
            FROM dbo.StockTransfers AS transfer
            LEFT JOIN dbo.Branches AS fromBranch ON fromBranch.BranchID = transfer.FromBranchID
            LEFT JOIN dbo.Branches AS toBranch ON toBranch.BranchID = transfer.ToBranchID
            WHERE transfer.TransferID = @id AND transfer.BusinessID = @business;
            """,
            central,
            transaction))
        {
            Id(command, "@id", transferId);
            Id(command, "@business", actor.BusinessId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new TransferException(NotFound, StatusCodes.Status404NotFound);
            fromBranch = reader.GetGuid(2);
            toBranch = reader.GetGuid(4);
            status = reader.GetString(6);
            var requires = reader.GetBoolean(7);
            header = new
            {
                transferId = reader.GetGuid(0),
                transferNumber = reader.GetInt32(1),
                fromBranchId = fromBranch,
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
                canReceive = status == TransferStatuses.InTransit && (toBranch == actor.BranchId || isAdmin),
            };
        }

        var lines = await LinesAsync(central, transaction, transferId, cancellationToken);
        var owners = lines.Select(line => line.OwnerItemId).Distinct().ToList();
        var fromQuantities = await SnapshotQuantitiesAsync(central, transaction, fromBranch, owners, cancellationToken);
        var toQuantities = await SnapshotQuantitiesAsync(central, transaction, toBranch, owners, cancellationToken);
        var ownerNames = await ItemsAsync(central, transaction, owners, cancellationToken, activeOnly: false);
        var stored = await StoredAsync(central, transaction, transferId, cancellationToken);
        return new
        {
            transfer = header,
            lines = lines.Select(line =>
            {
                stored.TryGetValue(line.LineId, out var before);
                ownerNames.TryGetValue(line.OwnerItemId, out var owner);
                return new
                {
                    lineId = line.LineId,
                    lineNumber = line.LineNumber,
                    itemId = line.ItemId,
                    itemNumber = line.ItemNumber,
                    itemName = line.ItemName ?? "",
                    quantity = line.Quantity,
                    receivedQuantity = line.ReceivedQuantity,
                    unitsPerItem = line.OwnerFactor,
                    ownerItemNumber = owner.Number ?? "",
                    ownerItemName = owner.Name ?? "",
                    fromQuantity = TransferRules.SellableQuantity(fromQuantities.GetValueOrDefault(line.OwnerItemId), line.OwnerFactor),
                    toQuantity = TransferRules.SellableQuantity(toQuantities.GetValueOrDefault(line.OwnerItemId), line.OwnerFactor),
                    fromBefore = before.FromBefore,
                    fromAfter = before.FromAfter,
                    toBefore = before.ToBefore,
                    toAfter = before.ToAfter,
                };
            }),
        };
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
        foreach (var plan in plans)
        {
            await using var command = new SqlCommand(
                """
                DECLARE @now datetime2(0) = SYSUTCDATETIME();
                DECLARE @previous decimal(18, 4) = ISNULL((
                    SELECT CASE WHEN IsQuantityInitialized = 1 THEN OnHandQuantity END
                    FROM dbo.BranchStockSnapshots WITH (UPDLOCK, HOLDLOCK)
                    WHERE BranchID = @branch AND ItemID = @item), 0);
                DECLARE @resulting decimal(18, 4) = @previous + @delta;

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

                SELECT @previous, @resulting;
                """,
                central,
                transaction);
            Id(command, "@id", Guid.NewGuid());
            Id(command, "@transfer", transferId);
            command.Parameters.Add("@round", SqlDbType.Int).Value = round;
            Id(command, "@branch", plan.BranchId);
            Id(command, "@item", plan.ItemId);
            Text(command, "@number", plan.ItemNumber, 100);
            Text(command, "@source", plan.SourceType, 40);
            Quantity(command, "@delta", plan.QuantityDelta);
            Id(command, "@user", userId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            results.Add(new AppliedPosting(plan, reader.GetDecimal(0), reader.GetDecimal(1)));
        }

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
            await using var check = new SqlCommand("SELECT OBJECT_ID(N'dbo.StockTransferPostings', N'U');", central);
            if (await check.ExecuteScalarAsync(cancellationToken) is null or DBNull)
            {
                throw new TransferException(CentralNotUpdated, StatusCodes.Status503ServiceUnavailable);
            }

            return central;
        }
        catch
        {
            await central.DisposeAsync();
            throw;
        }
    }

    private static async Task<Header> LockAsync(SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, Guid transferId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TransferID, TransferNumber, BusinessID, FromBranchID, ToBranchID, Status, RequiresReceipt, SendRound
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
            reader.GetString(5), reader.GetBoolean(6), reader.GetInt32(7));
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

    private static Task<Dictionary<Guid, (string Number, string? Name)>> OwnerNumbersAsync(
        SqlConnection central, SqlTransaction transaction, IReadOnlyList<LineRow> lines, CancellationToken cancellationToken) =>
        ItemsAsync(central, transaction, lines.Select(line => line.OwnerItemId).Distinct().ToList(), cancellationToken, activeOnly: false);

    private static async Task<Dictionary<Guid, string>> BranchesAsync(SqlConnection central, SqlTransaction? transaction, Guid businessId, CancellationToken cancellationToken)
    {
        var branches = new Dictionary<Guid, string>();
        await using var command = new SqlCommand(
            """
            SELECT BranchID, BranchName FROM dbo.Branches
            WHERE BusinessID = @business AND IsActive = 1
            ORDER BY BranchName;
            """,
            central,
            transaction);
        Id(command, "@business", businessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            branches[reader.GetGuid(0)] = reader.GetString(1);
        }

        return branches;
    }

    private static async Task<bool> RequireReceiptAsync(SqlConnection central, SqlTransaction? transaction, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT RequireReceipt FROM dbo.StockTransferSettings WHERE BusinessID = @business;", central, transaction);
        Id(command, "@business", businessId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<List<StockUnitLink>> LinksAsync(SqlConnection central, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var links = new List<StockUnitLink>();
        await using var command = new SqlCommand(
            """
            SELECT ItemID, InternalUnitItemID, UnitsPerPackage
            FROM dbo.ItemUnits
            WHERE IsActive = 1 AND InternalUnitItemID IS NOT NULL AND InternalUnitItemID <> ItemID AND UnitsPerPackage > 0;
            """,
            central,
            transaction);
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
