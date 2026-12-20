using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Sales;

/// <summary>
/// تقرير الشيفت (طلب المالك 16 ديسمبر 2026): يُبنى من جرد «إنهاء شيفت» أو «استلام شيفت» النهائي.
/// بداية الشيفت = آخر جرد نهائي «استلام شيفت» (أو «إنهاء شيفت» سابق) في جلسة النقد نفسها، وإلا فتح الجلسة.
/// الحركات (المبيعات حسب طريقة الدفع، التحصيلات، النفقات، الميزانيات، التحويلات، الجرود الدورية)
/// تُقرأ من الجلسة نفسها بين بداية الشيفت ووقت الجرد، كما يحسب الجرار قيمته المفترضة.
/// </summary>
public sealed class CashShiftReportService(SqlConnectionFactory connections, SyncEndpointStore endpoints)
{
    public async Task<CashShiftReport> ReportAsync(Guid countId, Guid? onlyUserId, CancellationToken cancellationToken)
    {
        // جهاز الفرع يقرأ من قاعدته (حركاته كاملة حتى قبل الترحيل)، وإلا من المركز.
        var local = await TryOpenAsync(connections.CreateBranchConnectionString(), cancellationToken);
        if (local is not null)
        {
            await using var _ = local;
            var report = await TryBuildAsync(local, countId, cancellationToken);
            if (report is not null)
            {
                return Authorize(report, onlyUserId);
            }
        }

        var central = await OpenCentralAsync(cancellationToken);
        if (central is not null)
        {
            await using var _ = central;
            var report = await TryBuildAsync(central, countId, cancellationToken);
            if (report is not null)
            {
                return Authorize(report, onlyUserId);
            }
        }

        throw new CashDrawerException("الجرد غير موجود.", StatusCodes.Status404NotFound);
    }

    private static CashShiftReport Authorize(CashShiftReport report, Guid? onlyUserId)
    {
        if (onlyUserId is not null && report.CountedByUserId != onlyUserId)
        {
            throw new CashDrawerException("تقرير هذا الجرد للمراجعة فقط.", StatusCodes.Status403Forbidden);
        }

        return report;
    }

    private static async Task<CashShiftReport?> TryBuildAsync(SqlConnection connection, Guid countId, CancellationToken cancellationToken)
    {
        var count = await ReadCountAsync(connection, countId, cancellationToken);
        if (count is null)
        {
            return null;
        }

        if (!count.Final)
        {
            // العد الأول غير المطابق: التقرير من العد الثاني (النهائي) إن وُجد.
            var child = await ChildCountIdAsync(connection, count.CountId, cancellationToken);
            count = child is null ? null : await ReadCountAsync(connection, child.Value, cancellationToken);
            if (count is null)
            {
                throw new CashDrawerException("الجرد لم يكتمل بعد (العد الثاني غير محفوظ).", StatusCodes.Status409Conflict);
            }
        }

        if (!CashDrawerRules.IsShift(count.CountType))
        {
            throw new CashDrawerException("التقرير لجرد استلام الشيفت أو إنهائه فقط.", StatusCodes.Status409Conflict);
        }

        var start = await ShiftStartAsync(connection, count, cancellationToken);
        var report = new CashShiftReport
        {
            CountId = count.CountId,
            CountType = count.CountType,
            CountTypeLabel = CashDrawerRules.CountTypeLabel(count.CountType),
            CountedByUserId = count.UserId,
            Cashier = count.Cashier,
            BranchName = count.BranchName,
            StationNumber = count.StationNumber,
            StationName = count.StationName,
            CountedAt = count.CountedAt,
            Attempt = count.Attempt,
            Counted = count.Counted,
            CardAmount = count.Card,
            DeferredAmount = count.Deferred,
            Expected = count.Expected,
            Difference = count.Difference,
            Status = count.Status,
            Justification = count.Justification,
            Decision = count.Decision,
            StartType = start.Type,
            StartAt = start.At,
            StartCashier = start.Cashier,
            OpeningAmount = start.Amount,
        };

        if (count.CountType == CashDrawerRules.ShiftReceive)
        {
            // استلام الشيفت: يكفي ما استُلم (المعدود) مقابل المفترض. الحركات تبدأ بعده.
            return report;
        }

        var from = start.At;
        var to = count.CountedAt;
        await ReadSalesAsync(connection, count.SessionId, count.BranchId, from, to, report, cancellationToken);
        await ReadMovementsAsync(connection, count.SessionId, count.BranchId, from, to, report, cancellationToken);
        report.PeriodicCounts = await ReadPeriodicAsync(connection, count.SessionId, from, to, cancellationToken);
        report.PeriodicShortage = report.PeriodicCounts.Where(item => item.Difference < 0m).Sum(item => -item.Difference);
        report.PeriodicSurplus = report.PeriodicCounts.Where(item => item.Difference > 0m).Sum(item => item.Difference);
        return report;
    }

