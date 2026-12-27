using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Operations;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Sales;

public sealed class CashDrawerException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class CashDrawerService(SqlConnectionFactory connections, SyncEndpointStore endpoints, CashSessionService sessions)
{
    public async Task SynchronizeAsync(CancellationToken cancellationToken)
    {
        await PullDenominationsAsync(cancellationToken);
        await RelayPendingAsync(cancellationToken);
    }

    public async Task<object> ContextAsync(
        PosDeviceContext actor,
        CancellationToken cancellationToken,
        object? transfers = null,
        bool expensesEnabled = false,
        bool showExpected = false,
        bool budgetsEnabled = false)
    {
        await using var connection = await OpenLocalAsync(cancellationToken);
        var denominations = await ReadDenominationsAsync(connection, null, activeOnly: true, cancellationToken);
        if (denominations.Count == 0)
        {
            // أول فتح فقط: الفئات غير موجودة محلياً بعد. غير ذلك يسحبها عامل المزامنة فلا ينتظر الشاشة اتصال المركز.
            await PullDenominationsAsync(cancellationToken);
            denominations = await ReadDenominationsAsync(connection, null, activeOnly: true, cancellationToken);
        }

        // «نقد ووصولات» (المالك 20 ديسمبر 2026): خانة «بطاقات ووصولات» في العد دائماً، ولها رصيد متوقع منفصل.
        const bool cardsEnabled = true;
        // No manual shift start in the POS: the device's cash session is opened implicitly.
        await sessions.EnsureOpenAsync(actor, cancellationToken);
        decimal? expected = null;
        decimal? expectedCash = null;
        decimal? expectedReceipts = null;
        if (showExpected)
        {
            // المدير يرى قيمة الجرار المتوقعة (نقد ووصولات)؛ الكاشير يعد دون أن يراها.
            var cash = await sessions.PreviewExpectedCashAsync(actor, cancellationToken);
            if (cash is not null)
            {
                var receipts = await sessions.SumReceiptsAsync(actor, cancellationToken);
                expected = CashDrawerRules.Expected(cash.Value, receipts, cardsEnabled);
                expectedCash = cash.Value;
                expectedReceipts = receipts;
            }
        }

        return new
        {
            expected,
            expectedCash,
            expectedReceipts,
            expensesEnabled,
            budgetsEnabled,
            shiftOpen = true,
            attempt = 1,
            parentCountId = (Guid?)null,
            denominations,
            cardsEnabled,
            transfers,
        };
    }

    public async Task<object> SubmitAsync(
        PosDeviceContext actor,
        Guid? parentCountId,
        IReadOnlyList<(Guid DenominationId, int Quantity)> lines,
        string? justification,
        CancellationToken cancellationToken,
        decimal deferredAmount = 0m,
        decimal cardAmount = 0m,
        bool finish = true,
        string? countType = null)
    {
        var type = CashDrawerRules.CountType(countType);
        var deferred = CashDrawerRules.Deferred(deferredAmount);
        await PullDenominationsAsync(cancellationToken);
        await sessions.EnsureOpenAsync(actor, cancellationToken);
        var expectedCash = await sessions.PreviewExpectedCashAsync(actor, cancellationToken);
        if (expectedCash is null)
        {
            throw new CashDrawerException("افتح الوردية قبل جرد الجرار.", StatusCodes.Status409Conflict);
        }

        await using var connection = await OpenLocalAsync(cancellationToken);
        // فئة البطاقات: دفعات البطاقة تُعامل كأنها نقد، فتدخل في المتوقع ويُدخل الكاشير مجموعها في العد.
        // «نقد ووصولات»: الخانة دائماً، والمتوقع = نقد + بطاقات ووصولات (لكل منهما رصيده).
        const bool cardsEnabled = true;
        var card = CashDrawerRules.Card(cardAmount, cardsEnabled);
        var expectedReceipts = await sessions.SumReceiptsAsync(actor, cancellationToken);
        decimal? expected = CashDrawerRules.Expected(expectedCash.Value, expectedReceipts, cardsEnabled);
        var denominations = await ReadDenominationsAsync(connection, null, activeOnly: true, cancellationToken);
        var quantities = new Dictionary<Guid, int>();
        foreach (var line in lines)
        {
            if (line.Quantity < 0)
            {
                throw new CashDrawerException("الكمية لا تكون أقل من صفر.", StatusCodes.Status400BadRequest);
            }

            if (denominations.All(item => item.DenominationId != line.DenominationId))
            {
                throw new CashDrawerException("فئة النقد غير متاحة للجرد.", StatusCodes.Status400BadRequest);
            }

            quantities[line.DenominationId] = line.Quantity;
        }

        decimal counted = 0m;
        foreach (var denomination in denominations)
        {
            quantities.TryGetValue(denomination.DenominationId, out var quantity);
            counted += decimal.Round(quantity * denomination.UnitValue, 4, MidpointRounding.AwayFromZero);
        }

        // المبلغ المؤجل (ورقة) يُدخل بقيمته ويدخل في المجموع المعدود.
        counted += deferred;
        counted += card;

        var difference = CashDrawerRules.Difference(counted, expected.Value);
        var status = CashDrawerRules.Status(difference);
        var note = string.IsNullOrWhiteSpace(justification) ? null : justification.Trim();
        if (note is { Length: > 500 })
        {
            throw new CashDrawerException("التبرير أطول من المسموح.", StatusCodes.Status400BadRequest);
        }

        var open = await sessions.GetCurrentAsync(actor, cancellationToken)
            ?? throw new CashDrawerException("افتح الوردية قبل جرد الجرار.", StatusCodes.Status409Conflict);
        if (parentCountId is not null)
        {
            await using var parent = new SqlCommand(
                """
                SELECT CashSessionID, DeviceID, AttemptNumber, CountType
                FROM dbo.CashDrawerCounts
                WHERE CountID = @id;
                """,
                connection);
            parent.Parameters.AddWithValue("@id", parentCountId.Value);
            await using var parentReader = await parent.ExecuteReaderAsync(cancellationToken);
            if (!await parentReader.ReadAsync(cancellationToken)
                || parentReader.GetGuid(0) != open.CashSessionId
                || parentReader.GetGuid(1) != actor.DeviceId
                || parentReader.GetByte(2) != 1)
            {
                throw new CashDrawerException("العد الثاني لا يطابق العد الأول المحفوظ.", StatusCodes.Status409Conflict);
            }

            // العد الثاني من نوع العد الأول دائماً.
            type = parentReader.GetString(3);
        }

        var finalAttempt = parentCountId is not null || status == CashDrawerRules.Matched;
        // العد الثاني: يرى الكاشير أولاً المبلغ المفترض والفارق والحالة، ثم يحفظ مع تبرير اختياري.
        if (parentCountId is not null && !finish)
        {
            return new
            {
                outcome = "Review",
                attempt = 2,
                status,
                difference,
                countId = parentCountId,
                charged = false,
                counted,
                deferred,
                card,
                expected = expected.Value,
                expectedCash = expectedCash.Value,
                expectedReceipts,
                cashDifference = counted - card - expectedCash.Value,
                receiptsDifference = card - expectedReceipts,
                countType = type,
                message = "",
            };
        }

        if (finalAttempt && CashDrawerRules.NeedsJustification(status) && note is null)
        {
            // التبرير ليس إجبارياً (طلب المالك 15 ديسمبر)، والقاعدة تشترط نصاً للفارق.
            note = CashDrawerRules.NoJustification;
        }

        var countId = Guid.NewGuid();
        var attempt = parentCountId is null ? 1 : 2;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.CashDrawerCounts
            (
                CountID, BusinessID, BranchID, POSStationID, DeviceID, CountedByUserID, CashSessionID,
                ParentCountID, AttemptNumber, CountedAmount, ExpectedAmount, DifferenceAmount, Status,
                Justification, IsFinal, CountedAt, DeferredAmount, CardAmount, CountType
            )
            VALUES
            (
                @id, @business, @branch, @station, @device, @user, @session,
                @parent, @attempt, @counted, @expected, @difference, @status,
                @justification, @final, SYSUTCDATETIME(), @deferred, @card, @type
            );
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("@id", countId);
            insert.Parameters.AddWithValue("@business", actor.BusinessId);
            insert.Parameters.AddWithValue("@branch", actor.BranchId);
            insert.Parameters.AddWithValue("@station", actor.StationId);
            insert.Parameters.AddWithValue("@device", actor.DeviceId);
            insert.Parameters.AddWithValue("@user", actor.UserId);
            insert.Parameters.AddWithValue("@session", open.CashSessionId);
            insert.Parameters.AddWithValue("@parent", (object?)parentCountId ?? DBNull.Value);
            insert.Parameters.AddWithValue("@attempt", attempt);
            AddMoney(insert, "@counted", counted);
            AddMoney(insert, "@expected", expected.Value);
            AddMoney(insert, "@difference", difference);
            AddMoney(insert, "@deferred", deferred);
            AddMoney(insert, "@card", card);
            insert.Parameters.AddWithValue("@status", status);
            insert.Parameters.AddWithValue("@justification", (object?)note ?? DBNull.Value);
            insert.Parameters.AddWithValue("@final", finalAttempt);
            insert.Parameters.AddWithValue("@type", type);
            try
            {
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException exception) when (exception.Number is 2601 or 2627)
            {
                throw new CashDrawerException("تعذر حفظ الجرد. أعد فتح شاشة الجرار وابدأ العد من الأول.", StatusCodes.Status409Conflict);
            }
        }

