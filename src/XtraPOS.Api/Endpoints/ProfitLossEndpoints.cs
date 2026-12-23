using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «التدقيق والمراجعة» → «تقرير الربح والخسارة» و«التكاليف الثابتة» (المعطيات المالية). للمدير والمشرف ومدير النظام
/// (من يرى الأرباح في «المبيعات»). البيانات كلها من المركز: المبيعات والربح من كل الفروع، والتكاليف في جداول ترحيل 062.
/// </summary>
public static class ProfitLossEndpoints
{
    public const string CentralMissing = "تقرير الربح والخسارة يحتاج الاتصال بالمركز. تحقق من الإنترنت وحاول مرة أخرى.";
    public const string TablesMissing = "جداول التكاليف غير جاهزة في المركز بعد. حدّث التطبيق ثم حاول مرة أخرى.";
    public const int MaxNameLength = 150;
    private const string VariableSource = "النفقات ودفعات الرواتب والمواصلات";

    public static void MapProfitLossEndpoints(this WebApplication app)
    {
        app.MapGet("/api/finance/profit-loss", ReportAsync);
        app.MapGet("/api/finance/fixed-costs", ListFixedAsync);
        app.MapPost("/api/finance/fixed-costs", CreateFixedAsync);
        app.MapPut("/api/finance/fixed-costs/{id:guid}", UpdateFixedAsync);
    }

    public sealed record FixedCostRequest(string? Name, decimal? Amount, string? PeriodType, Guid? BranchId, string? Notes, bool? IsActive);