    private sealed record CountRow(
        Guid CountId,
        Guid SessionId,
        Guid BranchId,
        Guid UserId,
        string CountType,
        DateTime CountedAt,
        byte Attempt,
        bool Final,
        decimal Counted,
        decimal Card,
        decimal Deferred,
        decimal Expected,
        decimal Difference,
        string Status,
        string? Justification,
        string Cashier,
        string BranchName,
        int StationNumber,
        string StationName,
        string? Decision);

    private static async Task<CountRow?> ReadCountAsync(SqlConnection connection, Guid countId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT count.CountID, count.CashSessionID, count.BranchID, count.CountedByUserID, count.CountType, count.CountedAt,
                   count.AttemptNumber, count.IsFinal, count.CountedAmount, count.CardAmount, count.DeferredAmount,
                   count.ExpectedAmount, count.DifferenceAmount, count.Status, count.Justification,
                   cashier.DisplayName, branch.BranchName, station.StationNumber, station.StationName, decision.DecisionCode
            FROM dbo.CashDrawerCounts AS count
            INNER JOIN dbo.Users AS cashier ON cashier.UserID = count.CountedByUserID
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = count.BranchID
            INNER JOIN dbo.POSStations AS station ON station.StationID = count.POSStationID
            LEFT JOIN dbo.CashDrawerDecisions AS decision ON decision.CountID = count.CountID
            WHERE count.CountID = @id;
            """,
            connection);
        command.Parameters.AddWithValue("@id", countId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CountRow(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.GetString(4),
            DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
            reader.GetByte(6),
            reader.GetBoolean(7),
            reader.GetDecimal(8),
            reader.GetDecimal(9),
            reader.GetDecimal(10),
            reader.GetDecimal(11),
            reader.GetDecimal(12),
            reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.GetString(15),
            reader.GetString(16),
            reader.GetInt32(17),
            reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19));
    }

    private static async Task<Guid?> ChildCountIdAsync(SqlConnection connection, Guid parentId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT TOP (1) CountID FROM dbo.CashDrawerCounts WHERE ParentCountID = @id AND IsFinal = 1 ORDER BY CountedAt DESC;",
            connection);
        command.Parameters.AddWithValue("@id", parentId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    private sealed record ShiftStart(string Type, DateTime? At, string? Cashier, decimal Amount);

    /// <summary>
    /// بداية الشيفت: لإنهاء الشيفت = آخر جرد نهائي «استلام شيفت» أو «إنهاء شيفت» قبله في الجلسة نفسها.
    /// لاستلام الشيفت = آخر «إنهاء شيفت» قبله (من سلّم الجرار). وإلا فتح جلسة النقد.
    /// </summary>
    private static async Task<ShiftStart> ShiftStartAsync(SqlConnection connection, CountRow count, CancellationToken cancellationToken)
    {
        var types = count.CountType == CashDrawerRules.ShiftReceive
            ? "N'ShiftEnd'"
            : "N'ShiftReceive', N'ShiftEnd'";
        await using (var command = new SqlCommand(
            $"""
             SELECT TOP (1) count.CountType, count.CountedAt, cashier.DisplayName, count.CountedAmount - count.CardAmount
             FROM dbo.CashDrawerCounts AS count
             INNER JOIN dbo.Users AS cashier ON cashier.UserID = count.CountedByUserID
             WHERE count.CashSessionID = @session
               AND count.IsFinal = 1
               AND count.CountType IN ({types})
               AND count.CountedAt < @at
               AND count.CountID <> @id
             ORDER BY count.CountedAt DESC;
             """,
            connection))
        {
            command.Parameters.AddWithValue("@session", count.SessionId);
            command.Parameters.Add("@at", SqlDbType.DateTime2).Value = count.CountedAt;
            command.Parameters.AddWithValue("@id", count.CountId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return new ShiftStart(reader.GetString(0), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc), reader.GetString(2), reader.GetDecimal(3));
            }
        }

        await using var session = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.POSCashSessions', N'U') IS NOT NULL
                SELECT session.OpenedAt, opener.DisplayName, session.OpeningCashAmount
                FROM dbo.POSCashSessions AS session
                LEFT JOIN dbo.Users AS opener ON opener.UserID = session.OpenedByUserID
                WHERE session.CashSessionID = @session;
            """,
            connection);
        session.Parameters.AddWithValue("@session", count.SessionId);
        await using var sessionReader = await session.ExecuteReaderAsync(cancellationToken);
        if (await sessionReader.ReadAsync(cancellationToken))
        {
            return new ShiftStart(
                "SessionOpen",
                DateTime.SpecifyKind(sessionReader.GetDateTime(0), DateTimeKind.Utc),
                sessionReader.IsDBNull(1) ? null : sessionReader.GetString(1),
                sessionReader.GetDecimal(2));
        }