        foreach (var denomination in denominations)
        {
            quantities.TryGetValue(denomination.DenominationId, out var quantity);
            var lineAmount = decimal.Round(quantity * denomination.UnitValue, 4, MidpointRounding.AwayFromZero);
            await using var line = new SqlCommand(
                """
                INSERT INTO dbo.CashDrawerCountLines
                (
                    CountLineID, CountID, BranchID, POSStationID, DenominationID, UnitValue, DisplayName, Quantity, LineAmount
                )
                VALUES
                (
                    @line, @count, @branch, @station, @denomination, @value, @name, @quantity, @amount
                );
                """,
                connection,
                transaction);
            line.Parameters.AddWithValue("@line", Guid.NewGuid());
            line.Parameters.AddWithValue("@count", countId);
            line.Parameters.AddWithValue("@branch", actor.BranchId);
            line.Parameters.AddWithValue("@station", actor.StationId);
            line.Parameters.AddWithValue("@denomination", denomination.DenominationId);
            AddMoney(line, "@value", denomination.UnitValue);
            line.Parameters.AddWithValue("@name", denomination.DisplayName);
            line.Parameters.AddWithValue("@quantity", quantity);
            AddMoney(line, "@amount", lineAmount);
            await line.ExecuteNonQueryAsync(cancellationToken);
        }

        var charged = finalAttempt && CashDrawerRules.ChargesEmployee(status);
        if (finalAttempt && status != CashDrawerRules.Matched)
        {
            await using var error = new SqlCommand(
                """
                INSERT INTO dbo.EmployeeCashErrors
                (
                    ErrorID, BusinessID, BranchID, POSStationID, UserID, CountID, Amount, ErrorType, Justification, OccurredAt
                )
                VALUES
                (
                    @id, @business, @branch, @station, @user, @count, @amount, @type, @justification, SYSUTCDATETIME()
                );
                """,
                connection,
                transaction);
            error.Parameters.AddWithValue("@id", Guid.NewGuid());
            error.Parameters.AddWithValue("@business", actor.BusinessId);
            error.Parameters.AddWithValue("@branch", actor.BranchId);
            error.Parameters.AddWithValue("@station", actor.StationId);
            error.Parameters.AddWithValue("@user", actor.UserId);
            error.Parameters.AddWithValue("@count", countId);
            AddMoney(error, "@amount", Math.Abs(difference));
            error.Parameters.AddWithValue("@type", status);
            error.Parameters.AddWithValue("@justification", note!);
            await error.ExecuteNonQueryAsync(cancellationToken);
        }

        await BranchOperationLog.EnqueueAsync(connection, transaction, new BranchOperationDraft(
            countId,
            "CashDrawerCount",
            countId.ToString("N"),
            attempt == 1 ? "جرد الجرار — العد الأول" : "جرد الجرار — العد الثاني",
            "CashDrawerCounts",
            countId,
            actor.BranchId,
            actor.UserId,
            actor.StationId), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var relayError = await RelayCountAsync(connection, countId, cancellationToken);
        await FinishDrawerLogAsync(connection, countId, countId, false, cancellationToken, relayError);
        return new
        {
            outcome = finalAttempt ? "Saved" : "Retry",
            attempt,
            status,
            difference,
            counted,
            deferred,
            card,
            countId,
            charged,
            expected = expected.Value,
            expectedCash = expectedCash.Value,
            expectedReceipts,
            cashDifference = counted - card - expectedCash.Value,
            receiptsDifference = card - expectedReceipts,
            countType = type,
            message = !finalAttempt
                ? "المجموع المعدود لا يطابق الرصيد المتوقع. أعد العد."
                : "تم الجرد.",
        };
    }

    public async Task<IReadOnlyList<CashDenominationRow>> DenominationsAsync(bool activeOnly, CancellationToken cancellationToken)
    {
        await PullDenominationsAsync(cancellationToken);
        await using var connection = await OpenLocalAsync(cancellationToken);
        return await ReadDenominationsAsync(connection, null, activeOnly, cancellationToken);
    }

