using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Sales;

public sealed record CashExpenseReviewFilter(
    DateTime StartUtc,
    DateTime EndUtc,
    Guid? BranchId,
    Guid? StationId,
    Guid? DestinationId,
    Guid? UserId,
    string? Status,
    string? Search);

public sealed record CashExpenseReviewItem(
    Guid ExpenseId,
    Guid BranchId,
    string? BranchName,
    int? StationNumber,
    string? StationName,
    Guid DestinationId,
    string Destination,
    decimal Amount,
    string? Note,
    Guid UserId,
    string UserName,
    DateTime SpentAt,
    bool Relayed,
    Guid? ReversalOf,
    Guid? ReversedBy,
    DateTime? ReversedAt,
    string? ReversedByName);

public sealed record CashExpenseReviewSummary(int Count, decimal Total, int ReversedCount, decimal Reversed, decimal Net);

/// <summary>
/// «التدقيق والمراجعة ← النفقات»: استعراض نفقات الجرار وعكسها. لا حذف: العكس قيد نفقة إضافي بالسالب
/// (ReversalOfExpenseID) على نفس الفرع والنقطة، فيرتفع المتوقع في الجرار ويصير صافي النفقة صفراً.
/// المدير والمشرف يريان كل الفروع (AuditReviewAccess)، ومن عنده مراجعة الجرد فقط يرى فرعه.
/// </summary>
public sealed class CashExpenseReviewService(SqlConnectionFactory connections, SyncEndpointStore endpoints, CashExpenseService expenses)
{
    public const int MaxRows = 2000;
    public const string StatusActive = "Active";
    public const string StatusReversed = "Reversed";
    public const string StatusReversal = "Reversal";

    internal const string CentralUnreachableNotice =
        "تعذر الوصول إلى الإدارة المركزية. تظهر نفقات هذا الفرع فقط.";

    public async Task<object> ListAsync(PosDeviceContext actor, bool manageAll, bool canReverse, CashExpenseReviewFilter filter, CancellationToken cancellationToken)
    {
        var (connection, source, notice) = await OpenReadAsync(cancellationToken);
        await using var lease = connection;
        var ready = await CashExpenseService.LocalReadyAsync(connection, cancellationToken);
        var reversible = ready && await CashExpenseService.HasReversalColumnAsync(connection, cancellationToken);
        var items = ready ? await ReadItemsAsync(connection, actor, manageAll, filter, reversible, cancellationToken) : [];
        var destinations = ready
            ? (await CashExpenseService.ReadDestinationsAsync(connection, cancellationToken)).Where(row => !CashExpenseService.HasOwnScreen(row.DestinationId)).Select(row => new { id = row.DestinationId, name = row.Name }).ToArray()
            : [];
        return new
        {
            source,
            notice = ready ? notice : "النفقات غير مفعّلة بعد على هذه القاعدة.",
            canManageAll = manageAll,
            canReverse = canReverse && reversible,
            scopedBranchId = manageAll ? (Guid?)null : actor.BranchId,
            scopedBranchName = manageAll ? null : await BranchNameAsync(connection, actor.BranchId, cancellationToken),
            truncated = items.Count >= MaxRows,
            summary = Summarize(items),
            items,
            options = new
            {
                destinations,
                lists = await CashDrawerService.ReviewOptionsAsync(connection, cancellationToken),
            },
        };
    }

    public async Task<(IReadOnlyList<CashExpenseReviewItem> Items, CashExpenseReviewSummary Summary, string Source)> ExportAsync(
        PosDeviceContext actor,
        bool manageAll,
        CashExpenseReviewFilter filter,
        CancellationToken cancellationToken)
    {
        var (connection, source, _) = await OpenReadAsync(cancellationToken);
        await using var lease = connection;
        if (!await CashExpenseService.LocalReadyAsync(connection, cancellationToken))
        {
            return ([], Summarize([]), source);
        }

        var reversible = await CashExpenseService.HasReversalColumnAsync(connection, cancellationToken);
        var items = await ReadItemsAsync(connection, actor, manageAll, filter, reversible, cancellationToken);
        return (items, Summarize(items), source);
    }