        return new ShiftStart("SessionOpen", null, null, 0m);
    }

    private static async Task ReadSalesAsync(
        SqlConnection connection,
        Guid sessionId,
        Guid branchId,
        DateTime? from,
        DateTime to,
        CashShiftReport report,
        CancellationToken cancellationToken)
    {
        await using (var payments = new SqlCommand(
            """
            SELECT payment.PaymentMethodCode, CAST(COALESCE(SUM(payment.Amount), 0) AS decimal(19, 4))
            FROM dbo.SalePayments AS payment
            INNER JOIN dbo.Sales AS sale ON sale.SaleID = payment.SaleID
            WHERE payment.CashSessionID = @session
              AND sale.Status IN (N'Completed', N'CreditPending')
              AND sale.BranchID = @branch
              AND (@from IS NULL OR payment.CreatedAt > @from)
              AND payment.CreatedAt <= @to
            GROUP BY payment.PaymentMethodCode;
            """,
            connection))
        {
            AddWindow(payments, sessionId, branchId, from, to);
            await using var reader = await payments.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var method = reader.GetString(0);
                var amount = reader.GetDecimal(1);
                if (method == "Cash") report.CashSales += amount;
                else if (method == "Card") report.CardSales += amount;
                else if (method == "Credit") report.CreditSales += amount;
                else report.OtherSales += amount;
            }
        }

        // البيع الآجل: فاتورة مكتملة بلا دفعات (أو بباقٍ غير مدفوع). وقتها وقت الإتمام.
        await using var credit = new SqlCommand(
            """
            SELECT COUNT(*),
                   CAST(COALESCE(SUM(CASE WHEN sale.Total - COALESCE(paid.Amount, 0) > 0 THEN sale.Total - COALESCE(paid.Amount, 0) ELSE 0 END), 0) AS decimal(19, 4))
            FROM dbo.Sales AS sale
            OUTER APPLY (SELECT SUM(payment.Amount) AS Amount FROM dbo.SalePayments AS payment WHERE payment.SaleID = sale.SaleID) AS paid
            WHERE sale.CashSessionID = @session
              AND sale.Status = N'Completed'
              AND sale.BranchID = @branch
              AND (@from IS NULL OR sale.CompletedAt > @from)
              AND sale.CompletedAt <= @to;
            """,
            connection);
        AddWindow(credit, sessionId, branchId, from, to);
        await using var creditReader = await credit.ExecuteReaderAsync(cancellationToken);
        if (await creditReader.ReadAsync(cancellationToken))
        {
            report.SalesCount = creditReader.GetInt32(0);
            report.CreditSales += creditReader.GetDecimal(1);
        }
    }

    private static async Task ReadMovementsAsync(
        SqlConnection connection,
        Guid sessionId,
        Guid branchId,
        DateTime? from,
        DateTime to,
        CashShiftReport report,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @collections decimal(19, 4) = 0;
            DECLARE @reversals decimal(19, 4) = 0;
            DECLARE @transfersIn decimal(19, 4) = 0;
            DECLARE @transfersOut decimal(19, 4) = 0;
            DECLARE @expenses decimal(19, 4) = 0;
            DECLARE @supplierPayments decimal(19, 4) = 0;
            DECLARE @budgets decimal(19, 4) = 0;
            DECLARE @transfersInReceipts decimal(19, 4) = 0;
            DECLARE @transfersOutReceipts decimal(19, 4) = 0;
            DECLARE @budgetsReceipts decimal(19, 4) = 0;
            DECLARE @window nvarchar(200) = N' AND (@from IS NULL OR {0} > @from) AND {0} <= @to';
            DECLARE @params nvarchar(300) = N'@session uniqueidentifier, @branch uniqueidentifier, @from datetime2, @to datetime2, @amount decimal(19,4) OUTPUT';
            DECLARE @sql nvarchar(max);
            IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL
            BEGIN
                -- دفعات التجار النقدية (وجهة «دفع تاجر») تُعرض منفصلة عن النفقات؛ كلاهما يخرج من الجرار.
                SET @sql = N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.CashExpenses WHERE CashSessionID = @session AND DestinationID <> ''5E1A7C3D-2B9F-5C1E-9A44-7D0F3B6E2A10''' + REPLACE(@window, N'{0}', N'SpentAt');
                EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @expenses OUTPUT;
                SET @sql = N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.CashExpenses WHERE CashSessionID = @session AND DestinationID = ''5E1A7C3D-2B9F-5C1E-9A44-7D0F3B6E2A10''' + REPLACE(@window, N'{0}', N'SpentAt');
                EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @supplierPayments OUTPUT;
            END;
            IF OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL
            BEGIN
                SET @sql = N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.CashBudgets WHERE CashSessionID = @session' + REPLACE(@window, N'{0}', N'PaidAt');
                EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @budgets OUTPUT;
                IF COL_LENGTH(N'dbo.CashBudgets', N'ReceiptsAmount') IS NOT NULL
                BEGIN
                    SET @sql = N'SELECT @amount = COALESCE(SUM(ReceiptsAmount), 0) FROM dbo.CashBudgets WHERE CashSessionID = @session' + REPLACE(@window, N'{0}', N'PaidAt');
                    EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @budgetsReceipts OUTPUT;
                END;
            END;
            IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NOT NULL
            BEGIN
                SET @sql = N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.CashTransfers WHERE ReceiverCashSessionID = @session AND Status = N''Accepted''' + REPLACE(@window, N'{0}', N'ReceivedAt');
                EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @transfersIn OUTPUT;
                SET @sql = N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.CashTransfers WHERE FromCashSessionID = @session' + REPLACE(@window, N'{0}', N'SentAt');
                EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @transfersOut OUTPUT;
                IF COL_LENGTH(N'dbo.CashTransfers', N'ReceiptsAmount') IS NOT NULL
                BEGIN
                    SET @sql = N'SELECT @amount = COALESCE(SUM(ReceiptsAmount), 0) FROM dbo.CashTransfers WHERE ReceiverCashSessionID = @session AND Status = N''Accepted''' + REPLACE(@window, N'{0}', N'ReceivedAt');
                    EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @transfersInReceipts OUTPUT;
                    SET @sql = N'SELECT @amount = COALESCE(SUM(ReceiptsAmount), 0) FROM dbo.CashTransfers WHERE FromCashSessionID = @session' + REPLACE(@window, N'{0}', N'SentAt');
                    EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @transfersOutReceipts OUTPUT;
                END;
            END;
            IF OBJECT_ID(N'dbo.BranchDebtCollections', N'U') IS NOT NULL
            BEGIN
                SET @sql = N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.BranchDebtCollections WHERE CashSessionID = @session AND BranchID = @branch AND PaymentMethodCode = N''Cash'' AND Status IN (N''Pending'', N''Completed'', N''ReconciliationRequired'')' + REPLACE(@window, N'{0}', N'CreatedAt');
                EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @collections OUTPUT;
            END;
            IF OBJECT_ID(N'dbo.BranchCollectionReversals', N'U') IS NOT NULL
            BEGIN
                SET @sql = N'SELECT @amount = COALESCE(SUM(Amount), 0) FROM dbo.BranchCollectionReversals WHERE CashSessionID = @session AND BranchID = @branch AND Status IN (N''Pending'', N''Completed'', N''ReconciliationRequired'')' + REPLACE(@window, N'{0}', N'CreatedAt');
                EXEC sp_executesql @sql, @params, @session, @branch, @from, @to, @reversals OUTPUT;
            END;
            SELECT @collections, @reversals, @transfersIn, @transfersOut, @expenses, @budgets, @transfersInReceipts, @transfersOutReceipts, @budgetsReceipts, @supplierPayments;
            """,
            connection);
        AddWindow(command, sessionId, branchId, from, to);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            report.Collections = reader.GetDecimal(0) - reader.GetDecimal(1);
            report.TransfersIn = reader.GetDecimal(2);
            report.TransfersOut = reader.GetDecimal(3);
            report.Expenses = reader.GetDecimal(4);
            report.Budgets = reader.GetDecimal(5);
            report.TransfersInReceipts = reader.GetDecimal(6);
            report.TransfersOutReceipts = reader.GetDecimal(7);
            report.BudgetsReceipts = reader.GetDecimal(8);
            report.SupplierPayments = reader.GetDecimal(9);
        }
    }

    private static async Task<List<CashShiftPeriodicCount>> ReadPeriodicAsync(
        SqlConnection connection,
        Guid sessionId,
        DateTime? from,
        DateTime to,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT count.CountID, count.CountedAt, cashier.DisplayName, count.CountedAmount, count.ExpectedAmount,
                   count.DifferenceAmount, count.Status, count.Justification
            FROM dbo.CashDrawerCounts AS count
            INNER JOIN dbo.Users AS cashier ON cashier.UserID = count.CountedByUserID
            WHERE count.CashSessionID = @session
              AND count.IsFinal = 1
              AND count.CountType = N'Periodic'
              AND (@from IS NULL OR count.CountedAt > @from)
              AND count.CountedAt < @to
            ORDER BY count.CountedAt;
            """,
            connection);
        command.Parameters.AddWithValue("@session", sessionId);
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = (object?)from ?? DBNull.Value;
        command.Parameters.Add("@to", SqlDbType.DateTime2).Value = to;
        var rows = new List<CashShiftPeriodicCount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CashShiftPeriodicCount(
                reader.GetGuid(0),
                DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                reader.GetString(2),
                reader.GetDecimal(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return rows;
    }

    private static void AddWindow(SqlCommand command, Guid sessionId, Guid branchId, DateTime? from, DateTime to)
    {
        command.Parameters.AddWithValue("@session", sessionId);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = (object?)from ?? DBNull.Value;
        command.Parameters.Add("@to", SqlDbType.DateTime2).Value = to;
    }

    private static async Task<SqlConnection?> TryOpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        try
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<SqlConnection?> OpenCentralAsync(CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        try
        {
            var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
            return settings is null ? null : await TryOpenAsync(settings.BuildConnectionString(settings.DatabaseName), cancellationToken);
        }
        catch (Exception)
        {
            return null;
        }
    }
}