    public async Task<CashDenominationRow> SaveDenominationAsync(
        Guid? denominationId,
        decimal unitValue,
        string displayName,
        int sortOrder,
        bool isActive,
        CancellationToken cancellationToken)
    {
        var name = displayName.Trim();
        if (unitValue <= 0m || name.Length is 0 or > 80)
        {
            throw new CashDrawerException("قيمة الفئة واسمها مطلوبان.", StatusCodes.Status400BadRequest);
        }

        await using var connection = await OpenLocalAsync(cancellationToken);
        var id = denominationId ?? Guid.NewGuid();
        if (denominationId is not null)
        {
            await using var used = new SqlCommand(
                "SELECT COUNT(*) FROM dbo.CashDrawerCountLines WHERE DenominationID = @id;",
                connection);
            used.Parameters.AddWithValue("@id", id);
            var count = Convert.ToInt32(await used.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
            await using var current = new SqlCommand(
                "SELECT UnitValue FROM dbo.CashDenominations WHERE DenominationID = @id;",
                connection);
            current.Parameters.AddWithValue("@id", id);
            var existing = await current.ExecuteScalarAsync(cancellationToken);
            if (existing is null or DBNull)
            {
                throw new CashDrawerException("الفئة غير موجودة.", StatusCodes.Status404NotFound);
            }

            var currentValue = Convert.ToDecimal(existing, System.Globalization.CultureInfo.InvariantCulture);
            if (currentValue != unitValue && count > 0)
            {
                throw new CashDrawerException("قيمة فئة مستخدمة في جرد لا تتغير. أضف فئة جديدة.", StatusCodes.Status409Conflict);
            }
        }

        await using var save = new SqlCommand(
            """
            UPDATE dbo.CashDenominations
            SET UnitValue = @value, DisplayName = @name, SortOrder = @sort, IsActive = @active, UpdatedAt = SYSUTCDATETIME()
            WHERE DenominationID = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.CashDenominations (DenominationID, UnitValue, DisplayName, SortOrder, IsActive, CreatedAt, UpdatedAt)
                VALUES (@id, @value, @name, @sort, @active, SYSUTCDATETIME(), SYSUTCDATETIME());
            """,
            connection);
        save.Parameters.AddWithValue("@id", id);
        AddMoney(save, "@value", unitValue);
        save.Parameters.AddWithValue("@name", name);
        save.Parameters.AddWithValue("@sort", sortOrder);
        save.Parameters.AddWithValue("@active", isActive);
        try
        {
            await save.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            throw new CashDrawerException("قيمة الفئة موجودة مسبقاً.", StatusCodes.Status409Conflict);
        }

        await PushDenominationAsync(connection, id, cancellationToken);
        var rows = await ReadDenominationsAsync(connection, null, activeOnly: false, cancellationToken);
        return rows.First(row => row.DenominationId == id);
    }

    public async Task<object> ReviewAsync(
        Guid? branchId,
        Guid? stationId,
        Guid? userId,
        DateTime? dateFrom,
        DateTime? dateTo,
        string? status,
        string? decision,
        int skip,
        int take,
        CancellationToken cancellationToken,
        string? countType = null,
        int? attempt = null)
    {
        await RelayPendingAsync(cancellationToken);
        var central = await OpenCentralAsync(cancellationToken);
        var connection = central ?? await OpenLocalAsync(cancellationToken);
        await using var _ = connection;
        var where = new List<string> { "1 = 1" };
        await using var command = new SqlCommand { Connection = connection };
        if (branchId is not null)
        {
            where.Add(
                """
                count.BranchID IN (
                    SELECT same.BranchID
                    FROM dbo.Branches AS chosen
                    INNER JOIN dbo.Branches AS same ON same.BranchName = chosen.BranchName
                    WHERE chosen.BranchID = @branch)
                """);
            command.Parameters.AddWithValue("@branch", branchId.Value);
        }

        if (stationId is not null)
        {
            where.Add(
                """
                count.POSStationID IN (
                    SELECT same.StationID
                    FROM dbo.POSStations AS chosen
                    INNER JOIN dbo.POSStations AS same
                        ON same.StationNumber = chosen.StationNumber AND same.StationName = chosen.StationName
                    WHERE chosen.StationID = @station)
                """);
            command.Parameters.AddWithValue("@station", stationId.Value);
        }

        if (userId is not null)
        {
            where.Add("count.CountedByUserID = @user");
            command.Parameters.AddWithValue("@user", userId.Value);
        }

        if (dateFrom is not null)
        {
            where.Add("CAST(count.CountedAt AS date) >= @from");
            command.Parameters.AddWithValue("@from", dateFrom.Value.Date);
        }

        if (dateTo is not null)
        {
            where.Add("CAST(count.CountedAt AS date) <= @to");
            command.Parameters.AddWithValue("@to", dateTo.Value.Date);
        }

        if (status is CashDrawerRules.Matched or CashDrawerRules.Shortage or CashDrawerRules.Surplus)
        {
            where.Add("count.Status = @status");
            command.Parameters.AddWithValue("@status", status);
        }

        if (countType is CashDrawerRules.Periodic or CashDrawerRules.ShiftReceive or CashDrawerRules.ShiftEnd)
        {
            where.Add("count.CountType = @type");
            command.Parameters.AddWithValue("@type", countType);
        }

        // المحاولة: 1 = العد الأول، 2 = العد الثاني، وغيرهما الكل.
        if (attempt is 1 or 2)
        {
            where.Add("count.AttemptNumber = @attempt");
            command.Parameters.AddWithValue("@attempt", attempt.Value);
        }

        if (decision == "None")
        {
            where.Add("decision.DecisionID IS NULL");
        }
        else if (decision is CashDrawerRules.KeepShortage or CashDrawerRules.KeepSurplus or CashDrawerRules.Waive)
        {
            where.Add("decision.DecisionCode = @decision");
            command.Parameters.AddWithValue("@decision", decision);
        }

        var filter = string.Join(" AND ", where);
        command.CommandText =
            $"""
             SELECT COUNT(*),
                    COALESCE(SUM(CASE WHEN count.Status = N'Shortage' AND count.IsFinal = 1 THEN ABS(count.DifferenceAmount) ELSE 0 END), 0)
             FROM dbo.CashDrawerCounts AS count
             LEFT JOIN dbo.CashDrawerDecisions AS decision ON decision.CountID = count.CountID
             WHERE {filter};
             """;
        await using var totals = await command.ExecuteReaderAsync(cancellationToken);
        await totals.ReadAsync(cancellationToken);
        var total = totals.GetInt32(0);
        var shortage = totals.GetDecimal(1);
        await totals.CloseAsync();
        command.Parameters.AddWithValue("@skip", Math.Max(0, skip));
        command.Parameters.AddWithValue("@take", Math.Clamp(take, 1, 100));
        command.CommandText =
            $"""
             SELECT count.CountID, count.CountedAt, cashier.DisplayName, branch.BranchName, station.StationNumber, station.StationName,
                    count.AttemptNumber, count.CountedAmount, count.DifferenceAmount, count.Status, count.Justification, count.IsFinal,
                    decision.DecisionCode, branch.BranchID, station.StationID, count.DeferredAmount, count.CardAmount, count.CountType
             FROM dbo.CashDrawerCounts AS count
             INNER JOIN dbo.Users AS cashier ON cashier.UserID = count.CountedByUserID
             INNER JOIN dbo.Branches AS branch ON branch.BranchID = count.BranchID
             INNER JOIN dbo.POSStations AS station ON station.StationID = count.POSStationID
             LEFT JOIN dbo.CashDrawerDecisions AS decision ON decision.CountID = count.CountID
             WHERE {filter}
             ORDER BY count.CountedAt DESC
             OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
             """;
        var rows = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new
            {
                countId = reader.GetGuid(0),
                countedAt = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                cashier = reader.GetString(2),
                branchName = reader.GetString(3),
                stationNumber = reader.GetInt32(4),
                stationName = reader.GetString(5),
                attempt = reader.GetByte(6),
                countedAmount = reader.GetDecimal(7),
                difference = reader.GetDecimal(8),
                status = reader.GetString(9),
                justification = reader.IsDBNull(10) ? null : reader.GetString(10),
                final = reader.GetBoolean(11),
                decision = reader.IsDBNull(12) ? null : reader.GetString(12),
                branchId = reader.GetGuid(13),
                stationId = reader.GetGuid(14),
                deferredAmount = reader.GetDecimal(15),
                cardAmount = reader.GetDecimal(16),
                countType = reader.GetString(17),
            });
        }