    /// <summary>
    /// «عكس النفقة»: قيد إضافي بقيمة سالبة. يُكتب على قاعدة هذا الجهاز إن كانت النفقة فيها (فيُرحَّل للمركز كالعادة)،
    /// وإلا على المركز مُرحَّلاً، ويسحبه فرع النفقة في المزامنة التالية فيرتفع المتوقع في جراره.
    /// </summary>
    public Task<object> ReverseAsync(PosDeviceContext actor, bool manageAll, Guid expenseId, string? reason, CancellationToken cancellationToken) =>
        ReverseCoreAsync(actor, manageAll, expenseId, reason, PaymentKind.Expense, cancellationToken);

    /// <summary>من إلغاء دفعة تاجر نقدية: يعكس صف «دفع تاجر» في الجرار (لا يُعكس من شاشة النفقات وحدها).</summary>
    public Task<object> ReverseSupplierPaymentAsync(PosDeviceContext actor, Guid expenseId, string? reason, CancellationToken cancellationToken) =>
        ReverseCoreAsync(actor, manageAll: true, expenseId, reason, PaymentKind.Supplier, cancellationToken);

    /// <summary>من عكس دفعة موظف في «الرواتب والمستحقات»: يعيد النقد للجرار الذي خرج منه.</summary>
    public Task<object> ReverseEmployeePaymentAsync(PosDeviceContext actor, Guid expenseId, string? reason, CancellationToken cancellationToken) =>
        ReverseCoreAsync(actor, manageAll: true, expenseId, reason, PaymentKind.Employee, cancellationToken);

    private enum PaymentKind { Expense, Supplier, Employee }

    private async Task<object> ReverseCoreAsync(PosDeviceContext actor, bool manageAll, Guid expenseId, string? reason, PaymentKind kind, CancellationToken cancellationToken)
    {
        if (expenseId == Guid.Empty)
        {
            throw new CashExpenseException("النفقة غير موجودة.", StatusCodes.Status404NotFound);
        }

        var note = ReversalNote(reason);
        await using var local = await expenses.OpenLocalAsync(cancellationToken);
        var direct = XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null;
        SqlConnection? central = null;
        try
        {
            SqlConnection target = local;
            var relayed = direct;
            var original = await ReadOriginalAsync(local, expenseId, cancellationToken);
            if (original is null)
            {
                central = await expenses.OpenCentralAsync(cancellationToken)
                    ?? throw new CashExpenseException("تعذر الوصول إلى الإدارة المركزية. أعد المحاولة بعد قليل.", StatusCodes.Status503ServiceUnavailable);
                original = await ReadOriginalAsync(central, expenseId, cancellationToken)
                    ?? throw new CashExpenseException("النفقة غير موجودة.", StatusCodes.Status404NotFound);
                target = central;
                relayed = true;
            }

            if (!manageAll && !await SameBranchAsync(target, actor.BranchId, (Guid)original["BranchID"]!, cancellationToken))
            {
                throw new CashExpenseException("المشرف يعكس نفقات فرعه فقط.", StatusCodes.Status403Forbidden);
            }

            var destination = original["DestinationID"] as Guid?;
            if (kind != PaymentKind.Employee && destination == CashExpenseService.EmployeeWagesDestinationId)
            {
                throw new CashExpenseException("هذه دفعة مستحقات موظف. اعكسها من «الرواتب والمستحقات» فيعود المبلغ للجرار ولحسابه.", StatusCodes.Status409Conflict);
            }

            if (kind != PaymentKind.Supplier && destination == CashExpenseService.SupplierPaymentDestinationId)
            {
                throw new CashExpenseException("هذه دفعة نقدية لتاجر. ألغِها من شاشة «دفع التجار» فيعود المبلغ للجرار.", StatusCodes.Status409Conflict);
            }

            if (original["ReversalOfExpenseID"] is Guid)
            {
                throw new CashExpenseException("هذا قيد عكس، ولا يُعكس.", StatusCodes.Status409Conflict);
            }

            var amount = (decimal)original["Amount"]!;
            if (amount <= 0m)
            {
                throw new CashExpenseException("لا يمكن عكس هذه النفقة.", StatusCodes.Status409Conflict);
            }

            // عكس مسبق هنا، أو على المركز ولم يصل بعد.
            if (await ReversalOfAsync(target, expenseId, cancellationToken) is not null)
            {
                throw new CashExpenseException("هذه النفقة معكوسة مسبقاً.", StatusCodes.Status409Conflict);
            }

            if (target == local && !direct)
            {
                central = await expenses.OpenCentralAsync(cancellationToken);
                if (central is not null)
                {
                    try
                    {
                        if (await CashExpenseService.HasReversalColumnAsync(central, cancellationToken)
                            && await ReversalOfAsync(central, expenseId, cancellationToken) is not null)
                        {
                            await expenses.SynchronizeAsync(cancellationToken);
                            throw new CashExpenseException("هذه النفقة معكوسة مسبقاً.", StatusCodes.Status409Conflict);
                        }
                    }
                    catch (SqlException)
                    {
                        // المركز غير محدّث أو انقطع: العكس محلي ويُرحَّل لاحقاً.
                    }
                }
            }

            var reversalId = Guid.NewGuid();
            var row = new Dictionary<string, object?>
            {
                ["ExpenseID"] = reversalId,
                ["BusinessID"] = original["BusinessID"],
                ["BranchID"] = original["BranchID"],
                ["POSStationID"] = original["POSStationID"],
                ["DeviceID"] = original["DeviceID"],
                ["CashSessionID"] = await CashExpenseService.TargetSessionAsync(
                    target, (Guid)original["BranchID"]!, (Guid)original["DeviceID"]!, original["CashSessionID"] as Guid?, cancellationToken),
                ["DestinationID"] = original["DestinationID"],
                ["DestinationName"] = original["DestinationName"],
                ["Amount"] = -amount,
                ["Note"] = note,
                ["UserID"] = actor.UserId,
                ["UserName"] = Trim(string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : actor.DisplayName.Trim(), 150),
                ["SpentAt"] = DateTime.UtcNow,
                ["ReversalOfExpenseID"] = expenseId,
            };
            await InsertReversalAsync(target, row, relayed, cancellationToken);

            if (target == local && !direct)
            {
                await expenses.SynchronizeAsync(cancellationToken);
            }

            return new
            {
                reversalId,
                amount = -amount,
                onCentral = target != local,
                message = target != local
                    ? "تم عكس النفقة. يعود المبلغ إلى جرار الفرع عند مزامنته التالية."
                    : "تم عكس النفقة وأُعيد المبلغ إلى الجرار.",
            };
        }
        finally
        {
            if (central is not null)
            {
                await central.DisposeAsync();
            }
        }
    }