    /// <summary>يتحقق من بند التكلفة الثابتة. يعيد نص الخطأ أو null.</summary>
    public static string? CheckFixedCost(FixedCostRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) return "اكتب اسم البند.";
        if (request.Amount is not decimal amount || amount <= 0) return "أدخل مبلغ البند.";
        if (amount >= 10_000_000m) return "المبلغ كبير جداً. تحقق منه.";
        if (decimal.Round(amount, 2) != amount) return "المبلغ لا يتجاوز منزلتين عشريتين.";
        if (request.PeriodType is null || !ProfitLossRules.Periods.Contains(request.PeriodType)) return "اختر كل كم يُدفع البند.";
        return null;
    }

    public static string CleanName(string? name)
    {
        var clean = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length > MaxNameLength ? clean[..MaxNameLength] : clean;
    }

    private static async Task<IResult> ReportAsync(
        HttpContext http,
        AuthService auth,
        string? dateFrom,
        string? dateTo,
        Guid? branchId,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        if (!DateOnly.TryParseExact(dateFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            || !DateOnly.TryParseExact(dateTo, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
        {
            return Message("اختر تاريخ البداية والنهاية.", StatusCodes.Status400BadRequest);
        }

        if (from > to) return Message("تاريخ البداية أكبر من تاريخ النهاية.", StatusCodes.Status400BadRequest);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SalesInquiryEndpoints.BusinessZone()));
        to = ProfitLossRules.ClampTo(to, today);
        if (from > to) return Message("الفترة كلها في المستقبل. اختر فترة حتى اليوم.", StatusCodes.Status400BadRequest);
        if (to.DayNumber - from.DayNumber > 366) return Message("أقصى فترة للتقرير سنة واحدة.", StatusCodes.Status400BadRequest);

        await using var central = await OpenCentralAsync(http, cancellationToken);
        if (central is null) return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        try
        {
            if (!await TablesReadyAsync(central, cancellationToken)) return Message(TablesMissing, StatusCodes.Status503ServiceUnavailable);
            var business = caller.Context!.BusinessId;
            var branches = await SalesInquiryEndpoints.BranchSalesAsync(central, business, from, to, cancellationToken);
            if (branchId is Guid chosen && branches.All(branch => branch.BranchId != chosen))
            {
                return Message("الفرع المختار غير موجود.", StatusCodes.Status400BadRequest);
            }

            var fixedCosts = (await ReadFixedAsync(central, business, cancellationToken))
                .Where(row => row.IsActive)
                .Select(row => new FixedCostItem(row.Name, row.Amount, row.PeriodType, row.BranchId))
                .ToList();
            var (basis, variable) = await ReadVariableAsync(central, business, VariableCostRules.BasisEnd(to, today), cancellationToken);
            var report = ProfitLossRules.Build(new ProfitLossInput(
                from, to, branchId, branches, fixedCosts, variable, basis?.From, basis?.To, VariableSource,
                await AttendanceService.WageCostAsync(central, business, from, to, cancellationToken), await SeesPayAsync(http, auth, cancellationToken)));
            return Results.Ok(new
            {
                report,
                branches = branches.Select(branch => new { branchId = branch.BranchId, branchName = branch.BranchName }),
            });
        }
        catch (SqlException)
        {
            return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>راتب كل موظف للمدير وحده. المشرف يرى مجموع الرواتب فقط.</summary>
    private static async Task<bool> SeesPayAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        if (await auth.GetCurrentAsync(http, cancellationToken) is not { } current) return false;
        var codes = await http.RequestServices.GetRequiredService<PermissionService>().GetPermissionCodesAsync(current.UserId, cancellationToken);
        return SalesTargetEndpoints.LeadKind(codes, current.Roles.Select(role => (role.RoleCode, role.RoleName))) == true;
    }

    private static async Task<IResult> ListFixedAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        await using var central = await OpenCentralAsync(http, cancellationToken);
        if (central is null) return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        try
        {
            if (!await TablesReadyAsync(central, cancellationToken)) return Message(TablesMissing, StatusCodes.Status503ServiceUnavailable);
            var business = caller.Context!.BusinessId;
            var items = await ReadFixedAsync(central, business, cancellationToken);
            var branches = await BranchesAsync(central, business, cancellationToken);
            return Results.Ok(new
            {
                items = items.Select(item => new
                {
                    fixedCostId = item.Id,
                    name = item.Name,
                    amount = item.Amount,
                    periodType = item.PeriodType,
                    branchId = item.BranchId,
                    notes = item.Notes,
                    isActive = item.IsActive,
                    perMonth = Math.Round(ProfitLossRules.PerDay(item.Amount, item.PeriodType) * 365m / 12m, 2),
                }),
                branches = branches.Select(branch => new { branchId = branch.Id, branchName = branch.Name }),
            });
        }
        catch (SqlException)
        {
            return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static Task<IResult> CreateFixedAsync(HttpContext http, AuthService auth, FixedCostRequest request, CancellationToken cancellationToken) =>
        SaveFixedAsync(http, auth, null, request, cancellationToken);

    private static Task<IResult> UpdateFixedAsync(HttpContext http, AuthService auth, Guid id, FixedCostRequest request, CancellationToken cancellationToken) =>
        SaveFixedAsync(http, auth, id, request, cancellationToken);

    private static async Task<IResult> SaveFixedAsync(HttpContext http, AuthService auth, Guid? id, FixedCostRequest request, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        var problem = CheckFixedCost(request);
        if (problem is not null) return Message(problem, StatusCodes.Status400BadRequest);
        var name = CleanName(request.Name);
        var notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim()[..Math.Min(400, request.Notes.Trim().Length)];
        await using var central = await OpenCentralAsync(http, cancellationToken);
        if (central is null) return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        try
        {
            if (!await TablesReadyAsync(central, cancellationToken)) return Message(TablesMissing, StatusCodes.Status503ServiceUnavailable);
            var business = caller.Context!.BusinessId;
            if (request.BranchId is Guid branch && (await BranchesAsync(central, business, cancellationToken)).All(row => row.Id != branch))
            {
                return Message("الفرع المختار غير موجود.", StatusCodes.Status400BadRequest);
            }

            await using var command = new SqlCommand(id is null
                ? """
                  DECLARE @new uniqueidentifier = NEWID();
                  INSERT INTO dbo.FinanceFixedCosts (FixedCostID, BusinessID, BranchID, Name, Amount, PeriodType, Notes, IsActive, CreatedByUserID)
                  VALUES (@new, @business, @branch, @name, @amount, @period, @notes, @active, @user);
                  SELECT @new;
                  """
                : """
                  UPDATE dbo.FinanceFixedCosts
                  SET BranchID = @branch, Name = @name, Amount = @amount, PeriodType = @period, Notes = @notes, IsActive = @active,
                      UpdatedAt = SYSUTCDATETIME(), UpdatedByUserID = @user
                  WHERE FixedCostID = @id AND BusinessID = @business;
                  SELECT CASE WHEN @@ROWCOUNT = 1 THEN @id END;
                  """, central);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = (object?)id ?? DBNull.Value;
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = business;
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = (object?)request.BranchId ?? DBNull.Value;
            command.Parameters.Add("@name", SqlDbType.NVarChar, MaxNameLength).Value = name;
            command.Parameters.Add(new SqlParameter("@amount", SqlDbType.Decimal) { Precision = 19, Scale = 4, Value = request.Amount!.Value });
            command.Parameters.Add("@period", SqlDbType.NVarChar, 20).Value = request.PeriodType!;
            command.Parameters.Add("@notes", SqlDbType.NVarChar, 400).Value = (object?)notes ?? DBNull.Value;
            command.Parameters.Add("@active", SqlDbType.Bit).Value = request.IsActive ?? true;
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.Context.UserId;
            var saved = await command.ExecuteScalarAsync(cancellationToken);
            if (saved is not Guid savedId) return Message("البند غير موجود.", StatusCodes.Status404NotFound);
            return Results.Ok(new { fixedCostId = savedId });
        }
        catch (SqlException)
        {
            return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        }
    }

    private sealed record FixedRow(Guid Id, string Name, decimal Amount, string PeriodType, Guid? BranchId, string? Notes, bool IsActive);

    private static async Task<List<FixedRow>> ReadFixedAsync(SqlConnection central, Guid business, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT FixedCostID, Name, Amount, PeriodType, BranchID, Notes, IsActive
            FROM dbo.FinanceFixedCosts WHERE BusinessID = @business
            ORDER BY IsActive DESC, Name;
            """, central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = business;
        var rows = new List<FixedRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new FixedRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetDecimal(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetBoolean(6)));
        }

        return rows;
    }

    /// <summary>
    /// المصاريف المتغيرة المدفوعة في آخر أسبوع حتى end: نفقات الجرار ودفعات حسابات «رواتب» و«مواصلات» من VellPOS،
    /// وقبلها (حتى 12 ديسمبر 2026) المستورد من النظام القديم. النفقة المعكوسة وعكسها لا يُحسبان.
    /// المدفوع من المخزن على الشركة كلها (يُوزّع بنسبة المبيعات)، والمدفوع من فرع بيع عليه وحده.
    /// </summary>
    private static async Task<((DateOnly From, DateOnly To)? Basis, List<VariableCostTotal> Totals)> ReadVariableAsync(
        SqlConnection central, Guid business, DateOnly end, CancellationToken cancellationToken)
    {
        var zone = SalesInquiryEndpoints.BusinessZone();
        var entries = new List<VariableCostEntry>();
        await using var command = new SqlCommand(
            """
            SELECT h.CostDate, h.Category, h.Amount, h.BranchID
            FROM dbo.FinanceCostHistory AS h
            WHERE (h.BusinessID = @business OR h.BusinessID IS NULL)
              -- «متفرقات» في دفتر الميزانيات القديم ثمن بضاعة (لها فواتير شراء)، فهي في تكلفة البضاعة.
              AND NOT (h.Source = N'legacy:swstore.Budgets' AND h.Description LIKE N'متفرقات%');

            SELECT e.SpentAt, e.DestinationName, e.Amount, CASE WHEN branch.BranchType = N'Retail' THEN e.BranchID END
            FROM dbo.CashExpenses AS e
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = e.BranchID
            WHERE e.BusinessID = @business AND e.DestinationID <> @supplierPayment AND e.ReversalOfExpenseID IS NULL
              AND NOT EXISTS (SELECT 1 FROM dbo.CashExpenses AS r WHERE r.ReversalOfExpenseID = e.ExpenseID);

            SELECT p.PaymentDate, p.SupplierName, p.Amount, CASE WHEN branch.BranchType = N'Retail' THEN p.BranchID END
            FROM dbo.SupplierPayments AS p
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = p.BranchID
            WHERE p.BusinessID = @business AND p.Status = N'Active' AND p.LegacySource IS NULL
              AND (p.SupplierName LIKE N'%رواتب%' OR p.SupplierName LIKE N'%راتب%' OR p.SupplierName LIKE N'%سلف%'
                OR p.SupplierName LIKE N'%يومي%' OR p.SupplierName LIKE N'%عمل%' OR p.SupplierName LIKE N'%مكاف%'
                OR p.SupplierName LIKE N'%مواصلات%' OR p.SupplierName LIKE N'%نقليات%' OR p.SupplierName LIKE N'%كهرباء%');
            """, central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = business;
        command.Parameters.Add("@supplierPayment", SqlDbType.UniqueIdentifier).Value = CashExpenseService.SupplierPaymentDestinationId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        void Add(DateOnly date, string? category)
        {
            if (category is null) return;
            entries.Add(new VariableCostEntry(date, category, reader.GetDecimal(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        }

        while (await reader.ReadAsync(cancellationToken)) Add(DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetString(1));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var spentAt = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc);
            Add(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(spentAt, zone)), VariableCostRules.CategoryOfExpense(reader.GetString(1)));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) Add(DateOnly.FromDateTime(reader.GetDateTime(0)), VariableCostRules.CategoryOfSupplier(reader.GetString(1)));
        return VariableCostRules.Week(entries, end);
    }

    private static async Task<List<(Guid Id, string Name)>> BranchesAsync(SqlConnection central, Guid business, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT BranchID, BranchName, ISNULL(BranchCode, N'') FROM dbo.Branches WHERE BusinessID = @business AND IsActive = 1 ORDER BY BranchCode, BranchName;", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = business;
        var rows = new List<(Guid Id, string Name, string Code)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        return rows
            .Select(row => (row.Id, rows.Count(other => other.Name == row.Name) > 1 && row.Code.Length > 0 ? $"{row.Name} ({row.Code})" : row.Name))
            .ToList();
    }

    private static async Task<bool> TablesReadyAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.FinanceFixedCosts', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.FinanceCostHistory', N'U') IS NOT NULL THEN 1 ELSE 0 END;", central);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<SqlConnection?> OpenCentralAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        try
        {
            var identity = http.RequestServices.GetService<CentralHostIdentity>();
            var settings = identity is not null
                ? await identity.ReadSettingsAsync(cancellationToken)
                : await http.RequestServices.GetRequiredService<SyncEndpointStore>().ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
            if (settings is null) return null;
            var connection = new SqlConnection(settings.BuildConnectionString(settings.DatabaseName));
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
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<(PosDeviceContext? Context, IResult? Error)> CallerAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (null, Results.Unauthorized());
        if (!SalesInquiryEndpoints.CanSeeEarns(current)) return (null, Message("التقرير للمدير والمشرف فقط.", StatusCodes.Status403Forbidden));
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (null, Results.Unauthorized()) : (context, null);
    }

    private static IResult Message(string message, int status) => Results.Json(new { message }, statusCode: status);
}