        await reader.CloseAsync();
        return new
        {
            source = central is null ? "local" : "central",
            total,
            shortageTotal = shortage,
            lines = rows,
            options = await ReviewOptionsAsync(connection, cancellationToken),
        };
    }

    public async Task<object> DetailAsync(Guid countId, CancellationToken cancellationToken)
    {
        await RelayPendingAsync(cancellationToken);
        var central = await OpenCentralAsync(cancellationToken);
        var connection = central ?? await OpenLocalAsync(cancellationToken);
        await using var _ = connection;
        var header = await ReadCountHeaderAsync(connection, countId, cancellationToken)
            ?? throw new CashDrawerException("الجرد غير موجود.", StatusCodes.Status404NotFound);
        object? parent = null;
        if (header.ParentCountId is not null)
        {
            parent = await ReadCountHeaderAsync(connection, header.ParentCountId.Value, cancellationToken);
        }

        return new { count = header, firstAttempt = parent };
    }

    public async Task<object> DecideAsync(PosDeviceContext actor, Guid countId, string decisionCode, string note, CancellationToken cancellationToken)
    {
        var text = note.Trim();
        if (text.Length is 0 or > 500)
        {
            throw new CashDrawerException("ملاحظة القرار مطلوبة.", StatusCodes.Status400BadRequest);
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        var central = await OpenCentralAsync(cancellationToken);
        var header = central is null ? null : await ReadCountHeaderAsync(central, countId, cancellationToken);
        header ??= await ReadCountHeaderAsync(local, countId, cancellationToken);
        if (header is null)
        {
            if (central is not null) await central.DisposeAsync();
            throw new CashDrawerException("الجرد غير موجود.", StatusCodes.Status404NotFound);
        }

        if (header.Attempt != 2 || !header.Final || header.Status == CashDrawerRules.Matched)
        {
            if (central is not null) await central.DisposeAsync();
            throw new CashDrawerException("القرار يُتخذ على العد الثاني فقط.", StatusCodes.Status409Conflict);
        }

        if (header.Decision is not null)
        {
            if (central is not null) await central.DisposeAsync();
            throw new CashDrawerException("قرار هذا الجرد محفوظ ولا يتغير.", StatusCodes.Status409Conflict);
        }

        if (!CashDrawerRules.DecisionMatches(header.Status, decisionCode))
        {
            if (central is not null) await central.DisposeAsync();
            throw new CashDrawerException("القرار لا يطابق نتيجة الجرد.", StatusCodes.Status400BadRequest);
        }

        var decisionId = Guid.NewGuid();
        var wroteLocal = false;
        var wroteCentral = false;
        if (await CountExistsAsync(local, countId, cancellationToken))
        {
            await InsertDecisionAsync(local, decisionId, header, actor.UserId, decisionCode, text, cancellationToken);
            await using var logTransaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken);
            await BranchOperationLog.EnqueueAsync(local, logTransaction, new BranchOperationDraft(
                decisionId,
                "CashDrawerDecision",
                countId.ToString("N"),
                "قرار جرد الجرار",
                "CashDrawerCounts",
                countId,
                header.BranchId,
                actor.UserId,
                header.StationId), cancellationToken);
            await logTransaction.CommitAsync(cancellationToken);
            wroteLocal = true;
        }

        if (central is not null)
        {
            try
            {
                if (await CountExistsAsync(central, countId, cancellationToken))
                {
                    await InsertDecisionAsync(central, decisionId, header, actor.UserId, decisionCode, text, cancellationToken);
                    wroteCentral = true;
                    if (wroteLocal)
                    {
                        await using var mark = new SqlCommand(
                            "UPDATE dbo.CashDrawerDecisions SET RelayedAt = SYSUTCDATETIME() WHERE DecisionID = @id;",
                            local);
                        mark.Parameters.AddWithValue("@id", decisionId);
                        await mark.ExecuteNonQueryAsync(cancellationToken);
                    }
                }
            }
            catch (SqlException)
            {
                // The local decision stays and the relay retries.
            }

            await central.DisposeAsync();
        }

        if (wroteLocal && XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null)
        {
            // الجهاز التابع: القرار كُتب على المركز نفسه.
            await MarkRelayedAsync(local, countId, cancellationToken);
        }
        else if (wroteLocal)
        {
            await FinishDrawerLogAsync(local, decisionId, countId, decision: true, cancellationToken);
        }
        else if (wroteCentral)
        {
            await using var logTransaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken);
            await BranchOperationLog.EnqueueAsync(local, logTransaction, new BranchOperationDraft(
                decisionId,
                "CashDrawerDecision",
                countId.ToString("N"),
                "قرار جرد الجرار",
                "CashDrawerCounts",
                countId,
                header.BranchId,
                actor.UserId,
                header.StationId), cancellationToken);
            await logTransaction.CommitAsync(cancellationToken);
            await BranchOperationLog.MarkAsync(local, null, decisionId, "Completed", "القرار محفوظ على المركز.", cancellationToken);
        }

        return new { decisionId, decision = decisionCode, note = text };
    }

    public async Task<string?> RelayLoggedAsync(CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await using var read = new SqlCommand(
            """
            SELECT TOP (1) OperationID, SourceEntityID, OperationType
            FROM dbo.BranchOperationLog
            WHERE Status NOT IN (N'Completed', N'Cancelled')
              AND OperationType IN (N'CashDrawerCount', N'CashDrawerDecision')
            ORDER BY Serial;
            """,
            local);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var operationId = reader.GetGuid(0);
        var countId = reader.GetGuid(1);
        var decision = reader.GetString(2) == "CashDrawerDecision";
        await reader.CloseAsync();
        var relayError = await RelayCountAsync(local, countId, cancellationToken);
        await FinishDrawerLogAsync(local, operationId, countId, decision, cancellationToken, relayError);
        return decision ? "CashDrawerDecision" : "CashDrawerCount";
    }

    private async Task FinishDrawerLogAsync(SqlConnection local, Guid operationId, Guid countId, bool decision, CancellationToken cancellationToken, string? relayError = null)
    {
        await using var read = new SqlCommand(
            decision
                ? "SELECT RelayedAt FROM dbo.CashDrawerDecisions WHERE DecisionID = @id;"
                : "SELECT RelayedAt FROM dbo.CashDrawerCounts WHERE CountID = @id;",
            local);
        read.Parameters.AddWithValue("@id", decision ? operationId : countId);
        var relayed = await read.ExecuteScalarAsync(cancellationToken) is DateTime;
        await BranchOperationLog.MarkAsync(
            local,
            null,
            operationId,
            relayed ? "Completed" : "Blocked",
            relayed ? "تم ترحيل الجرد إلى المركز." : relayError ?? "المركز غير متاح. سيُعاد الترحيل.",
            cancellationToken);
    }

    /// <summary>
    /// التبرير الاختياري بعد حفظ الجرد (طلب المالك 16 ديسمبر 2026): العد الثاني يُحفظ مباشرة، ثم يكتب الموظف
    /// تبريراً للفارق ويحفظه بزر منفصل. يُحدَّث الجرد وخطأ الموظف، ويُعاد ترحيله إلى المركز.
    /// </summary>
    public async Task<object> JustifyAsync(PosDeviceContext actor, Guid countId, string? justification, CancellationToken cancellationToken)
    {
        var text = justification?.Trim() ?? "";
        if (text.Length is 0 or > 500)
        {
            throw new CashDrawerException(text.Length == 0 ? "اكتب التبرير." : "التبرير أطول من المسموح.", StatusCodes.Status400BadRequest);
        }

        await using var connection = await OpenLocalAsync(cancellationToken);
        await using (var check = new SqlCommand(
            """
            SELECT count.CountedByUserID, count.IsFinal, count.Status,
                   CASE WHEN EXISTS (SELECT 1 FROM dbo.CashDrawerDecisions AS decision WHERE decision.CountID = count.CountID) THEN 1 ELSE 0 END
            FROM dbo.CashDrawerCounts AS count
            WHERE count.CountID = @id;
            """,
            connection))
        {
            check.Parameters.AddWithValue("@id", countId);
            await using var reader = await check.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new CashDrawerException("الجرد غير موجود.", StatusCodes.Status404NotFound);
            }

            if (reader.GetGuid(0) != actor.UserId)
            {
                throw new CashDrawerException("التبرير يكتبه الموظف الذي قام بالجرد.", StatusCodes.Status403Forbidden);
            }

            if (!reader.GetBoolean(1) || reader.GetString(2) == CashDrawerRules.Matched)
            {
                throw new CashDrawerException("لا يوجد فارق يحتاج تبريراً.", StatusCodes.Status409Conflict);
            }

            if (reader.GetInt32(3) == 1)
            {
                throw new CashDrawerException("صدر قرار على هذا الجرد، فلا يتغير التبرير.", StatusCodes.Status409Conflict);
            }
        }

        await using (var update = new SqlCommand(
            """
            UPDATE dbo.CashDrawerCounts SET Justification = @text, RelayedAt = NULL WHERE CountID = @id;
            UPDATE dbo.EmployeeCashErrors SET Justification = @text WHERE CountID = @id;
            """,
            connection))
        {
            update.Parameters.AddWithValue("@id", countId);
            update.Parameters.AddWithValue("@text", text);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        var relayError = await RelayCountAsync(connection, countId, cancellationToken);
        return new { countId, justification = text, relayed = relayError is null };
    }

    /// <summary>الجرد موجود على المركز مسبقاً: يُنسخ إليه التبرير إن تغيّر بعد الحفظ.</summary>
    private static async Task PushJustificationAsync(SqlConnection local, SqlConnection central, Guid countId, CancellationToken cancellationToken)
    {
        await using var read = new SqlCommand("SELECT Justification FROM dbo.CashDrawerCounts WHERE CountID = @id;", local);
        read.Parameters.AddWithValue("@id", countId);
        if (await read.ExecuteScalarAsync(cancellationToken) is not string text)
        {
            return;
        }

        await using var update = new SqlCommand(
            """
            UPDATE dbo.CashDrawerCounts SET Justification = @text WHERE CountID = @id AND (Justification IS NULL OR Justification <> @text);
            UPDATE dbo.EmployeeCashErrors SET Justification = @text WHERE CountID = @id AND Justification <> @text;
            """,
            central);
        update.Parameters.AddWithValue("@id", countId);
        update.Parameters.AddWithValue("@text", text);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> CountExistsAsync(SqlConnection connection, Guid countId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT 1 FROM dbo.CashDrawerCounts WHERE CountID = @id;", connection);
        command.Parameters.AddWithValue("@id", countId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task PullDenominationsAsync(CancellationToken cancellationToken)
    {
        var central = await OpenCentralAsync(cancellationToken);
        if (central is null)
        {
            return;
        }

        await using var _ = central;
        await using var local = await OpenLocalAsync(cancellationToken);
        var remote = await ReadDenominationsAsync(central, null, activeOnly: false, cancellationToken);
        foreach (var row in remote)
        {
            await UpsertDenominationAsync(local, row, cancellationToken);
        }

        var owned = await ReadDenominationsAsync(local, null, activeOnly: false, cancellationToken);
        foreach (var row in owned)
        {
            await UpsertDenominationAsync(central, row, cancellationToken);
        }

        try
        {
            await SyncSettingsAsync(local, central, cancellationToken);
        }
        catch (SqlException)
        {
            // المركز لم يُحدَّث بعد بجدول الإعداد: لا يوقف الجرد.
        }
    }

    /// <summary>خيار «فئة البطاقات»: هل تُعامل دفعات البطاقة كأنها نقد في جرد الجرار.</summary>
    public async Task<object> SettingsAsync(CancellationToken cancellationToken)
    {
        await PullDenominationsAsync(cancellationToken);
        await using var connection = await OpenLocalAsync(cancellationToken);
        return new { cardsEnabled = await ReadCardsEnabledAsync(connection, cancellationToken) };
    }

    public async Task<object> SaveSettingsAsync(bool cardsEnabled, CancellationToken cancellationToken)
    {
        await using var connection = await OpenLocalAsync(cancellationToken);
        await WriteSettingsAsync(connection, cardsEnabled, null, cancellationToken);
        var central = await OpenCentralAsync(cancellationToken);
        if (central is not null)
        {
            await using var _ = central;
            try
            {
                await SyncSettingsAsync(connection, central, cancellationToken);
            }
            catch (SqlException)
            {
                // المركز غير محدّث بعد: يبقى الخيار محلياً ويُرحّل في المزامنة التالية.
            }
        }

        return new { cardsEnabled = await ReadCardsEnabledAsync(connection, cancellationToken) };
    }

    private static async Task<bool> ReadCardsEnabledAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var settings = await ReadSettingsAsync(connection, cancellationToken);
        return settings?.CardsEnabled ?? false;
    }

    private static async Task<(bool CardsEnabled, DateTime UpdatedAt)?> ReadSettingsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.CashDrawerSettings', N'U') IS NOT NULL
                EXEC (N'SELECT CardsEnabled, UpdatedAt FROM dbo.CashDrawerSettings WHERE SettingsID = 1;');
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (reader.GetBoolean(0), reader.GetDateTime(1));
    }

    private static async Task WriteSettingsAsync(SqlConnection connection, bool cardsEnabled, DateTime? updatedAt, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.CashDrawerSettings', N'U') IS NULL
            BEGIN
                ;THROW 50000, N'CashDrawerSettings is missing. Update the database first.', 1;
            END;
            DECLARE @at datetime2(3) = COALESCE(@updated, SYSUTCDATETIME());
            EXEC sp_executesql
                N'UPDATE dbo.CashDrawerSettings SET CardsEnabled = @cards, UpdatedAt = @at WHERE SettingsID = 1;
                  IF @@ROWCOUNT = 0
                      INSERT INTO dbo.CashDrawerSettings (SettingsID, CardsEnabled, UpdatedAt) VALUES (1, @cards, @at);',
                N'@cards bit, @at datetime2(3)', @cards, @at;
            """,
            connection);
        command.Parameters.AddWithValue("@cards", cardsEnabled);
        command.Parameters.Add("@updated", System.Data.SqlDbType.DateTime2).Value = (object?)updatedAt ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>الأحدث يفوز بين الفرع والمركز.</summary>
    private static async Task SyncSettingsAsync(SqlConnection local, SqlConnection central, CancellationToken cancellationToken)
    {
        var mine = await ReadSettingsAsync(local, cancellationToken);
        var theirs = await ReadSettingsAsync(central, cancellationToken);
        if (theirs is not null && (mine is null || theirs.Value.UpdatedAt > mine.Value.UpdatedAt))
        {
            await WriteSettingsAsync(local, theirs.Value.CardsEnabled, theirs.Value.UpdatedAt, cancellationToken);
        }
        else if (mine is not null && (theirs is null || mine.Value.UpdatedAt > theirs.Value.UpdatedAt))
        {
            await WriteSettingsAsync(central, mine.Value.CardsEnabled, mine.Value.UpdatedAt, cancellationToken);
        }
    }

    public async Task RelayPendingAsync(CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await PullDenominationsAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT CountID, AttemptNumber AS Sort, CountedAt
            FROM dbo.CashDrawerCounts
            WHERE RelayedAt IS NULL
            UNION ALL
            SELECT CountID, 9, DecidedAt
            FROM dbo.CashDrawerDecisions
            WHERE RelayedAt IS NULL
            ORDER BY Sort, CountedAt;
            """,
            local);
        var ids = new List<Guid>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
            }
        }
        catch (SqlException)
        {
            return;
        }

        foreach (var id in ids.Distinct())
        {
            await RelayCountAsync(local, id, cancellationToken);
        }
    }

    private async Task InsertDecisionAsync(
        SqlConnection connection,
        Guid decisionId,
        CashCountHeader header,
        Guid supervisorId,
        string decisionCode,
        string note,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.CashDrawerDecisions WHERE CountID = @count)
                INSERT INTO dbo.CashDrawerDecisions
                (DecisionID, CountID, BranchID, POSStationID, SupervisorUserID, DecisionCode, Note, DecidedAt)
                VALUES (@id, @count, @branch, @station, @user, @code, @note, SYSUTCDATETIME());
            """,
            connection);
        command.Parameters.AddWithValue("@id", decisionId);
        command.Parameters.AddWithValue("@count", header.CountId);
        command.Parameters.AddWithValue("@branch", header.BranchId);
        command.Parameters.AddWithValue("@station", header.StationId);
        command.Parameters.AddWithValue("@user", supervisorId);
        command.Parameters.AddWithValue("@code", decisionCode);
        command.Parameters.AddWithValue("@note", note);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<CashCountHeader?> ReadCountHeaderAsync(SqlConnection connection, Guid countId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT count.CountID, count.ParentCountID, count.BranchID, count.POSStationID, count.CountedAt, cashier.DisplayName,
                   branch.BranchName, station.StationNumber, station.StationName, count.AttemptNumber, count.CountedAmount,
                   count.DifferenceAmount, count.Status, count.Justification, count.IsFinal, decision.DecisionCode,
                   decision.Note, supervisor.DisplayName, decision.DecidedAt, count.DeferredAmount, count.CardAmount, count.CountType
            FROM dbo.CashDrawerCounts AS count
            INNER JOIN dbo.Users AS cashier ON cashier.UserID = count.CountedByUserID
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = count.BranchID
            INNER JOIN dbo.POSStations AS station ON station.StationID = count.POSStationID
            LEFT JOIN dbo.CashDrawerDecisions AS decision ON decision.CountID = count.CountID
            LEFT JOIN dbo.Users AS supervisor ON supervisor.UserID = decision.SupervisorUserID
            WHERE count.CountID = @id;
            """,
            connection);
        command.Parameters.AddWithValue("@id", countId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var header = new CashCountHeader(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetInt32(7),
            reader.GetString(8),
            reader.GetByte(9),
            reader.GetDecimal(10),
            reader.GetDecimal(11),
            reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.GetBoolean(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : DateTime.SpecifyKind(reader.GetDateTime(18), DateTimeKind.Utc),
            [],
            reader.GetDecimal(19),
            reader.GetDecimal(20),
            reader.GetString(21));
        await reader.CloseAsync();
        return header with { Lines = await ReadLinesAsync(connection, countId, cancellationToken) };
    }

    private static async Task<IReadOnlyList<object>> ReadLinesAsync(SqlConnection connection, Guid countId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT DisplayName, UnitValue, Quantity, LineAmount
            FROM dbo.CashDrawerCountLines
            WHERE CountID = @id
            ORDER BY UnitValue;
            """,
            connection);
        command.Parameters.AddWithValue("@id", countId);
        var lines = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new
            {
                displayName = reader.GetString(0),
                unitValue = reader.GetDecimal(1),
                quantity = reader.GetInt32(2),
                lineAmount = reader.GetDecimal(3),
            });
        }

        return lines;
    }

    /// <returns>null عند النجاح أو عند عدم توفر المركز؛ وإلا نص خطأ SQL ليظهر في سجل العمليات.</returns>
    private async Task<string?> RelayCountAsync(SqlConnection local, Guid countId, CancellationToken cancellationToken)
    {
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null)
        {
            // الجهاز التابع بلا قاعدة: الجرد كُتب على المركز نفسه، فهو مُرحَّل.
            await MarkRelayedAsync(local, countId, cancellationToken);
            return null;
        }

        var central = await OpenCentralAsync(cancellationToken);
        if (central is null)
        {
            return null;
        }

        await using var _ = central;
        try
        {
            // أول جرد في نقطة لم تُرحَّل منها بيعة بعد: الفرع/النقطة/الجهاز/الموظف غير موجودة في المركز (FK 547).
            await EnsureCountReferencesAsync(local, central, countId, cancellationToken);
            await CopyRowAsync(
                local,
                central,
                """
                SELECT CountID, BusinessID, BranchID, POSStationID, DeviceID, CountedByUserID, CashSessionID, ParentCountID,
                       AttemptNumber, CountedAmount, ExpectedAmount, DifferenceAmount, Status, Justification, IsFinal, CountedAt,
                       DeferredAmount, CardAmount, CountType
                FROM dbo.CashDrawerCounts WHERE CountID = @id;
                """,
                """
                INSERT INTO dbo.CashDrawerCounts
                (
                    CountID, BusinessID, BranchID, POSStationID, DeviceID, CountedByUserID, CashSessionID, ParentCountID,
                    AttemptNumber, CountedAmount, ExpectedAmount, DifferenceAmount, Status, Justification, IsFinal, CountedAt,
                    DeferredAmount, CardAmount, CountType, RelayedAt
                )
                VALUES
                (
                    @CountID, @BusinessID, @BranchID, @POSStationID, @DeviceID, @CountedByUserID, @CashSessionID, @ParentCountID,
                    @AttemptNumber, @CountedAmount, @ExpectedAmount, @DifferenceAmount, @Status, @Justification, @IsFinal, @CountedAt,
                    @DeferredAmount, @CardAmount, @CountType, SYSUTCDATETIME()
                );
                """,
                countId,
                cancellationToken);
            await CopyChildrenAsync(local, central, countId, cancellationToken);
            await PushJustificationAsync(local, central, countId, cancellationToken);
            await MarkRelayedAsync(local, countId, cancellationToken);
            return null;
        }
        catch (SqlException exception)
        {
            // Leave RelayedAt empty so the next sync retries.
            return "تعذر ترحيل الجرد: " + SalesInquiryLocal.SqlFailure(exception.Number, exception.Message);
        }
    }

    private static async Task MarkRelayedAsync(SqlConnection local, Guid countId, CancellationToken cancellationToken)
    {
        await using var mark = new SqlCommand(
            """
            UPDATE dbo.CashDrawerCounts SET RelayedAt = SYSUTCDATETIME() WHERE CountID = @id AND RelayedAt IS NULL;
            UPDATE dbo.CashDrawerCountLines SET RelayedAt = SYSUTCDATETIME() WHERE CountID = @id AND RelayedAt IS NULL;
            UPDATE dbo.EmployeeCashErrors SET RelayedAt = SYSUTCDATETIME() WHERE CountID = @id AND RelayedAt IS NULL;
            UPDATE dbo.CashDrawerDecisions SET RelayedAt = SYSUTCDATETIME() WHERE CountID = @id AND RelayedAt IS NULL;
            """,
            local);
        mark.Parameters.AddWithValue("@id", countId);
        await mark.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureCountReferencesAsync(SqlConnection local, SqlConnection central, Guid countId, CancellationToken cancellationToken)
    {
        Guid? branchId = null, stationId = null, deviceId = null, userId = null;
        await using (var read = new SqlCommand(
            "SELECT BranchID, POSStationID, DeviceID, CountedByUserID FROM dbo.CashDrawerCounts WHERE CountID = @id;",
            local))
        {
            read.Parameters.AddWithValue("@id", countId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }

            branchId = reader.IsDBNull(0) ? null : reader.GetGuid(0);
            stationId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            deviceId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            userId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        }

        await SaleCentralRelay.EnsureReferencesAsync(local, central, branchId, stationId, deviceId, userId, cancellationToken);
    }

    private static async Task CopyChildrenAsync(SqlConnection local, SqlConnection central, Guid countId, CancellationToken cancellationToken)
    {
        await using var lines = new SqlCommand(
            """
            SELECT CountLineID, CountID, BranchID, POSStationID, DenominationID, UnitValue, DisplayName, Quantity, LineAmount
            FROM dbo.CashDrawerCountLines WHERE CountID = @id;
            """,
            local);
        lines.Parameters.AddWithValue("@id", countId);
        await using var reader = await lines.ExecuteReaderAsync(cancellationToken);
        var cached = new List<object[]>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            cached.Add(values);
        }

        await reader.CloseAsync();
        foreach (var values in cached)
        {
            await using var insert = new SqlCommand(
                """
                IF NOT EXISTS (SELECT 1 FROM dbo.CashDrawerCountLines WHERE CountLineID = @CountLineID)
                    INSERT INTO dbo.CashDrawerCountLines
                    (CountLineID, CountID, BranchID, POSStationID, DenominationID, UnitValue, DisplayName, Quantity, LineAmount, RelayedAt)
                    VALUES
                    (@CountLineID, @CountID, @BranchID, @POSStationID, @DenominationID, @UnitValue, @DisplayName, @Quantity, @LineAmount, SYSUTCDATETIME());
                """,
                central);
            var names = new[] { "CountLineID", "CountID", "BranchID", "POSStationID", "DenominationID", "UnitValue", "DisplayName", "Quantity", "LineAmount" };
            for (var index = 0; index < names.Length; index++)
            {
                insert.Parameters.AddWithValue("@" + names[index], values[index] ?? DBNull.Value);
            }

            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await CopySimpleAsync(
            local,
            central,
            """
            SELECT ErrorID, BusinessID, BranchID, POSStationID, UserID, CountID, Amount, ErrorType, Justification, OccurredAt
            FROM dbo.EmployeeCashErrors WHERE CountID = @id;
            """,
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.EmployeeCashErrors WHERE ErrorID = @ErrorID)
                INSERT INTO dbo.EmployeeCashErrors
                (ErrorID, BusinessID, BranchID, POSStationID, UserID, CountID, Amount, ErrorType, Justification, OccurredAt, RelayedAt)
                VALUES
                (@ErrorID, @BusinessID, @BranchID, @POSStationID, @UserID, @CountID, @Amount, @ErrorType, @Justification, @OccurredAt, SYSUTCDATETIME());
            """,
            countId,
            cancellationToken);
        await CopySimpleAsync(
            local,
            central,
            """
            SELECT DecisionID, CountID, BranchID, POSStationID, SupervisorUserID, DecisionCode, Note, DecidedAt
            FROM dbo.CashDrawerDecisions WHERE CountID = @id;
            """,
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.CashDrawerDecisions WHERE DecisionID = @DecisionID)
                INSERT INTO dbo.CashDrawerDecisions
                (DecisionID, CountID, BranchID, POSStationID, SupervisorUserID, DecisionCode, Note, DecidedAt, RelayedAt)
                VALUES
                (@DecisionID, @CountID, @BranchID, @POSStationID, @SupervisorUserID, @DecisionCode, @Note, @DecidedAt, SYSUTCDATETIME());
            """,
            countId,
            cancellationToken);
    }

    private static async Task CopySimpleAsync(SqlConnection local, SqlConnection central, string readSql, string insertSql, Guid countId, CancellationToken cancellationToken)
    {
        await using var read = new SqlCommand(readSql, local);
        read.Parameters.AddWithValue("@id", countId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return;
        }

        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var values = new object[reader.FieldCount];
        reader.GetValues(values);
        await reader.CloseAsync();
        await using var insert = new SqlCommand(insertSql, central);
        for (var index = 0; index < names.Length; index++)
        {
            insert.Parameters.AddWithValue("@" + names[index], values[index] ?? DBNull.Value);
        }

        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CopyRowAsync(SqlConnection local, SqlConnection central, string readSql, string insertSql, Guid countId, CancellationToken cancellationToken)
    {
        await using var exists = new SqlCommand("SELECT 1 FROM dbo.CashDrawerCounts WHERE CountID = @id;", central);
        exists.Parameters.AddWithValue("@id", countId);
        if (await exists.ExecuteScalarAsync(cancellationToken) is not null)
        {
            return;
        }

        await CopySimpleAsync(local, central, readSql, insertSql, countId, cancellationToken);
    }

    private async Task PushDenominationAsync(SqlConnection local, Guid denominationId, CancellationToken cancellationToken)
    {
        var central = await OpenCentralAsync(cancellationToken);
        if (central is null)
        {
            return;
        }

        await using var _ = central;
        var rows = await ReadDenominationsAsync(local, null, activeOnly: false, cancellationToken);
        var row = rows.FirstOrDefault(item => item.DenominationId == denominationId);
        if (row is not null)
        {
            await UpsertDenominationAsync(central, row, cancellationToken);
        }
    }

    private static async Task UpsertDenominationAsync(SqlConnection connection, CashDenominationRow row, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            UPDATE dbo.CashDenominations
            SET UnitValue = @value, DisplayName = @name, SortOrder = @sort, IsActive = @active, UpdatedAt = @updated
            WHERE DenominationID = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.CashDenominations (DenominationID, UnitValue, DisplayName, SortOrder, IsActive, CreatedAt, UpdatedAt)
                VALUES (@id, @value, @name, @sort, @active, @updated, @updated);
            """,
            connection);
        command.Parameters.AddWithValue("@id", row.DenominationId);
        AddMoney(command, "@value", row.UnitValue);
        command.Parameters.AddWithValue("@name", row.DisplayName);
        command.Parameters.AddWithValue("@sort", row.SortOrder);
        command.Parameters.AddWithValue("@active", row.IsActive);
        command.Parameters.AddWithValue("@updated", DateTime.UtcNow);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            // The other side already has this value under another id.
        }
    }

    private static async Task<IReadOnlyList<CashDenominationRow>> ReadDenominationsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        bool activeOnly,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
             SELECT DenominationID, UnitValue, DisplayName, SortOrder, IsActive
             FROM dbo.CashDenominations
             {(activeOnly ? "WHERE IsActive = 1" : "")}
             ORDER BY SortOrder, UnitValue;
             """,
            connection,
            transaction);
        var rows = new List<CashDenominationRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CashDenominationRow(reader.GetGuid(0), reader.GetDecimal(1), reader.GetString(2), reader.GetInt32(3), reader.GetBoolean(4)));
        }

        return rows;
    }

    internal static async Task<object> ReviewOptionsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var branches = await ReadPairsAsync(
            connection,
            """
            SELECT BranchID, BranchName
            FROM (
                SELECT BranchID, BranchName, ROW_NUMBER() OVER (PARTITION BY BranchName ORDER BY BranchID) AS RowNumber
                FROM dbo.Branches
            ) AS ranked
            WHERE RowNumber = 1
            ORDER BY BranchName;
            """,
            cancellationToken);
        var stations = await ReadStationsAsync(connection, cancellationToken);
        var users = await ReadPairsAsync(connection, "SELECT UserID, DisplayName FROM dbo.Users WHERE IsActive = 1 ORDER BY DisplayName;", cancellationToken);
        return new { branches, stations, users };
    }

    private static async Task<List<object>> ReadPairsAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var rows = new List<object>();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new { id = reader.GetGuid(0), name = reader.GetString(1) });
        }

        return rows;
    }

    private static async Task<List<object>> ReadStationsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var rows = new List<object>();
        await using var command = new SqlCommand(
            """
            SELECT StationID, BranchID, StationNumber, StationName
            FROM (
                SELECT station.StationID, kept.BranchID, station.StationNumber, station.StationName,
                       ROW_NUMBER() OVER (PARTITION BY station.StationNumber, station.StationName ORDER BY station.StationID) AS RowNumber
                FROM dbo.POSStations AS station
                INNER JOIN dbo.Branches AS branch ON branch.BranchID = station.BranchID
                INNER JOIN (
                    SELECT BranchID, BranchName
                    FROM (
                        SELECT BranchID, BranchName, ROW_NUMBER() OVER (PARTITION BY BranchName ORDER BY BranchID) AS RowNumber
                        FROM dbo.Branches
                    ) AS rankedBranches
                    WHERE RowNumber = 1
                ) AS kept ON kept.BranchName = branch.BranchName
            ) AS ranked
            WHERE RowNumber = 1
            ORDER BY StationNumber, StationName;
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new
            {
                id = reader.GetGuid(0),
                branchId = reader.GetGuid(1),
                stationNumber = reader.GetInt32(2),
                name = reader.GetString(3),
            });
        }

        return rows;
    }

    private async Task<SqlConnection> OpenLocalAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task<SqlConnection?> OpenCentralAsync(CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        try
        {
            var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
            if (settings is null)
            {
                return null;
            }

            var connection = new SqlConnection(settings.BuildConnectionString(settings.DatabaseName));
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void AddMoney(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, System.Data.SqlDbType.Decimal);
        parameter.Precision = 19;
        parameter.Scale = 4;
        parameter.Value = value;
    }
}

public sealed record CashDenominationRow(Guid DenominationId, decimal UnitValue, string DisplayName, int SortOrder, bool IsActive);

public sealed record CashCountHeader(
    Guid CountId,
    Guid? ParentCountId,
    Guid BranchId,
    Guid StationId,
    DateTime CountedAt,
    string Cashier,
    string BranchName,
    int StationNumber,
    string StationName,
    byte Attempt,
    decimal CountedAmount,
    decimal Difference,
    string Status,
    string? Justification,
    bool Final,
    string? Decision,
    string? DecisionNote,
    string? SupervisorName,
    DateTime? DecidedAt,
    IReadOnlyList<object> Lines,
    decimal DeferredAmount = 0m,
    decimal CardAmount = 0m,
    string CountType = CashDrawerRules.Periodic);
