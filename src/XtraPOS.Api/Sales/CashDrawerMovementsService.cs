using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Sales;

public sealed record CashDrawerMovementsFilter(
    DateTime StartUtc,
    DateTime EndUtc,
    Guid? BranchId,
    Guid? StationId,
    string? Kind);

/// <summary>
/// حركة واحدة على جرار نقطة: تحويل صادر/وارد، نفقة، ميزانية. Amount هو أثرها على الجرار
/// (سالب = خرج من الجرار، موجب = دخله). Counted = false للحركة التي لا تمس الجرار
/// (تحويل وارد بانتظار الاستقبال أو مرفوض، أو إرجاع تحويل مرفوض من جهة الرافض).
/// </summary>
public sealed record CashDrawerMovementItem(
    string MoveId,
    string Kind,
    string Direction,
    DateTime At,
    decimal Amount,
    bool Counted,
    string? BranchName,
    int? StationNumber,
    string? StationName,
    string Counterpart,
    string? Note,
    string UserName,
    string Status,
    string? Reference,
    Guid SourceId,
    bool Rejectable,
    decimal Receipts = 0m);

public sealed record CashDrawerMovementsSummary(
    int Count,
    decimal TransfersIn,
    decimal TransfersOut,
    decimal Expenses,
    decimal Budgets,
    decimal TotalIn,
    decimal TotalOut,
    decimal Net,
    int Pending,
    decimal ReceiptsNet = 0m,
    decimal SupplierPayments = 0m);