    public static string ReversalNote(string? reason)
    {
        var text = (reason ?? "").Trim();
        var note = text.Length == 0 ? "عكس نفقة" : $"عكس نفقة: {text}";
        return Trim(note, CashExpenseService.MaxNoteLength);
    }

    public static CashExpenseReviewSummary Summarize(IReadOnlyCollection<CashExpenseReviewItem> items)
    {
        var originals = items.Where(item => item.ReversalOf is null).ToArray();
        var reversals = items.Where(item => item.ReversalOf is not null).ToArray();
        return new CashExpenseReviewSummary(
            originals.Length,
            originals.Sum(item => item.Amount),
            originals.Count(item => item.ReversedBy is not null),
            -reversals.Sum(item => item.Amount),
            items.Sum(item => item.Amount));
    }

    public static bool MatchesStatus(CashExpenseReviewItem item, string? status) => status switch
    {
        StatusActive => item.ReversalOf is null && item.ReversedBy is null,
        StatusReversed => item.ReversalOf is null && item.ReversedBy is not null,
        StatusReversal => item.ReversalOf is not null,
        _ => true,
    };

    private static string Trim(string text, int max) => text.Length > max ? text[..max] : text;

    // ------------------------------------------------------------------ reads

    private async Task<(SqlConnection Connection, string Source, string? Notice)> OpenReadAsync(CancellationToken cancellationToken)
    {
        var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        if (settings is null)
        {
            return (await expenses.OpenLocalAsync(cancellationToken), "local", null);
        }

        // نفقات هذا الفرع غير المرحّلة تصل المركز قبل القراءة.
        await expenses.SynchronizeAsync(cancellationToken);
        var central = await expenses.OpenCentralAsync(cancellationToken);
        return central is null
            ? (await expenses.OpenLocalAsync(cancellationToken), "local", CentralUnreachableNotice)
            : (central, "central", null);
    }

