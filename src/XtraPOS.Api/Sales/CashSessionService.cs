using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Sales;

public sealed class CashSessionService(SqlConnectionFactory connections)
{
    public async Task<CashSessionState?> GetCurrentAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await FindOpenAsync(connection, null, actor, cancellationToken);
    }

    public async Task<decimal?> PreviewExpectedCashAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var open = await FindOpenAsync(connection, null, actor, cancellationToken);
        if (open is null)
        {
            return null;
        }

        // قرار المالك (13 ديسمبر 2026): بعد تأكيد العد النهائي تصبح قيمة الجرار هي المبلغ المعدود (نقداً)،
        // فلا يتكرر نقص أو زيادة قديمة في كل جرد لاحق. الحركات بعد ذلك الجرد تُضاف أو تُطرح منه.
        var baseline = await LastFinalCountAsync(connection, open.CashSessionId, cancellationToken);
        var completedCash = await SumCompletedCashAsync(connection, null, open.CashSessionId, actor.BranchId, cancellationToken, baseline?.CountedAt);
        return (baseline?.CashAmount ?? open.OpeningCashAmount) + completedCash;
    }

    /// <summary>آخر جرد نهائي في الجلسة: وقته والمبلغ النقدي المعدود فيه (دون البطاقات والوصولات) ومبلغها. null إن لم يوجد.</summary>
    private static async Task<(DateTime CountedAt, decimal CashAmount, decimal CardAmount)?> LastFinalCountAsync(
        SqlConnection connection,
        Guid cashSessionId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.CashDrawerCounts', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CashDrawerCounts', N'CardAmount') IS NOT NULL
                EXEC sp_executesql N'SELECT TOP (1) CountedAt, CountedAmount - CardAmount, CardAmount FROM dbo.CashDrawerCounts
                                     WHERE CashSessionID = @session AND IsFinal = 1 ORDER BY CountedAt DESC;',
                    N'@session uniqueidentifier', @session;
            """,
            connection);
        command.Parameters.AddWithValue("@session", cashSessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (reader.GetDateTime(0), reader.GetDecimal(1), reader.GetDecimal(2));
    }

    /// <summary>
    /// «بطاقات ووصولات» المتوقعة في جرار هذا الجهاز (قرار المالك 20 ديسمبر 2026): المعدود منها في آخر جرد نهائي
    /// (تبقى في الجرار حتى تُرسل) + دفعات البطاقة في المبيعات + الوصولات المستلمة − المرسلة − ميزانيات الوصولات.
    /// </summary>
    public async Task<decimal> SumReceiptsAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var open = await FindOpenAsync(connection, null, actor, cancellationToken);
        if (open is null)
        {
            return 0m;
        }

        var baseline = await LastFinalCountAsync(connection, open.CashSessionId, cancellationToken);
        await using var command = new SqlCommand(
            """
            DECLARE @transfers decimal(19, 4) = 0;
            DECLARE @budgets decimal(19, 4) = 0;
            IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CashTransfers', N'ReceiptsAmount') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE((SELECT SUM(ReceiptsAmount) FROM dbo.CashTransfers WHERE ReceiverCashSessionID = @session AND Status = N''Accepted'' AND (@since IS NULL OR ReceivedAt > @since)), 0) - COALESCE((SELECT SUM(ReceiptsAmount) FROM dbo.CashTransfers WHERE FromCashSessionID = @session AND (@since IS NULL OR SentAt > @since)), 0);',
                    N'@session uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @since, @transfers OUTPUT;
            IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CashBudgets', N'ReceiptsAmount') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE(SUM(ReceiptsAmount), 0) FROM dbo.CashBudgets WHERE CashSessionID = @session AND (@since IS NULL OR PaidAt > @since);',
                    N'@session uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @since, @budgets OUTPUT;
            SELECT CAST(COALESCE(SUM(payment.Amount), 0) AS decimal(19, 4)) + @transfers - @budgets
            FROM dbo.SalePayments AS payment
            INNER JOIN dbo.Sales AS sale ON sale.SaleID = payment.SaleID
            WHERE payment.CashSessionID = @session
              AND payment.PaymentMethodCode = N'Card'
              AND sale.Status = N'Completed'
              AND sale.BranchID = @branch
              AND (@since IS NULL OR payment.CreatedAt > @since);
            """,
            connection);
        command.Parameters.AddWithValue("@session", open.CashSessionId);
        command.Parameters.AddWithValue("@branch", actor.BranchId);
        command.Parameters.Add("@since", SqlDbType.DateTime2).Value = (object?)baseline?.CountedAt ?? DBNull.Value;
        var movements = (decimal)(await command.ExecuteScalarAsync(cancellationToken) ?? 0m);
        return (baseline?.CardAmount ?? 0m) + movements;
    }

    /// <summary>
    /// The POS has no manual shift start: once a user is signed in on a device they can sell.
    /// Every sale, payment and drawer count still belongs to a cash session, so one is opened
    /// implicitly (opening cash 0) when the device has none.
    /// </summary>
    public async Task<CashSessionState> EnsureOpenAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var result = await OpenAsync(actor, 0m, cancellationToken);
        return result.Session;
    }

    public async Task<CashSessionOpenResult> OpenAsync(
        PosDeviceContext actor,
        decimal openingCashAmount,
        CancellationToken cancellationToken)
    {
        if (openingCashAmount < 0m || !MoneyAmount.Fits(openingCashAmount))
        {
            throw new CashSessionException(
                CashSessionCodes.InvalidOpeningAmount,
                "الرصيد الافتتاحي يجب أن يكون صفراً أو أكبر.",
                StatusCodes.Status400BadRequest);
        }

        await using var connection = await OpenAsync(cancellationToken);
        var existing = await FindOpenAsync(connection, null, actor, cancellationToken);
        if (existing is not null)
        {
            return new CashSessionAlreadyOpen(existing);
        }

        var id = Guid.NewGuid();
        var hasCashbox = false;
        await using (var probe = new SqlCommand("SELECT COL_LENGTH(N'dbo.POSCashSessions', N'CashboxID');", connection))
        {
            hasCashbox = await probe.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
        }

        try
        {
            await using var command = new SqlCommand(
                hasCashbox
                    ? """
                      DECLARE @cashbox uniqueidentifier =
                      (
                          SELECT TOP (1) CashboxID
                          FROM dbo.Cashboxes
                          WHERE BranchID = @branch AND DeviceID = @device AND Status = N'Active'
                          ORDER BY CashboxNumber
                      );
                      INSERT INTO dbo.POSCashSessions
                      (
                          CashSessionID, BusinessID, BranchID, POSStationID, DeviceID,
                          OpenedByUserID, OpenedAt, OpeningCashAmount, Status, CashboxID
                      )
                      VALUES
                      (
                          @id, @business, @branch, @station, @device,
                          @user, SYSUTCDATETIME(), @opening, N'Open', @cashbox
                      );
                      """
                    : """
                      INSERT INTO dbo.POSCashSessions
                      (
                          CashSessionID, BusinessID, BranchID, POSStationID, DeviceID,
                          OpenedByUserID, OpenedAt, OpeningCashAmount, Status
                      )
                      VALUES
                      (
                          @id, @business, @branch, @station, @device,
                          @user, SYSUTCDATETIME(), @opening, N'Open'
                      );
                      """,
                connection);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@business", actor.BusinessId);
            command.Parameters.AddWithValue("@branch", actor.BranchId);
            command.Parameters.AddWithValue("@station", actor.StationId);
            command.Parameters.AddWithValue("@device", actor.DeviceId);
            command.Parameters.AddWithValue("@user", actor.UserId);
            AddMoney(command, "@opening", openingCashAmount);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            var raced = await FindOpenAsync(connection, null, actor, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            return new CashSessionAlreadyOpen(raced);
        }

        var opened = await FindOpenAsync(connection, null, actor, cancellationToken)
            ?? throw new InvalidOperationException("Opened cash session could not be read.");
        return new CashSessionOpened(opened);
    }

    public async Task<CashSessionState> CloseAsync(
        PosDeviceContext actor,
        decimal countedCashAmount,
        CancellationToken cancellationToken)
    {
        if (countedCashAmount < 0m || !MoneyAmount.Fits(countedCashAmount))
        {
            throw new CashSessionException(
                CashSessionCodes.InvalidCountedAmount,
                "المبلغ الفعلي يجب أن يكون صفراً أو أكبر.",
                StatusCodes.Status400BadRequest);
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var open = await FindOpenAsync(connection, transaction, actor, cancellationToken, lockRow: true);
        if (open is null)
        {
            throw await ClosedOrMissingAsync(connection, transaction, actor, cancellationToken);
        }

        var completedCash = await SumCompletedCashAsync(connection, transaction, open.CashSessionId, actor.BranchId, cancellationToken);
        var expected = open.OpeningCashAmount + completedCash;
        var difference = countedCashAmount - expected;
        await using var update = new SqlCommand(
            """
            UPDATE dbo.POSCashSessions
            SET Status = N'Closed',
                ClosedByUserID = @user,
                ClosedAt = SYSUTCDATETIME(),
                ExpectedCashAmount = @expected,
                CountedCashAmount = @counted,
                CashDifference = @difference
            WHERE CashSessionID = @id
              AND BranchID = @branch
              AND DeviceID = @device
              AND Status = N'Open';
            """,
            connection,
            transaction);
        update.Parameters.AddWithValue("@user", actor.UserId);
        update.Parameters.AddWithValue("@id", open.CashSessionId);
        update.Parameters.AddWithValue("@branch", actor.BranchId);
        update.Parameters.AddWithValue("@device", actor.DeviceId);
        AddMoney(update, "@expected", expected);
        AddMoney(update, "@counted", countedCashAmount);
        AddMoney(update, "@difference", difference);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new CashSessionException(
                CashSessionCodes.AlreadyClosed,
                "الصندوق مغلق ولا يمكن إغلاقه مرة أخرى.",
                StatusCodes.Status409Conflict);
        }

        var closed = await ReadByIdAsync(connection, transaction, open.CashSessionId, cancellationToken)
            ?? throw new InvalidOperationException("Closed cash session could not be read.");
        await transaction.CommitAsync(cancellationToken);
        return closed;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task<decimal> SumCompletedCashAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid cashSessionId,
        Guid branchId,
        CancellationToken cancellationToken,
        DateTime? since = null)
    {
        // @since: only movements after the last final drawer count (null = the whole session).
        // Opening cash + completed cash payments + cash transfers (sent = out at once, accepted = in) − expenses and budgets paid from the drawer.
        await using var command = new SqlCommand(
            """
            DECLARE @collections decimal(19, 4) = 0;
            DECLARE @reversals decimal(19, 4) = 0;
            DECLARE @transfers decimal(19, 4) = 0;
            DECLARE @expenses decimal(19, 4) = 0;
            DECLARE @budgets decimal(19, 4) = 0;
            -- «نقد ووصولات»: النقد فقط هنا (Amount - ReceiptsAmount)؛ الوصولات في SumReceiptsAsync.
            IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CashBudgets', N'ReceiptsAmount') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE(SUM(Amount - ReceiptsAmount), 0) FROM dbo.CashBudgets WHERE CashSessionID = @session AND (@since IS NULL OR PaidAt > @since);',
                    N'@session uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @since, @budgets OUTPUT;
            ELSE IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.CashBudgets WHERE CashSessionID = @session AND (@since IS NULL OR PaidAt > @since);',
                    N'@session uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @since, @budgets OUTPUT;
            IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.CashExpenses WHERE CashSessionID = @session AND (@since IS NULL OR SpentAt > @since);',
                    N'@session uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @since, @expenses OUTPUT;
            IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CashTransfers', N'ReceiptsAmount') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE((SELECT SUM(Amount - ReceiptsAmount) FROM dbo.CashTransfers WHERE ReceiverCashSessionID = @session AND Status = N''Accepted'' AND (@since IS NULL OR ReceivedAt > @since)), 0) - COALESCE((SELECT SUM(Amount - ReceiptsAmount) FROM dbo.CashTransfers WHERE FromCashSessionID = @session AND (@since IS NULL OR SentAt > @since)), 0);',
                    N'@session uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @since, @transfers OUTPUT;
            ELSE IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE((SELECT SUM(Amount) FROM dbo.CashTransfers WHERE ReceiverCashSessionID = @session AND Status = N''Accepted'' AND (@since IS NULL OR ReceivedAt > @since)), 0) - COALESCE((SELECT SUM(Amount) FROM dbo.CashTransfers WHERE FromCashSessionID = @session AND (@since IS NULL OR SentAt > @since)), 0);',
                    N'@session uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @since, @transfers OUTPUT;
            IF OBJECT_ID(N'dbo.BranchDebtCollections', N'U') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.BranchDebtCollections WHERE CashSessionID = @session AND BranchID = @branch AND PaymentMethodCode = N''Cash'' AND Status IN (N''Pending'', N''Completed'', N''ReconciliationRequired'') AND (@since IS NULL OR CreatedAt > @since);',
                    N'@session uniqueidentifier, @branch uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @branch, @since, @collections OUTPUT;
            IF OBJECT_ID(N'dbo.BranchCollectionReversals', N'U') IS NOT NULL
                EXEC sp_executesql N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.BranchCollectionReversals WHERE CashSessionID = @session AND BranchID = @branch AND Status IN (N''Pending'', N''Completed'', N''ReconciliationRequired'') AND (@since IS NULL OR CreatedAt > @since);',
                    N'@session uniqueidentifier, @branch uniqueidentifier, @since datetime2, @amount decimal(19,4) OUTPUT', @session, @branch, @since, @reversals OUTPUT;
            SELECT CAST(COALESCE(SUM(payment.Amount), 0) AS decimal(19, 4)) + @collections - @reversals + @transfers - @expenses - @budgets
            FROM dbo.SalePayments AS payment
            INNER JOIN dbo.Sales AS sale ON sale.SaleID = payment.SaleID
            WHERE payment.CashSessionID = @session
              AND payment.PaymentMethodCode = N'Cash'
              -- الدفعة الفورية في البيع الآجل دخلت الجرار حتى لو لم يعتمد المركز البيع بعد (CreditPending).
              AND sale.Status IN (N'Completed', N'CreditPending')
              AND sale.BranchID = @branch
              AND (@since IS NULL OR payment.CreatedAt > @since);
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@session", cashSessionId);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.Add("@since", SqlDbType.DateTime2).Value = (object?)since ?? DBNull.Value;
        return (decimal)(await command.ExecuteScalarAsync(cancellationToken) ?? 0m);
    }

    private static async Task<CashSessionException> ClosedOrMissingAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PosDeviceContext actor,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) Status
            FROM dbo.POSCashSessions
            WHERE BranchID = @branch AND DeviceID = @device
            ORDER BY OpenedAt DESC;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@branch", actor.BranchId);
        command.Parameters.AddWithValue("@device", actor.DeviceId);
        var status = await command.ExecuteScalarAsync(cancellationToken) as string;
        return status == CashSessionStatus.Closed
            ? new CashSessionException(CashSessionCodes.AlreadyClosed, "الصندوق مغلق ولا يمكن إغلاقه مرة أخرى.", StatusCodes.Status409Conflict)
            : new CashSessionException(CashSessionCodes.NotOpen, "لا يوجد صندوق مفتوح لهذا الجهاز.", StatusCodes.Status409Conflict);
    }

    private static async Task<CashSessionState?> FindOpenAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        PosDeviceContext actor,
        CancellationToken cancellationToken,
        bool lockRow = false)
    {
        var lockHint = lockRow ? "WITH (UPDLOCK, HOLDLOCK)" : "";
        await using var command = new SqlCommand(
            $"""
            SELECT
                session.CashSessionID,
                session.Status,
                opener.DisplayName,
                session.OpenedAt,
                session.OpeningCashAmount,
                session.ExpectedCashAmount,
                session.CountedCashAmount,
                session.CashDifference,
                session.ClosedAt
            FROM dbo.POSCashSessions AS session {lockHint}
            INNER JOIN dbo.Users AS opener ON opener.UserID = session.OpenedByUserID
            WHERE session.BranchID = @branch
              AND session.DeviceID = @device
              AND session.Status = N'Open';
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@branch", actor.BranchId);
        command.Parameters.AddWithValue("@device", actor.DeviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadState(reader) : null;
    }

    private static async Task<CashSessionState?> ReadByIdAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid cashSessionId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT
                session.CashSessionID,
                session.Status,
                opener.DisplayName,
                session.OpenedAt,
                session.OpeningCashAmount,
                session.ExpectedCashAmount,
                session.CountedCashAmount,
                session.CashDifference,
                session.ClosedAt
            FROM dbo.POSCashSessions AS session
            INNER JOIN dbo.Users AS opener ON opener.UserID = session.OpenedByUserID
            WHERE session.CashSessionID = @id;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@id", cashSessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadState(reader) : null;
    }

    private static CashSessionState ReadState(SqlDataReader reader)
    {
        return new CashSessionState(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
            reader.GetDecimal(4),
            reader.IsDBNull(5) ? null : reader.GetDecimal(5),
            reader.IsDBNull(6) ? null : reader.GetDecimal(6),
            reader.IsDBNull(7) ? null : reader.GetDecimal(7),
            reader.IsDBNull(8) ? null : DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc));
    }

    private static void AddMoney(SqlCommand command, string name, decimal value)
    {
        command.Parameters.Add(new SqlParameter(name, SqlDbType.Decimal)
        {
            Precision = 19,
            Scale = 4,
            Value = value,
        });
    }
}