public sealed class CashDrawerMovementsException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// «التدقيق والمراجعة ← حركات الجرار»: كل ما دخل جرار نقطة أو خرج منه غير المبيعات
/// (التحويلات بين النقاط، النفقات، الميزانيات) في فترة. الفرع والنقطة إلزاميان، والافتراض نقطة هذا الجهاز.
/// المدير والمشرف يختاران أي فرع (AuditReviewAccess)، وغيرهما فرعه فقط.
/// </summary>
public sealed class CashDrawerMovementsService(
    SyncEndpointStore endpoints,
    CashBudgetService budgets,
    CashExpenseService expenses,
    CashTransferService transfers,
    CashExpenseReviewService expenseReview,
    CashBudgetReviewService budgetReview)
{
    public const int MaxRows = 2000;
    public const string KindTransfer = "Transfer";
    public const string KindExpense = "Expense";
    public const string KindBudget = "Budget";
    /// <summary>دفعة نقدية لتاجر من «دفع التجار»: صف في CashExpenses بوجهة «دفع تاجر»، تُعرض نوعاً مستقلاً عن النفقات.</summary>
    public const string KindSupplierPayment = "SupplierPayment";

    internal const string CentralUnreachableNotice =
        "تعذر الوصول إلى الإدارة المركزية. تظهر حركات هذا الفرع المسجلة على هذا الجهاز فقط.";

    public async Task<object> ListAsync(PosDeviceContext actor, bool manageAll, CashDrawerMovementsFilter filter, CancellationToken cancellationToken)
    {
        var (connection, source, notice) = await OpenReadAsync(cancellationToken);
        await using var lease = connection;
        var scope = await ResolveScopeAsync(connection, actor, manageAll, filter, cancellationToken);
        var items = await ReadItemsAsync(connection, scope, filter, cancellationToken);
        var (branches, stations) = await ReadOptionsAsync(connection, cancellationToken);
        if (!manageAll)
        {
            branches = branches.Where(branch => branch.Name == scope.BranchName || branch.Id == scope.BranchKey).ToList();
            stations = stations.Where(station => branches.Any(branch => branch.Id == station.BranchId)).ToList();
        }

        var branchKey = branches.FirstOrDefault(branch => branch.Name == scope.BranchName)?.Id ?? scope.BranchKey;
        var stationKey = stations.FirstOrDefault(station =>
                station.BranchId == branchKey && station.StationNumber == scope.StationNumber && station.Name == scope.StationName)?.Id
            ?? scope.StationKey;
        return new
        {
            source,
            notice,
            canManageAll = manageAll,
            // «رفض الحركة» للمدير والمشرف.
            canReject = manageAll,
            branchId = branchKey,
            stationId = stationKey,
            branchName = scope.BranchName,
            stationNumber = scope.StationNumber,
            stationName = scope.StationName,
            truncated = items.Count >= MaxRows,
            summary = Summarize(items),
            items,
            options = new
            {
                branches = branches.Select(branch => new { id = branch.Id, name = branch.Name }),
                stations = stations.Select(station => new { id = station.Id, branchId = station.BranchId, stationNumber = station.StationNumber, name = station.Name }),
            },
        };
    }

    public async Task<(IReadOnlyList<CashDrawerMovementItem> Items, CashDrawerMovementsSummary Summary, string Source, string Point)> ExportAsync(
        PosDeviceContext actor,
        bool manageAll,
        CashDrawerMovementsFilter filter,
        CancellationToken cancellationToken)
    {
        var (connection, source, _) = await OpenReadAsync(cancellationToken);
        await using var lease = connection;
        var scope = await ResolveScopeAsync(connection, actor, manageAll, filter, cancellationToken);
        var items = await ReadItemsAsync(connection, scope, filter, cancellationToken);
        var point = $"{scope.BranchName ?? "—"} — نقطة {scope.StationNumber?.ToString(CultureInfo.InvariantCulture) ?? ""} {scope.StationName ?? ""}".Trim();
        return (items, Summarize(items), source, point);
    }

    /// <summary>
    /// «رفض الحركة» (للمدير): التحويل المعلّق يُرفض ويعود معاكسه لاستقبال النقطة المرسلة؛
    /// النفقة والميزانية تُعكسان بقيد سالب على نفس النقطة فيعود المبلغ إلى جرارها. لا حذف.
    /// </summary>
    public async Task<object> RejectAsync(PosDeviceContext actor, bool manageAll, string? kind, Guid sourceId, string? reason, CancellationToken cancellationToken)
    {
        if (!manageAll)
        {
            throw new CashDrawerMovementsException("رفض الحركة للمدير والمشرف فقط.", StatusCodes.Status403Forbidden);
        }

        var text = (reason ?? "").Trim();
        if (text.Length == 0)
        {
            throw new CashDrawerMovementsException("اكتب سبب الرفض.", StatusCodes.Status400BadRequest);
        }

        var note = "رفض المدير: " + text;
        try
        {
            return kind switch
            {
                KindTransfer => await transfers.ManagerRejectAsync(actor, sourceId, text, cancellationToken),
                KindExpense => await expenseReview.ReverseAsync(actor, true, sourceId, note, cancellationToken),
                KindBudget => await budgetReview.ReverseAsync(actor, true, sourceId, note, cancellationToken),
                KindSupplierPayment => throw new CashDrawerMovementsException(
                    "دفعة التاجر تُلغى من «رصيد التاجر» حتى يعود المبلغ للجرار ولرصيد التاجر معاً.", StatusCodes.Status409Conflict),
                _ => throw new CashDrawerMovementsException("نوع الحركة غير معروف.", StatusCodes.Status400BadRequest),
            };
        }
        catch (CashTransferException exception)
        {
            throw new CashDrawerMovementsException(exception.Message, exception.StatusCode);
        }
        catch (CashExpenseException exception)
        {
            throw new CashDrawerMovementsException(exception.Message, exception.StatusCode);
        }
        catch (CashBudgetException exception)
        {
            throw new CashDrawerMovementsException(exception.Message, exception.StatusCode);
        }
    }

    public static CashDrawerMovementsSummary Summarize(IReadOnlyCollection<CashDrawerMovementItem> items)
    {
        var counted = items.Where(item => item.Counted).ToArray();
        decimal Sum(string kind, string? direction = null) =>
            counted.Where(item => item.Kind == kind && (direction is null || item.Direction == direction)).Sum(item => item.Amount);
        return new CashDrawerMovementsSummary(
            items.Count,
            Sum(KindTransfer, "In"),
            -Sum(KindTransfer, "Out"),
            -Sum(KindExpense),
            -Sum(KindBudget),
            counted.Where(item => item.Amount > 0).Sum(item => item.Amount),
            -counted.Where(item => item.Amount < 0).Sum(item => item.Amount),
            counted.Sum(item => item.Amount),
            items.Count(item => item.Kind == KindTransfer && item.Status == "Pending"),
            counted.Sum(item => item.Receipts),
            -Sum(KindSupplierPayment));
    }

    /// <summary>نص الحالة كما يظهر في الجدول والتصدير.</summary>
    public static string StatusText(CashDrawerMovementItem item) => (item.Kind, item.Direction, item.Status) switch
    {
        (KindTransfer, "Out", "Pending") => "بانتظار الاستقبال",
        (KindTransfer, "Out", "Accepted") => "مستلَم",
        (KindTransfer, "Out", "Rejected") => "مرفوض (أُرجع)",
        (KindTransfer, "Out", "ReturnSent") => "إرجاع لا يمس الجرار",
        (KindTransfer, "In", "Pending") => "لم يُستلم بعد",
        (KindTransfer, "In", "Accepted") => "مستلَم",
        (KindTransfer, "In", "Rejected") => "رفضته النقطة",
        (_, _, "Reversal") => "قيد عكس",
        (_, _, "Reversed") => "معكوسة",
        _ => "فعّالة",
    };

    public static string KindText(CashDrawerMovementItem item) => item.Kind switch
    {
        KindTransfer => item.Direction == "In" ? "تحويل وارد" : "تحويل صادر",
        KindExpense => "نفقة",
        KindSupplierPayment => "دفعة تاجر",
        KindBudget => "ميزانية",
        _ => item.Kind,
    };

    // ------------------------------------------------------------------ scope

    internal sealed record Scope(Guid BranchKey, string? BranchName, Guid StationKey, int? StationNumber, string? StationName);

    private static async Task<Scope> ResolveScopeAsync(
        SqlConnection connection,
        PosDeviceContext actor,
        bool manageAll,
        CashDrawerMovementsFilter filter,
        CancellationToken cancellationToken)
    {
        if (filter.BranchId is not null && filter.StationId is null)
        {
            throw new CashDrawerMovementsException("اختر النقطة.", StatusCodes.Status400BadRequest);
        }

        // الافتراض: الفرع والنقطة العاملان على هذا الجهاز.
        var stationId = filter.StationId ?? actor.StationId;
        var branchId = manageAll ? filter.BranchId ?? actor.BranchId : actor.BranchId;
        var branchName = await ScalarAsync<string>(connection, "SELECT TOP (1) BranchName FROM dbo.Branches WHERE BranchID = @id;", branchId, cancellationToken);

        int? number = null;
        string? name = null;
        string? stationBranch = null;
        await using (var command = new SqlCommand(
            """
            SELECT TOP (1) s.StationNumber, s.StationName, b.BranchName, s.BranchID
            FROM dbo.POSStations AS s
            LEFT JOIN dbo.Branches AS b ON b.BranchID = s.BranchID
            WHERE s.StationID = @id;
            """,
            connection))
        {
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = stationId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                number = reader.IsDBNull(0) ? null : Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                name = reader.IsDBNull(1) ? null : reader.GetString(1);
                stationBranch = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (!reader.IsDBNull(3) && reader.GetGuid(3) == branchId)
                {
                    stationBranch = branchName ?? stationBranch;
                }
            }
        }

        if (number is null && stationId != actor.StationId)
        {
            throw new CashDrawerMovementsException("النقطة غير موجودة.", StatusCodes.Status404NotFound);
        }

        if (stationBranch is not null && branchName is not null && stationBranch != branchName)
        {
            throw new CashDrawerMovementsException(
                manageAll ? "النقطة ليست من الفرع المختار." : "المشرف يرى نقاط فرعه فقط.",
                manageAll ? StatusCodes.Status400BadRequest : StatusCodes.Status403Forbidden);
        }

        return new Scope(branchId, branchName ?? stationBranch, stationId, number, name);
    }

    private static async Task<T?> ScalarAsync<T>(SqlConnection connection, string sql, Guid id, CancellationToken cancellationToken) where T : class
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        return await command.ExecuteScalarAsync(cancellationToken) as T;
    }

    internal sealed record BranchOption(Guid Id, string Name);

    internal sealed record StationOption(Guid Id, Guid BranchId, int StationNumber, string Name);

    /// <summary>الفروع بلا تكرار بالاسم، والنقاط لكل فرع بلا تكرار برقمها واسمها.</summary>
    private static async Task<(List<BranchOption> Branches, List<StationOption> Stations)> ReadOptionsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var branches = new List<BranchOption>();
        var stations = new List<StationOption>();
        await using var command = new SqlCommand(
            """
            WITH kept AS (
                SELECT BranchID, BranchName
                FROM (SELECT BranchID, BranchName, ROW_NUMBER() OVER (PARTITION BY BranchName ORDER BY BranchID) AS RowNumber FROM dbo.Branches) AS ranked
                WHERE RowNumber = 1)
            SELECT BranchID, BranchName FROM kept ORDER BY BranchName;

            WITH kept AS (
                SELECT BranchID, BranchName
                FROM (SELECT BranchID, BranchName, ROW_NUMBER() OVER (PARTITION BY BranchName ORDER BY BranchID) AS RowNumber FROM dbo.Branches) AS ranked
                WHERE RowNumber = 1)
            SELECT StationID, BranchID, StationNumber, StationName
            FROM (
                SELECT station.StationID, kept.BranchID, station.StationNumber, station.StationName,
                       ROW_NUMBER() OVER (PARTITION BY kept.BranchID, station.StationNumber, station.StationName ORDER BY station.StationID) AS RowNumber
                FROM dbo.POSStations AS station
                INNER JOIN dbo.Branches AS branch ON branch.BranchID = station.BranchID
                INNER JOIN kept ON kept.BranchName = branch.BranchName
            ) AS ranked
            WHERE RowNumber = 1
            ORDER BY StationNumber, StationName;
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            branches.Add(new BranchOption(reader.GetGuid(0), reader.GetString(1)));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            stations.Add(new StationOption(
                reader.GetGuid(0),
                reader.GetGuid(1),
                Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
                reader.IsDBNull(3) ? "" : reader.GetString(3)));
        }

        return (branches, stations);
    }

    // ------------------------------------------------------------------ reads

    private async Task<(SqlConnection Connection, string Source, string? Notice)> OpenReadAsync(CancellationToken cancellationToken)
    {
        var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        if (settings is null)
        {
            return (await budgets.OpenLocalAsync(cancellationToken), "local", null);
        }

        // نفقات وميزانيات هذا الفرع غير المرحّلة تصل المركز قبل القراءة (التحويلات يرحّلها عاملها كل لحظات).
        try
        {
            await expenses.SynchronizeAsync(cancellationToken);
            await budgets.SynchronizeAsync(cancellationToken);
        }
        catch (SqlException)
        {
            // القراءة تستمر بما وصل.
        }

        var central = await budgets.OpenCentralAsync(cancellationToken);
        return central is null
            ? (await budgets.OpenLocalAsync(cancellationToken), "local", CentralUnreachableNotice)
            : (central, "central", null);
    }

    private static async Task<IReadOnlyList<CashDrawerMovementItem>> ReadItemsAsync(
        SqlConnection connection,
        Scope scope,
        CashDrawerMovementsFilter filter,
        CancellationToken cancellationToken)
    {
        var kind = filter.Kind is KindTransfer or KindExpense or KindBudget or KindSupplierPayment ? filter.Kind : null;
        var parts = new List<string>();

        if ((kind is null or KindTransfer) && await CashTransferService.LocalReadyAsync(connection, cancellationToken))
        {
            var transferReceipts = await CashReceipts.HasColumnAsync(connection, "CashTransfers", cancellationToken)
                ? "t.ReceiptsAmount" : "CAST(0 AS decimal(19, 4))";
            parts.Add(
                $"""
                SELECT CONVERT(nvarchar(36), t.TransferID) + N':out', N'Transfer', N'Out', t.SentAt,
                       -t.Amount,
                       CASE WHEN t.Kind = N'Return' THEN 0 ELSE 1 END,
                       t.FromBranchName, t.FromStationNumber, t.FromStationName,
                       N'إلى: ' + t.ToBranchName + N' — نقطة ' + CONVERT(nvarchar(12), t.ToStationNumber) + N' ' + t.ToStationName,
                       CASE WHEN t.Status = N'Rejected' AND t.RejectReason IS NOT NULL
                            THEN COALESCE(t.Note + N' — ', N'') + N'سبب الرفض: ' + t.RejectReason ELSE t.Note END,
                       t.SentByName,
                       CASE WHEN t.Kind = N'Return' THEN N'ReturnSent' ELSE t.Status END,
                       t.ReferenceNumber, t.TransferID,
                       CASE WHEN t.Kind = N'Transfer' AND t.Status = N'Pending' THEN 1 ELSE 0 END,
                       -{transferReceipts}
                FROM dbo.CashTransfers AS t
                WHERE t.FromStationID IN (SELECT StationID FROM @stations) AND t.SentAt >= @start AND t.SentAt < @end
                UNION ALL
                SELECT CONVERT(nvarchar(36), t.TransferID) + N':in', N'Transfer', N'In', COALESCE(t.ReceivedAt, t.SentAt),
                       t.Amount,
                       CASE WHEN t.Status = N'Accepted' THEN 1 ELSE 0 END,
                       t.ToBranchName, t.ToStationNumber, t.ToStationName,
                       N'من: ' + t.FromBranchName + N' — نقطة ' + CONVERT(nvarchar(12), t.FromStationNumber) + N' ' + t.FromStationName
                           + CASE WHEN t.Kind = N'Return' THEN N' (إرجاع تحويل مرفوض)' ELSE N'' END,
                       CASE WHEN t.Status = N'Rejected' AND t.RejectReason IS NOT NULL
                            THEN COALESCE(t.Note + N' — ', N'') + N'سبب الرفض: ' + t.RejectReason ELSE t.Note END,
                       COALESCE(t.ReceivedByName, t.SentByName),
                       t.Status,
                       t.ReferenceNumber, t.TransferID,
                       CASE WHEN t.Kind = N'Transfer' AND t.Status = N'Pending' THEN 1 ELSE 0 END,
                       {transferReceipts}
                FROM dbo.CashTransfers AS t
                WHERE t.ToStationID IN (SELECT StationID FROM @stations)
                  AND COALESCE(t.ReceivedAt, t.SentAt) >= @start AND COALESCE(t.ReceivedAt, t.SentAt) < @end
                """);
        }

        if ((kind is null or KindExpense or KindSupplierPayment) && await CashExpenseService.LocalReadyAsync(connection, cancellationToken))
        {
            parts.Add(ExpenseRowsSql(
                kind,
                await CashExpenseService.HasReversalColumnAsync(connection, cancellationToken) ? "ReversalOfExpenseID" : null));
        }

        if ((kind is null or KindBudget) && await CashBudgetService.LocalReadyAsync(connection, cancellationToken))
        {
            parts.Add(CashRowsSql(
                "CashBudgets", "BudgetID", "PaidAt", N("Budget"),
                await CashBudgetService.HasReversalColumnAsync(connection, cancellationToken) ? "ReversalOfBudgetID" : null,
                await CashReceipts.HasColumnAsync(connection, "CashBudgets", cancellationToken) ? "e.ReceiptsAmount" : null));
        }

        if (parts.Count == 0)
        {
            return [];
        }

        var sql = new StringBuilder(
            """
            DECLARE @stations TABLE (StationID uniqueidentifier NOT NULL PRIMARY KEY);
            -- النقطة نفسها قد تظهر بأكثر من معرّف بين القواعد: نفس الفرع (بالاسم) ونفس الرقم والاسم.
            INSERT INTO @stations (StationID)
            SELECT DISTINCT same.StationID
            FROM dbo.POSStations AS chosen
            INNER JOIN dbo.Branches AS chosenBranch ON chosenBranch.BranchID = chosen.BranchID
            INNER JOIN dbo.POSStations AS same ON same.StationNumber = chosen.StationNumber AND same.StationName = chosen.StationName
            INNER JOIN dbo.Branches AS sameBranch ON sameBranch.BranchID = same.BranchID AND sameBranch.BranchName = chosenBranch.BranchName
            WHERE chosen.StationID = @station;
            IF NOT EXISTS (SELECT 1 FROM @stations WHERE StationID = @station)
                INSERT INTO @stations (StationID) VALUES (@station);

            """);
        sql.Append(CultureInfo.InvariantCulture, $"SELECT TOP ({MaxRows}) * FROM (\n");
        sql.Append(string.Join("\nUNION ALL\n", parts));
        sql.Append("\n) AS moves (MoveID, Kind, Direction, At, Amount, Counted, BranchName, StationNumber, StationName, Counterpart, Note, UserName, Status, Reference, SourceID, Rejectable, Receipts)\nORDER BY At DESC, MoveID;");

        await using var command = new SqlCommand(sql.ToString(), connection);
        command.Parameters.Add("@station", SqlDbType.UniqueIdentifier).Value = scope.StationKey;
        command.Parameters.Add("@start", SqlDbType.DateTime2).Value = filter.StartUtc;
        command.Parameters.Add("@end", SqlDbType.DateTime2).Value = filter.EndUtc;
        var rows = new List<CashDrawerMovementItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CashDrawerMovementItem(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
                reader.GetDecimal(4),
                Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture) == 1,
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? "" : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? "" : reader.GetString(11),
                reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.GetGuid(14),
                Convert.ToInt32(reader.GetValue(15), CultureInfo.InvariantCulture) == 1,
                reader.GetDecimal(16)));
        }

        return rows;
    }

    private static string N(string text) => "N'" + text + "'";

    /// <summary>
    /// سطور CashExpenses: دفعات التجار النقدية (وجهة «دفع تاجر») نوع مستقل «SupplierPayment» لا يُرفض من هنا
    /// (يُلغى من «رصيد التاجر»)، ودفعة مستحقات الموظف تُعكس من «الرواتب والمستحقات» فقط، والباقي نفقات. الأثر على الجرار واحد.
    /// </summary>
    public static string ExpenseRowsSql(string? kind, string? reversalColumn)
    {
        var supplier = "N'" + CashExpenseService.SupplierPaymentDestinationId.ToString("D").ToUpperInvariant() + "'";
        var wages = "N'" + CashExpenseService.EmployeeWagesDestinationId.ToString("D").ToUpperInvariant() + "'";
        var kindLiteral = $"CASE WHEN e.DestinationID = {supplier} THEN N'{KindSupplierPayment}' ELSE N'{KindExpense}' END";
        var only = kind switch
        {
            KindExpense => $"e.DestinationID <> {supplier}",
            KindSupplierPayment => $"e.DestinationID = {supplier}",
            _ => null,
        };
        return CashRowsSql("CashExpenses", "ExpenseID", "SpentAt", kindLiteral, reversalColumn, extraWhere: only, notRejectableWhen: $"e.DestinationID IN ({supplier}, {wages})");
    }

    /// <summary>سطور النفقات أو الميزانيات: المبلغ يخرج من الجرار (قيد العكس سالب فيعيده).</summary>
    public static string CashRowsSql(
        string table,
        string idColumn,
        string atColumn,
        string kindLiteral,
        string? reversalColumn,
        string? receiptsExpression = null,
        string? extraWhere = null,
        string? notRejectableWhen = null)
    {
        var receipts = receiptsExpression is null ? "CAST(0 AS decimal(19, 4))" : "-" + receiptsExpression;
        var status = reversalColumn is null
            ? "N'Active'"
            : $"CASE WHEN e.{reversalColumn} IS NOT NULL THEN N'Reversal' WHEN EXISTS (SELECT 1 FROM dbo.{table} AS r WHERE r.{reversalColumn} = e.{idColumn}) THEN N'Reversed' ELSE N'Active' END";
        var rejectable = reversalColumn is null
            ? "0"
            : $"CASE WHEN {(notRejectableWhen is null ? "" : $"NOT ({notRejectableWhen}) AND ")}e.Amount > 0 AND e.{reversalColumn} IS NULL AND NOT EXISTS (SELECT 1 FROM dbo.{table} AS r2 WHERE r2.{reversalColumn} = e.{idColumn}) THEN 1 ELSE 0 END";
        return
            $"""
            SELECT CONVERT(nvarchar(36), e.{idColumn}), {kindLiteral}, N'Out', e.{atColumn}, -e.Amount, 1,
                   b.BranchName, st.StationNumber, st.StationName, e.DestinationName, e.Note, e.UserName,
                   {status}, CAST(NULL AS nvarchar(40)), e.{idColumn},
                   {rejectable},
                   {receipts}
            FROM dbo.{table} AS e
            LEFT JOIN dbo.Branches AS b ON b.BranchID = e.BranchID
            LEFT JOIN dbo.POSStations AS st ON st.StationID = e.POSStationID
            WHERE e.POSStationID IN (SELECT StationID FROM @stations) AND e.{atColumn} >= @start AND e.{atColumn} < @end{(extraWhere is null ? "" : " AND " + extraWhere)}
            """;
    }
}
