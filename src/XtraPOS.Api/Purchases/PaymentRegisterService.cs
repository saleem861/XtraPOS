using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Purchases;

/// <summary>ما يراه المستخدم في «الدفعات» غير دفعات التجار: كل الفروع، أو فرعه، أو لا شيء.</summary>
public sealed record PaymentRegisterAccess(bool AllBranches, bool OwnBranch, bool SalaryAdvances);

/// <summary>
/// «الفواتير والتجار ← الدفعات»: سجل واحد لكل ما دُفع من الشركة، قراءة من المركز فقط:
/// دفعات التجار (نقدي وشيك وشيك خارجي)، والنفقات، ومرتجعات الزبائن النقدية، ومعها الحركات الداخلية
/// (الميزانيات وتحويلات النقاط) معروضة وخارج الإجمالي.
/// الدفعة النقدية للتاجر تُقرأ من SupplierPayments وحدها، وصفها المقابل في CashExpenses («دفع تاجر») يُستثنى فلا تتكرر.
/// </summary>
public sealed class PaymentRegisterService(
    InventoryCountService counting,
    CashExpenseService expenses,
    CashBudgetService budgets)
{
    /// <summary>أقصى ما يُعرض من سطور. الإجماليات تُحسب على كل المقروء.</summary>
    public const int MaxRows = 1000;
    private const int MaxRead = 20_000;
    private const string CentralRequired = "المركز غير متاح الآن. سجل الدفعات يُقرأ من المركز.";

    public sealed record Register(
        IReadOnlyList<PaymentRegisterItem> Items,
        PaymentRegisterSummary Summary,
        bool ReadTruncated,
        IReadOnlyList<string> Branches,
        IReadOnlyList<string> Banks,
        IReadOnlyList<string> Points,
        IReadOnlyList<string> Users);

    public async Task<object> ListAsync(PosDeviceContext actor, PaymentRegisterAccess access, PaymentRegisterFilter filter, CancellationToken cancellationToken)
    {
        var register = await ReadAsync(actor, access, filter, cancellationToken);
        return new
        {
            from = filter.From,
            to = filter.To,
            total = register.Items.Count,
            truncated = register.Items.Count > MaxRows || register.ReadTruncated,
            totalsComplete = !register.ReadTruncated,
            // غير المراجع يرى دفعات التجار وحدها، أو معها حركات فرعه.
            scope = access.AllBranches ? "all" : access.OwnBranch ? "branch" : "suppliers",
            summary = register.Summary,
            items = register.Items.Take(MaxRows),
            options = new { branches = register.Branches, banks = register.Banks, points = register.Points, users = register.Users },
        };
    }

    public async Task<Register> ReadAsync(PosDeviceContext actor, PaymentRegisterAccess access, PaymentRegisterFilter filter, CancellationToken cancellationToken)
    {
        await PublishBranchRowsAsync(cancellationToken);
        await using var central = await counting.OpenCentralAsync(cancellationToken)
            ?? throw new PurchaseException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        try
        {
            return await ReadAsync(central, actor, access, filter, cancellationToken);
        }
        catch (SqlException)
        {
            throw new PurchaseException("تعذر قراءة الدفعات من المركز الآن. أعد المحاولة.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<Register> ReadAsync(
        SqlConnection central,
        PosDeviceContext actor,
        PaymentRegisterAccess access,
        PaymentRegisterFilter filter,
        CancellationToken cancellationToken)
    {
        var zone = SalesInquiryEndpoints.BusinessZone();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
        var rows = new List<PaymentRegisterItem>();
        var truncated = false;

        async Task AddAsync(Task<List<PaymentRegisterItem>> read)
        {
            var part = await read;
            truncated |= part.Count >= MaxRead;
            rows.AddRange(part);
        }

        bool Wants(string kind) => PaymentRegisterRules.KindMatches(kind, filter.Kind);

        if (Wants(PaymentRegisterRules.Supplier)) await AddAsync(ReadSuppliersAsync(central, actor.BusinessId, filter, cancellationToken));

        // فلتر يخص الشيكات (رقم، بنك، استحقاق): باقي الأنواع نقدية كلها فلا تُقرأ.
        if ((access.AllBranches || access.OwnBranch) && !PaymentRegisterRules.ChequesOnly(filter))
        {
            var scope = new Scope(actor.BusinessId, access.AllBranches ? null : actor.BranchId, zone, SalesInquiryLocal.LocalDayBounds(filter.From, filter.To, zone));
            if (Wants(PaymentRegisterRules.Expense) && await CashExpenseService.LocalReadyAsync(central, cancellationToken))
                await AddAsync(ReadExpensesAsync(central, scope, access.SalaryAdvances, cancellationToken));
            if (Wants(PaymentRegisterRules.Refund)) await AddAsync(ReadRefundsAsync(central, scope, cancellationToken));
            if (Wants(PaymentRegisterRules.Budget) && await CashBudgetService.LocalReadyAsync(central, cancellationToken))
                await AddAsync(ReadBudgetsAsync(central, scope, cancellationToken));
            if (Wants(PaymentRegisterRules.Transfer) && await CashTransferService.LocalReadyAsync(central, cancellationToken))
                await AddAsync(ReadTransfersAsync(central, scope, cancellationToken));
        }

        var items = rows
            .Where(item => PaymentRegisterRules.Matches(item, filter, today))
            .OrderByDescending(item => filter.DateBy == PaymentRegisterRules.DateByDue ? item.DueDate ?? item.Date : item.Date)
            .ThenByDescending(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToList();
        return new Register(
            items,
            PaymentRegisterRules.Summarize(items, today),
            truncated,
            await NamesAsync(central, "SELECT DISTINCT BranchName FROM dbo.Branches WHERE BusinessID = @business AND BranchName IS NOT NULL ORDER BY BranchName;", actor.BusinessId, cancellationToken),
            await BankNamesAsync(central, actor.BusinessId, cancellationToken),
            Distinct(rows.Select(item => item.Point)),
            Distinct(rows.Select(item => item.UserName)));
    }

    private sealed record Scope(Guid BusinessId, Guid? BranchId, TimeZoneInfo Zone, (DateTime StartUtc, DateTime EndUtc) Period)
    {
        /// <summary>الفرع بالاسم: الفرع الواحد قد يظهر بأكثر من معرّف بين القواعد.</summary>
        public string BranchClause(string column) => BranchId is null
            ? ""
            : $"""
               AND ({column} = @branch OR {column} IN (
                    SELECT same.BranchID FROM dbo.Branches AS chosen
                    INNER JOIN dbo.Branches AS same ON same.BranchName = chosen.BranchName
                    WHERE chosen.BranchID = @branch))
              """;

        public DateOnly Day(DateTime utc) =>
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone));

        public SqlCommand Command(string sql, SqlConnection connection)
        {
            var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@max", SqlDbType.Int).Value = MaxRead;
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = BusinessId;
            command.Parameters.Add("@start", SqlDbType.DateTime2).Value = Period.StartUtc;
            command.Parameters.Add("@end", SqlDbType.DateTime2).Value = Period.EndUtc;
            if (BranchId is Guid branch) command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branch;
            return command;
        }
    }

    // ------------------------------------------------------------------ المصادر

    private static async Task<List<PaymentRegisterItem>> ReadSuppliersAsync(SqlConnection central, Guid businessId, PaymentRegisterFilter filter, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(central, "dbo.SupplierPayments", null, cancellationToken)) return [];
        var methods = await ExistsAsync(central, "dbo.SupplierPayments", "ChequeSource", cancellationToken);
        var notes = await ExistsAsync(central, "dbo.SupplierPayments", "Notes", cancellationToken);
        var cheque = SupplierPaymentRules.CleanChequeNumber(filter.Cheque);
        // رقم الشيك يبحث في كل الفترات: من يحمل الشيك لا يعرف تاريخ تسجيله.
        var where = cheque.Length > 0
            ? "CHARINDEX(@cheque, pay.ChequeNumber) > 0"
            : filter.DateBy == PaymentRegisterRules.DateByDue
                ? "pay.DueDate >= @from AND pay.DueDate <= @to"
                : "pay.PaymentDate >= @from AND pay.PaymentDate <= @to";

        SqlCommand Command(string sql)
        {
            var command = new SqlCommand(sql, central);
            command.Parameters.Add("@max", SqlDbType.Int).Value = MaxRead;
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@from", SqlDbType.Date).Value = filter.From.ToDateTime(TimeOnly.MinValue);
            command.Parameters.Add("@to", SqlDbType.Date).Value = filter.To.ToDateTime(TimeOnly.MinValue);
            command.Parameters.Add("@cheque", SqlDbType.NVarChar, 100).Value = cheque;
            return command;
        }

        var invoices = new Dictionary<Guid, List<PaymentRegisterInvoice>>();
        await using (var command = Command(
            $"""
            SELECT alloc.PaymentID, alloc.Amount,
                   (SELECT TOP (1) ledger.InvoiceNumber FROM dbo.SupplierLedger AS ledger
                    WHERE ledger.InvoiceID = alloc.InvoiceID AND ledger.InvoiceNumber IS NOT NULL
                    ORDER BY ledger.CreatedAt DESC)
            FROM dbo.SupplierPaymentAllocations AS alloc
            INNER JOIN dbo.SupplierPayments AS pay ON pay.PaymentID = alloc.PaymentID
            WHERE pay.BusinessID = @business AND {where};
            """))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (!invoices.TryGetValue(id, out var lines)) invoices[id] = lines = [];
                lines.Add(new PaymentRegisterInvoice(reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetDecimal(1)));
            }
        }

        var rows = new List<PaymentRegisterItem>();
        await using var payments = Command(
            $"""
            SELECT TOP (@max) pay.PaymentID, pay.Method, pay.PaymentDate, pay.CreatedAt, pay.SupplierName, pay.Amount, pay.Status,
                   branch.BranchName, pay.CreatedByName, pay.ChequeNumber, pay.DueDate, pay.ReceiverName, pay.ReversedByName, pay.ReverseReason,
                   {(methods ? "COALESCE(bank.BankName, pay.ExternalBankName), pay.ChequeSource, CASE WHEN img.PaymentID IS NULL THEN 0 ELSE 1 END, station.StationNumber, station.StationName"
                             : "bank.BankName, CAST(NULL AS nvarchar(200)), 0, CAST(NULL AS int), CAST(NULL AS nvarchar(100))")},
                   {(notes ? "pay.Notes" : "CAST(NULL AS nvarchar(1000))")}
            FROM dbo.SupplierPayments AS pay
            LEFT JOIN dbo.Banks AS bank ON bank.BankID = pay.BankID
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = pay.BranchID
            {(methods ? "LEFT JOIN dbo.SupplierPaymentImages AS img ON img.PaymentID = pay.PaymentID LEFT JOIN dbo.POSStations AS station ON station.StationID = pay.StationID" : "")}
            WHERE pay.BusinessID = @business AND {where}
            ORDER BY pay.PaymentDate DESC, pay.CreatedAt DESC;
            """);
        await using var row = await payments.ExecuteReaderAsync(cancellationToken);
        while (await row.ReadAsync(cancellationToken))
        {
            var id = row.GetGuid(0);
            var branch = Text(row, 7);
            rows.Add(new PaymentRegisterItem(
                id, PaymentRegisterRules.Supplier, row.GetString(1), DateOnly.FromDateTime(row.GetDateTime(2)), Utc(row, 3),
                row.GetString(4), row.GetDecimal(5), row.GetString(6) == SupplierPaymentStatuses.Reversed)
            {
                BranchName = branch,
                UserName = Text(row, 8),
                ChequeNumber = Text(row, 9),
                DueDate = row.IsDBNull(10) ? null : DateOnly.FromDateTime(row.GetDateTime(10)),
                ReceiverName = Text(row, 11),
                CancelledBy = Text(row, 12),
                CancelReason = Text(row, 13),
                BankName = Text(row, 14),
                ChequeSource = Text(row, 15),
                HasImage = Convert.ToInt32(row.GetValue(16), CultureInfo.InvariantCulture) == 1,
                Point = Point(branch, row, 17, 18),
                Note = Text(row, 19),
                Invoices = invoices.GetValueOrDefault(id) ?? [],
            });
        }

        return rows;
    }

    private static async Task<List<PaymentRegisterItem>> ReadExpensesAsync(SqlConnection central, Scope scope, bool salaryAdvances, CancellationToken cancellationToken)
    {
        var reversible = await CashExpenseService.HasReversalColumnAsync(central, cancellationToken);
        await using var command = scope.Command(
            DrawerRowsSql(
                "CashExpenses", "ExpenseID", "SpentAt", reversible ? "ReversalOfExpenseID" : null,
                "AND e.DestinationID <> @supplier" + (salaryAdvances ? "" : " AND e.DestinationID NOT IN (@advance, @wages)") + " " + scope.BranchClause("e.BranchID")),
            central);
        command.Parameters.Add("@supplier", SqlDbType.UniqueIdentifier).Value = CashExpenseService.SupplierPaymentDestinationId;
        command.Parameters.Add("@advance", SqlDbType.UniqueIdentifier).Value = CashExpenseService.SalaryAdvanceDestinationId;
        command.Parameters.Add("@wages", SqlDbType.UniqueIdentifier).Value = CashExpenseService.EmployeeWagesDestinationId;
        return await ReadDrawerRowsAsync(command, PaymentRegisterRules.Expense, scope, cancellationToken);
    }

    private static async Task<List<PaymentRegisterItem>> ReadBudgetsAsync(SqlConnection central, Scope scope, CancellationToken cancellationToken)
    {
        var reversible = await CashBudgetService.HasReversalColumnAsync(central, cancellationToken);
        await using var command = scope.Command(
            DrawerRowsSql("CashBudgets", "BudgetID", "PaidAt", reversible ? "ReversalOfBudgetID" : null, scope.BranchClause("e.BranchID")),
            central);
        return await ReadDrawerRowsAsync(command, PaymentRegisterRules.Budget, scope, cancellationToken);
    }

    /// <summary>النفقات والميزانيات: الأصل فقط، والمعكوس يظهر «ملغاة» بدل سطر سالب مستقل.</summary>
    private static string DrawerRowsSql(string table, string id, string at, string? reversal, string conditions) =>
        $"""
        SELECT TOP (@max) e.{id}, e.{at}, e.DestinationName, e.Amount, branch.BranchName, e.UserName, station.StationNumber, station.StationName, e.Note,
               {(reversal is null ? "0, CAST(NULL AS nvarchar(150)), CAST(NULL AS nvarchar(300))" : $"CASE WHEN undo.{id} IS NULL THEN 0 ELSE 1 END, undo.UserName, undo.Note")}
        FROM dbo.{table} AS e
        LEFT JOIN dbo.Branches AS branch ON branch.BranchID = e.BranchID
        LEFT JOIN dbo.POSStations AS station ON station.StationID = e.POSStationID
        {(reversal is null ? "" : $"LEFT JOIN dbo.{table} AS undo ON undo.{reversal} = e.{id}")}
        WHERE e.BusinessID = @business AND e.{at} >= @start AND e.{at} < @end AND e.Amount > 0
        {conditions}
        ORDER BY e.{at} DESC;
        """;

    private static async Task<List<PaymentRegisterItem>> ReadDrawerRowsAsync(SqlCommand command, string kind, Scope scope, CancellationToken cancellationToken)
    {
        var rows = new List<PaymentRegisterItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var branch = Text(reader, 4);
            rows.Add(new PaymentRegisterItem(
                reader.GetGuid(0), kind, SupplierPaymentMethods.Cash, scope.Day(reader.GetDateTime(1)), Utc(reader, 1),
                reader.GetString(2), reader.GetDecimal(3), Convert.ToInt32(reader.GetValue(9), CultureInfo.InvariantCulture) == 1)
            {
                BranchName = branch,
                UserName = Text(reader, 5),
                Point = Point(branch, reader, 6, 7),
                Note = Text(reader, 8),
                CancelledBy = Text(reader, 10),
                CancelReason = Text(reader, 11),
            });
        }

        return rows;
    }

    /// <summary>مرتجع زبون: دفعة بيع نقدية سالبة (المحل أعاد مالاً للزبون).</summary>
    private static async Task<List<PaymentRegisterItem>> ReadRefundsAsync(SqlConnection central, Scope scope, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(central, "dbo.SalePayments", null, cancellationToken)) return [];
        await using var command = scope.Command(
            $"""
            SELECT TOP (@max) payment.SalePaymentID, payment.CreatedAt, customer.Name, -payment.Amount, branch.BranchName, cashier.DisplayName,
                   station.StationNumber, station.StationName, sale.SaleNumber
            FROM dbo.SalePayments AS payment
            INNER JOIN dbo.Sales AS sale ON sale.SaleID = payment.SaleID
            LEFT JOIN dbo.Customers AS customer ON customer.CustomerID = sale.CustomerID
            LEFT JOIN dbo.Users AS cashier ON cashier.UserID = sale.CashierUserID
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = sale.BranchID
            LEFT JOIN dbo.POSStations AS station ON station.StationID = sale.POSStationID
            WHERE sale.BusinessID = @business AND sale.Status IN (N'Completed', N'CreditPending')
              AND payment.PaymentMethodCode = N'Cash' AND payment.Amount < 0
              AND payment.CreatedAt >= @start AND payment.CreatedAt < @end
            {scope.BranchClause("sale.BranchID")}
            ORDER BY payment.CreatedAt DESC;
            """,
            central);
        var rows = new List<PaymentRegisterItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var branch = Text(reader, 4);
            rows.Add(new PaymentRegisterItem(
                reader.GetGuid(0), PaymentRegisterRules.Refund, SupplierPaymentMethods.Cash, scope.Day(reader.GetDateTime(1)), Utc(reader, 1),
                Text(reader, 2) ?? "زبون غير مسجل", reader.GetDecimal(3), false)
            {
                BranchName = branch,
                UserName = Text(reader, 5),
                Point = Point(branch, reader, 6, 7),
                Reference = "بيع " + Convert.ToString(reader.GetValue(8), CultureInfo.InvariantCulture),
            });
        }

        return rows;
    }

    /// <summary>تحويلات النقاط من جهة المرسل. المرفوض «ملغى» لأن المبلغ يعود، وصف الإرجاع نفسه لا يُعرض.</summary>
    private static async Task<List<PaymentRegisterItem>> ReadTransfersAsync(SqlConnection central, Scope scope, CancellationToken cancellationToken)
    {
        await using var command = scope.Command(
            $"""
            SELECT TOP (@max) e.TransferID, e.SentAt, e.ToBranchName, e.ToStationNumber, e.ToStationName, e.Amount, e.FromBranchName, e.FromStationNumber,
                   e.FromStationName, e.SentByName, e.Note, e.ReferenceNumber, e.Status, e.ReceivedByName, e.RejectReason
            FROM dbo.CashTransfers AS e
            WHERE e.BusinessID = @business AND e.Kind = N'Transfer' AND e.SentAt >= @start AND e.SentAt < @end
            {scope.BranchClause("e.FromBranchID")}
            ORDER BY e.SentAt DESC;
            """,
            central);
        var rows = new List<PaymentRegisterItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var rejected = reader.GetString(12) == "Rejected";
            var branch = Text(reader, 6);
            rows.Add(new PaymentRegisterItem(
                reader.GetGuid(0), PaymentRegisterRules.Transfer, SupplierPaymentMethods.Cash, scope.Day(reader.GetDateTime(1)), Utc(reader, 1),
                Point(Text(reader, 2), reader, 3, 4) ?? "—", reader.GetDecimal(5), rejected)
            {
                BranchName = branch,
                Point = Point(branch, reader, 7, 8),
                UserName = Text(reader, 9),
                Note = Text(reader, 10),
                Reference = Text(reader, 11),
                ReceiverName = rejected ? null : Text(reader, 13),
                CancelledBy = rejected ? Text(reader, 13) : null,
                CancelReason = Text(reader, 14),
            });
        }

        return rows;
    }

    // ------------------------------------------------------------------ الأدوات

    /// <summary>نفقات وميزانيات هذا الفرع غير المرحّلة تصل المركز قبل القراءة. تعذّرها لا يوقف العرض.</summary>
    private async Task PublishBranchRowsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await expenses.SynchronizeAsync(cancellationToken);
            await budgets.SynchronizeAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            // القراءة تستمر بما وصل المركز.
        }
    }

    private static async Task<bool> ExistsAsync(SqlConnection connection, string table, string? column, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(@table, N'U') IS NOT NULL AND (@column IS NULL OR COL_LENGTH(@table, @column) IS NOT NULL) THEN 1 ELSE 0 END;",
            connection);
        command.Parameters.Add("@table", SqlDbType.NVarChar, 200).Value = table;
        command.Parameters.Add("@column", SqlDbType.NVarChar, 200).Value = (object?)column ?? DBNull.Value;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>بنوك الشركة وبنوك الشيكات الخارجية (نص).</summary>
    private static async Task<IReadOnlyList<string>> BankNamesAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(central, "dbo.Banks", null, cancellationToken)) return [];
        var external = await ExistsAsync(central, "dbo.SupplierPayments", "ExternalBankName", cancellationToken)
            ? "UNION SELECT ExternalBankName FROM dbo.SupplierPayments WHERE BusinessID = @business AND ExternalBankName IS NOT NULL"
            : "";
        return await NamesAsync(central, $"SELECT BankName FROM dbo.Banks WHERE BusinessID = @business {external} ORDER BY 1;", businessId, cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> NamesAsync(SqlConnection connection, string sql, Guid businessId, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
        return names;
    }

    private static IReadOnlyList<string> Distinct(IEnumerable<string?> values) =>
        values.OfType<string>().Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.Ordinal).ToList();

    private static string? Point(string? branch, SqlDataReader reader, int number, int name)
    {
        if (reader.IsDBNull(number)) return null;
        var station = $"نقطة {Convert.ToString(reader.GetValue(number), CultureInfo.InvariantCulture)} {Text(reader, name)}".Trim();
        return string.IsNullOrEmpty(branch) ? station : $"{branch} — {station}";
    }

    private static string? Text(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTime Utc(SqlDataReader reader, int ordinal) => DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);
}