    private static async Task<IReadOnlyList<CashExpenseReviewItem>> ReadItemsAsync(
        SqlConnection connection,
        PosDeviceContext actor,
        bool manageAll,
        CashExpenseReviewFilter filter,
        bool reversible,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand { Connection = connection };
        // دفعات التجار النقدية (وجهة «دفع تاجر») ليست نفقات: تظهر في «حركات الجرار» ورصيد التاجر فقط.
        var where = new List<string> { "e.SpentAt >= @start", "e.SpentAt < @end", "e.DestinationID NOT IN (@supplierPayment, @wages)" };
        // دفعات مستحقات الموظفين مبالغ خاصة: تظهر لمن له صلاحية «الرواتب والمستحقات» فقط.
        command.Parameters.Add("@wages", SqlDbType.UniqueIdentifier).Value = CashExpenseService.EmployeeWagesDestinationId;
        command.Parameters.Add("@supplierPayment", SqlDbType.UniqueIdentifier).Value = CashExpenseService.SupplierPaymentDestinationId;
        command.Parameters.Add("@start", SqlDbType.DateTime2).Value = filter.StartUtc;
        command.Parameters.Add("@end", SqlDbType.DateTime2).Value = filter.EndUtc;

        // المشرف يرى فرعه فقط (الفرع بالاسم، لأن الفرع الواحد قد يظهر بأكثر من معرّف بين القواعد).
        var branch = manageAll ? filter.BranchId : actor.BranchId;
        if (branch is not null)
        {
            where.Add(
                """
                (e.BranchID = @branch OR e.BranchID IN (
                    SELECT same.BranchID FROM dbo.Branches AS chosen
                    INNER JOIN dbo.Branches AS same ON same.BranchName = chosen.BranchName
                    WHERE chosen.BranchID = @branch))
                """);
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branch.Value;
        }

        if (filter.StationId is not null)
        {
            where.Add(
                """
                (e.POSStationID = @station OR e.POSStationID IN (
                    SELECT same.StationID FROM dbo.POSStations AS chosen
                    INNER JOIN dbo.POSStations AS same
                        ON same.StationNumber = chosen.StationNumber AND same.StationName = chosen.StationName
                    WHERE chosen.StationID = @station))
                """);
            command.Parameters.Add("@station", SqlDbType.UniqueIdentifier).Value = filter.StationId.Value;
        }

        if (filter.DestinationId is not null)
        {
            where.Add("e.DestinationID = @destination");
            command.Parameters.Add("@destination", SqlDbType.UniqueIdentifier).Value = filter.DestinationId.Value;
        }

        if (filter.UserId is not null)
        {
            where.Add("e.UserID = @user");
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = filter.UserId.Value;
        }

        var search = (filter.Search ?? "").Trim();
        if (search.Length > 0)
        {
            where.Add("(e.Note LIKE @search OR e.DestinationName LIKE @search OR e.UserName LIKE @search)");
            command.Parameters.Add("@search", SqlDbType.NVarChar, 120).Value = "%" + EscapeLike(search.Length > 100 ? search[..100] : search) + "%";
        }

        var reversal = reversible
            ? """
              e.ReversalOfExpenseID, rev.ExpenseID, rev.SpentAt, rev.UserName
              FROM dbo.CashExpenses AS e
              OUTER APPLY (
                  SELECT TOP (1) r.ExpenseID, r.SpentAt, r.UserName
                  FROM dbo.CashExpenses AS r
                  WHERE r.ReversalOfExpenseID = e.ExpenseID
                  ORDER BY r.SpentAt) AS rev
              """
            : """
              CAST(NULL AS uniqueidentifier), CAST(NULL AS uniqueidentifier), CAST(NULL AS datetime2), CAST(NULL AS nvarchar(150))
              FROM dbo.CashExpenses AS e
              """;
        command.CommandText =
            $"""
            SELECT TOP ({MaxRows})
                e.ExpenseID, e.BranchID, b.BranchName, st.StationNumber, st.StationName, e.DestinationID, e.DestinationName,
                e.Amount, e.Note, e.UserID, e.UserName, e.SpentAt, CASE WHEN e.RelayedAt IS NULL THEN 0 ELSE 1 END,
                {reversal}
            LEFT JOIN dbo.Branches AS b ON b.BranchID = e.BranchID
            LEFT JOIN dbo.POSStations AS st ON st.StationID = e.POSStationID
            WHERE {string.Join(" AND ", where)}
            ORDER BY e.SpentAt DESC, e.ExpenseID;
            """;
        var rows = new List<CashExpenseReviewItem>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new CashExpenseReviewItem(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetGuid(5),
                    reader.GetString(6),
                    reader.GetDecimal(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.GetGuid(9),
                    reader.GetString(10),
                    DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc),
                    reader.GetInt32(12) == 1,
                    reader.IsDBNull(13) ? null : reader.GetGuid(13),
                    reader.IsDBNull(14) ? null : reader.GetGuid(14),
                    reader.IsDBNull(15) ? null : DateTime.SpecifyKind(reader.GetDateTime(15), DateTimeKind.Utc),
                    reader.IsDBNull(16) ? null : reader.GetString(16)));
            }
        }

        return rows.Where(item => MatchesStatus(item, filter.Status)).ToArray();
    }

    private static string EscapeLike(string text) =>
        text.Replace("[", "[[]", StringComparison.Ordinal).Replace("%", "[%]", StringComparison.Ordinal).Replace("_", "[_]", StringComparison.Ordinal);

    private static async Task<Dictionary<string, object?>?> ReadOriginalAsync(SqlConnection connection, Guid expenseId, CancellationToken cancellationToken)
    {
        if (!await CashExpenseService.LocalReadyAsync(connection, cancellationToken))
        {
            return null;
        }

        if (!await CashExpenseService.HasReversalColumnAsync(connection, cancellationToken))
        {
            throw new CashExpenseException("حدّث قاعدة البيانات أولاً (عكس النفقات غير مفعّل بعد).", StatusCodes.Status409Conflict);
        }

        await using var command = new SqlCommand(
            $"SELECT {CashExpenseService.CopyColumns}, ReversalOfExpenseID FROM dbo.CashExpenses WHERE ExpenseID = @id;",
            connection);
        command.Parameters.AddWithValue("@id", expenseId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var row = new Dictionary<string, object?>();
        for (var index = 0; index < reader.FieldCount; index++)
        {
            row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
        }

        return row;
    }

    private static async Task<Guid?> ReversalOfAsync(SqlConnection connection, Guid expenseId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT TOP (1) ExpenseID FROM dbo.CashExpenses WHERE ReversalOfExpenseID = @id;", connection);
        command.Parameters.AddWithValue("@id", expenseId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    private static async Task InsertReversalAsync(SqlConnection connection, IReadOnlyDictionary<string, object?> row, bool relayed, CancellationToken cancellationToken)
    {
        var names = row.Keys.ToArray();
        await using var insert = new SqlCommand(
            $"""
            INSERT INTO dbo.CashExpenses ({string.Join(", ", names)}, RelayedAt)
            VALUES ({string.Join(", ", names.Select(name => "@" + name))}, {(relayed ? "SYSUTCDATETIME()" : "NULL")});
            """,
            connection);
        foreach (var name in names)
        {
            if (name == "Amount")
            {
                CashExpenseService.AddMoney(insert, "@Amount", (decimal)row[name]!);
            }
            else if (name == "SpentAt")
            {
                insert.Parameters.Add("@SpentAt", SqlDbType.DateTime2).Value = row[name]!;
            }
            else
            {
                insert.Parameters.AddWithValue("@" + name, row[name] ?? DBNull.Value);
            }
        }

        try
        {
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            throw new CashExpenseException("هذه النفقة معكوسة مسبقاً.", StatusCodes.Status409Conflict);
        }
    }

    private static async Task<bool> SameBranchAsync(SqlConnection connection, Guid mine, Guid theirs, CancellationToken cancellationToken)
    {
        if (mine == theirs)
        {
            return true;
        }

        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.Branches AS a INNER JOIN dbo.Branches AS b ON a.BranchName = b.BranchName
                WHERE a.BranchID = @mine AND b.BranchID = @theirs) THEN 1 ELSE 0 END;
            """,
            connection);
        command.Parameters.AddWithValue("@mine", mine);
        command.Parameters.AddWithValue("@theirs", theirs);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<string?> BranchNameAsync(SqlConnection connection, Guid branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT BranchName FROM dbo.Branches WHERE BranchID = @id;", connection);
        command.Parameters.AddWithValue("@id", branchId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}