public sealed record CashShiftPeriodicCount(
    Guid CountId,
    DateTime CountedAt,
    string Cashier,
    decimal Counted,
    decimal Expected,
    decimal Difference,
    string Status,
    string? Justification);

public sealed class CashShiftReport
{
    public Guid CountId { get; init; }
    public string CountType { get; init; } = "";
    public string CountTypeLabel { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid CountedByUserId { get; init; }
    public string Cashier { get; init; } = "";
    public string BranchName { get; init; } = "";
    public int StationNumber { get; init; }
    public string StationName { get; init; } = "";
    public DateTime CountedAt { get; init; }
    public byte Attempt { get; init; }
    public decimal Counted { get; init; }
    public decimal CardAmount { get; init; }
    public decimal DeferredAmount { get; init; }
    public decimal Expected { get; init; }
    public decimal Difference { get; init; }
    public string Status { get; init; } = "";
    public string? Justification { get; init; }
    public string? Decision { get; init; }

    /// <summary>ShiftReceive | ShiftEnd | SessionOpen: من أين بدأ الشيفت.</summary>
    public string StartType { get; init; } = "";
    public DateTime? StartAt { get; init; }
    public string? StartCashier { get; init; }

    /// <summary>قيمة الجرار (نقداً) عند بداية الشيفت: المعدود عند الاستلام، أو رصيد فتح الجلسة.</summary>
    public decimal OpeningAmount { get; init; }

    public int SalesCount { get; set; }
    public decimal CashSales { get; set; }
    public decimal CardSales { get; set; }
    public decimal CreditSales { get; set; }
    public decimal OtherSales { get; set; }
    public decimal TotalSales => CashSales + CardSales + CreditSales + OtherSales;

    /// <summary>تحصيلات ديون نقدية بعد طرح عكسها.</summary>
    public decimal Collections { get; set; }
    public decimal Expenses { get; set; }

    /// <summary>دفعات التجار النقدية من الجرار (منفصلة عن النفقات).</summary>
    public decimal SupplierPayments { get; set; }
    public decimal Budgets { get; set; }
    public decimal TransfersIn { get; set; }
    public decimal TransfersOut { get; set; }

    /// <summary>الوصولات (فيزا وأوراق) داخل المبالغ أعلاه، للعلم فقط: المجموع هو الذي يُطابق في الجرد.</summary>
    public decimal BudgetsReceipts { get; set; }
    public decimal TransfersInReceipts { get; set; }
    public decimal TransfersOutReceipts { get; set; }
    public List<CashShiftPeriodicCount> PeriodicCounts { get; set; } = [];
    public decimal PeriodicShortage { get; set; }
    public decimal PeriodicSurplus { get; set; }
}
