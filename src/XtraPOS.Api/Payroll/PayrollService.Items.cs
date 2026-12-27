using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Payroll;

/// <summary>الإضافات والخصميات والسلف والعلاوات والإجازات وبيانات التعيين والإعدادات. كل تغيير يُسجَّل، ولا حذف.</summary>
public sealed partial class PayrollService
{
    public sealed record ItemRequest(Guid Key, Guid EmployeeId, string? Kind, decimal? Amount, DateOnly? Date, string? Note);

    public sealed record DecisionRequest(bool Approve, string? Note);

    private static decimal Amount(decimal? value, string missing) =>
        value is not decimal amount || amount <= 0 ? throw new PayrollException(missing)
        : decimal.Round(amount, 2) != amount ? throw new PayrollException("المبلغ لا يتجاوز منزلتين عشريتين.")
        : amount > 1_000_000m ? throw new PayrollException("المبلغ كبير جداً. تحقق منه.")
        : amount;

    private static Task InsertItemAsync(
        SqlConnection connection, SqlTransaction? transaction, PosDeviceContext actor, Guid employee, string name, string kind, decimal amount, DateOnly date, string? note, string status, string source, Guid? sourceId,
        CancellationToken cancellationToken, Guid? id = null) =>
        RunAsync(Command(connection, transaction,
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.PayrollItems WHERE ItemID = @id)
                INSERT INTO dbo.PayrollItems (ItemID, BusinessID, EmployeeID, EmployeeName, Kind, Amount, ItemDate, Note, Status, Source, SourceID, CreatedByID, CreatedByName)
                VALUES (@id, @business, @employee, @name, @kind, @amount, @date, @note, @status, @source, @sourceId, @actor, @actorName);
            """,
            ("@id", id ?? Guid.NewGuid()), ("@business", actor.BusinessId), ("@employee", employee), ("@name", name), ("@kind", kind), ("@amount", amount), ("@date", date), ("@note", Cut(note, 300)), ("@status", status), ("@source", source),
            ("@actor", actor.UserId), ("@actorName", NameOf(actor))).With("@sourceId", SqlDbType.UniqueIdentifier, sourceId), cancellationToken);

    /// <param name="canApprove">من له صلاحية الاعتماد يُدخل البند معتمداً. غيره: مقترحاً ينتظر.</param>
    public async Task<object> AddItemAsync(PosDeviceContext actor, bool canApprove, ItemRequest request, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty || PayrollRules.ItemKinds.All(item => item.Kind != request.Kind) || request.Kind == PayrollRules.Shortage) throw new PayrollException("اختر نوع البند.");
        if (request.EmployeeId == actor.UserId) throw new PayrollException("لا أحد يعدّل مستحقاته بنفسه.", StatusCodes.Status403Forbidden);
        var amount = Amount(request.Amount, "أدخل المبلغ.");
        if (!PayrollRules.Adds(request.Kind!) && Cut(request.Note, 300) is null) throw new PayrollException("اكتب سبب الخصم.");
        await using var connection = await OpenAsync(cancellationToken);
        var name = await RequireEmployeeAsync(connection, null, actor.BusinessId, request.EmployeeId, cancellationToken);
        var today = await TodayAsync(connection, null, cancellationToken);
        var date = request.Date ?? today;
        if (Math.Abs(date.DayNumber - today.DayNumber) > MaxDays) throw new PayrollException("تاريخ البند غير صحيح.");
        var status = canApprove ? "Approved" : "Proposed";
        await InsertItemAsync(connection, null, actor, request.EmployeeId, name, request.Kind!, amount, date, request.Note, status, "Manual", null, cancellationToken, request.Key);
        await LogAsync(connection, null, actor, "ItemAdded", request.EmployeeId, request.Key, new { kind = request.Kind, amount, status, note = request.Note }, cancellationToken);
        return new { id = request.Key, status };
    }

    /// <summary>اعتماد بند مقترح، أو رفضه أو إلغاؤه ما لم يدخل قسيمة.</summary>
    public async Task<object> DecideItemAsync(PosDeviceContext actor, Guid id, DecisionRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var item = await FindItemAsync(connection, null, actor.BusinessId, id, cancellationToken);
        if (item.Employee == actor.UserId) throw new PayrollException(SelfForbidden, StatusCodes.Status403Forbidden);
        if (!request.Approve && Cut(request.Note, 300) is null) throw new PayrollException("اكتب السبب.");
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, item.Employee, cancellationToken);
        item = await FindItemAsync(connection, transaction, actor.BusinessId, id, cancellationToken);
        if (item.Item.Remaining != item.Amount) throw new PayrollException("دخل هذا البند قسيمة معتمدة، فلا يُغيَّر.", StatusCodes.Status409Conflict);
        await RunAsync(Command(connection, transaction, "UPDATE dbo.PayrollItems SET Status = @status, DecidedAt = SYSUTCDATETIME(), DecidedByName = @by, DecisionNote = @note WHERE ItemID = @id;",
            ("@id", id), ("@status", request.Approve ? "Approved" : "Cancelled"), ("@by", NameOf(actor)), ("@note", Cut(request.Note, 300))), cancellationToken);
        await LogAsync(connection, transaction, actor, request.Approve ? "ItemApproved" : "ItemCancelled", item.Employee, id, new { kind = item.Item.Kind, amount = item.Amount, note = request.Note }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new { message = request.Approve ? "اعتُمد البند." : "أُلغي البند." };
    }

    private static async Task<ItemRow> FindItemAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid id, CancellationToken cancellationToken) =>
        (await OpenItemsAsync(connection, transaction, business, null, cancellationToken)).FirstOrDefault(row => row.Item.Id == id) ?? throw new PayrollException("البند غير موجود أو استُوفي.", StatusCodes.Status404NotFound);

    /// <summary>كل ما ينتظر المسؤول: بنود مقترحة، واعتراضات، ودفعات لم تكتمل، وأخطاء جرار سُوّيت قديماً «من الراتب» بلا خصم فعلي.</summary>
    public async Task<object> WaitingAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        (string, object?)[] scope = [("@business", actor.BusinessId)];
        var items = (await OpenItemsAsync(connection, null, actor.BusinessId, null, cancellationToken)).Where(item => item.Status == "Proposed").Select(ItemView).ToList();
        var objections = await ListAsync(Command(connection, null, "SELECT ObjectionID, EmployeeID, EmployeeName, DocumentID, Note, CreatedAt FROM dbo.PayrollObjections WHERE BusinessID = @business AND RepliedAt IS NULL ORDER BY CreatedAt;", scope),
            reader => new { id = reader.GetGuid(0), employeeId = reader.GetGuid(1), employeeName = reader.GetString(2), documentId = reader.IsDBNull(3) ? (Guid?)null : reader.GetGuid(3), note = reader.GetString(4), at = Utc(reader, 5) }, cancellationToken);
        var payments = await PaymentsAsync(connection, "paid.Status = N'Pending'", 200, cancellationToken, scope);
        // للمطابقة اليدوية فقط: لا يُنقل منها شيء ولا يُخصم تلقائياً.
        var old = await ListAsync(Command(connection, null,
            """
            IF OBJECT_ID(N'dbo.EmployeeCashErrorActions', N'U') IS NOT NULL
                SELECT TOP (200) action.ActionID, action.EmployeeUserID, ISNULL(staff.DisplayName, N'—'), action.Amount, action.CreatedAt, action.ActorName, action.Note
                FROM dbo.EmployeeCashErrorActions AS action LEFT JOIN dbo.Users AS staff ON staff.UserID = action.EmployeeUserID
                WHERE action.ActionType = N'Settle' AND action.Method = N'Payroll'
                  AND NOT EXISTS (SELECT 1 FROM dbo.EmployeeCashErrorActionItems AS part INNER JOIN dbo.PayrollItems AS item ON item.Source = N'CashError' AND item.SourceID = part.ItemID WHERE part.ActionID = action.ActionID)
                ORDER BY action.CreatedAt DESC;
            """), reader => new { id = reader.GetGuid(0), employeeId = reader.GetGuid(1), employeeName = reader.GetString(2), amount = reader.GetDecimal(3), at = Utc(reader, 4), by = Text(reader, 5), note = Text(reader, 6) }, cancellationToken);
        return new { timeZone = Zone.Id, items, objections, payments, oldPayrollErrors = old };
    }

    // ------------------------------------------------------------------ نقص الجرار

    /// <summary>
    /// «خصم من الراتب» في «أخطاء الموظفين»: طلب خصم لكل نقص. الخطأ نفسه يبقى مفتوحاً حتى تستوفيه قسيمة معتمدة.
    /// null = الرواتب غير جاهزة على هذه القاعدة.
    /// </summary>
    public async Task<string?> RequestErrorDeductionsAsync(PosDeviceContext actor, Guid employee, IReadOnlyCollection<(Guid ItemId, decimal Amount)> errors, string? note, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var name = await RequireEmployeeAsync(connection, null, actor.BusinessId, employee, cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, employee, cancellationToken);
        var today = await TodayAsync(connection, transaction, cancellationToken);
        var requested = await PendingErrorsAsync(connection, transaction, cancellationToken);
        if (errors.Any(error => requested.Contains(error.ItemId))) throw new PayrollException("بعض هذه الأخطاء له طلب خصم من الراتب مسبقاً.", StatusCodes.Status409Conflict);
        foreach (var (error, amount) in errors)
        {
            await InsertItemAsync(connection, transaction, actor, employee, name, PayrollRules.Shortage, amount, today, note, "Proposed", "CashError", error, cancellationToken);
            await LogAsync(connection, transaction, actor, "ShortageRequested", employee, error, new { amount, note }, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return "أُرسل طلب الخصم إلى «الرواتب والمستحقات». الخطأ يبقى مفتوحاً حتى يُخصم فعلاً في قسيمة معتمدة.";
    }

    /// <summary>أخطاء جرار لها طلب خصم قائم: لا مقاصة ولا تسوية أخرى عليها حتى يُستوفى أو يُلغى.</summary>
    internal static async Task<HashSet<Guid>> PendingErrorsAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var ready = await ListAsync(Command(connection, transaction, "SELECT CASE WHEN OBJECT_ID(N'dbo.PayrollItems', N'U') IS NULL THEN 0 ELSE 1 END;"), reader => reader.GetInt32(0), cancellationToken);
        return ready[0] == 0 ? [] : (await ListAsync(Command(connection, transaction, "SELECT SourceID FROM dbo.PayrollItems WHERE Source = N'CashError' AND SourceID IS NOT NULL AND Status <> N'Cancelled';"), reader => reader.GetGuid(0), cancellationToken)).ToHashSet();
    }

    // ------------------------------------------------------------------ السلف

    private static Task InsertAdvanceAsync(
        SqlConnection connection, SqlTransaction transaction, PosDeviceContext actor, Guid id, Guid employee, string name, decimal amount, DateOnly given, decimal? installment, DateOnly? repayFrom, bool opening, string? note, CancellationToken cancellationToken) =>
        RunAsync(Command(connection, transaction,
            """
            INSERT INTO dbo.PayrollAdvances (AdvanceID, BusinessID, EmployeeID, EmployeeName, Amount, GivenOn, Installment, RepayFrom, IsOpening, Note, CreatedByName)
            VALUES (@id, @business, @employee, @name, @amount, @given, @installment, @from, @opening, @note, @by);
            """,
            ("@id", id), ("@business", actor.BusinessId), ("@employee", employee), ("@name", name), ("@amount", amount), ("@given", given), ("@installment", installment), ("@from", repayFrom ?? given), ("@opening", opening),
            ("@note", Cut(note, 300)), ("@by", NameOf(actor))), cancellationToken);

    public sealed record OpeningAdvanceRequest(Guid Key, Guid EmployeeId, decimal? Amount, decimal? Installment, DateOnly? RepayFrom, string? Note);

    /// <summary>سلفة قائمة من قبل بدء النظام: رصيد يُدخله المسؤول، ولا يخرج لها مال من الجرار.</summary>
    public async Task<object> OpeningAdvanceAsync(PosDeviceContext actor, OpeningAdvanceRequest request, CancellationToken cancellationToken)
    {
        var amount = Amount(request.Amount, "أدخل مبلغ السلفة المتبقي.");
        if (request.EmployeeId == actor.UserId) throw new PayrollException("لا أحد يعدّل مستحقاته بنفسه.", StatusCodes.Status403Forbidden);
        await using var connection = await OpenAsync(cancellationToken);
        var name = await RequireEmployeeAsync(connection, null, actor.BusinessId, request.EmployeeId, cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, request.EmployeeId, cancellationToken);
        var known = await ListAsync(Command(connection, transaction, "SELECT COUNT(*) FROM dbo.PayrollAdvances WHERE AdvanceID = @id;", ("@id", request.Key)), reader => reader.GetInt32(0), cancellationToken);
        if (known[0] == 0)
        {
            await InsertAdvanceAsync(connection, transaction, actor, request.Key, request.EmployeeId, name, amount, await TodayAsync(connection, transaction, cancellationToken), request.Installment is null ? null : Amount(request.Installment, "قيمة القسط غير صحيحة."),
                request.RepayFrom, true, request.Note, cancellationToken);
            await LogAsync(connection, transaction, actor, "OpeningAdvance", request.EmployeeId, request.Key, new { amount, installment = request.Installment }, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new { id = request.Key };
    }

    public sealed record AdvancePlanRequest(decimal? Installment, DateOnly? RepayFrom, string? Note);

    /// <summary>تغيير القسط أو تأجيل السداد. ما خُصم سابقاً لا يتغير.</summary>
    public async Task<object> PlanAdvanceAsync(PosDeviceContext actor, Guid id, AdvancePlanRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var advance = await FindAdvanceAsync(connection, null, actor.BusinessId, id, cancellationToken);
        if (advance.Employee == actor.UserId) throw new PayrollException("لا أحد يعدّل مستحقاته بنفسه.", StatusCodes.Status403Forbidden);
        decimal? installment = request.Installment is null ? null : Amount(request.Installment, "قيمة القسط غير صحيحة.");
        var from = request.RepayFrom ?? advance.Item.Date;
        await RunAsync(Command(connection, null, "UPDATE dbo.PayrollAdvances SET Installment = @installment, RepayFrom = @from WHERE AdvanceID = @id;", ("@id", id), ("@installment", installment), ("@from", from)), cancellationToken);
        await LogAsync(connection, null, actor, "AdvancePlanned", advance.Employee, id, new { old = new { advance.Installment, repayFrom = advance.Item.Date }, installment, repayFrom = from, note = request.Note }, cancellationToken);
        return new { message = "حُفظت خطة السداد." };
    }

    public sealed record RepayRequest(Guid Key, decimal? Amount, string? Note);

    /// <summary>
    /// سدّد الموظف من سلفته بيده. تُسجَّل على حسابه فقط ولا تُدخل المال للجرار، والشاشة تقول ذلك.
    /// </summary>
    public async Task<object> RepayAdvanceAsync(PosDeviceContext actor, Guid id, RepayRequest request, CancellationToken cancellationToken)
    {
        var amount = Amount(request.Amount, "أدخل المبلغ المسدد.");
        if (request.Key == Guid.Empty) throw new PayrollException("طلب السداد غير مكتمل. أعد فتح الشاشة.");
        await using var connection = await OpenAsync(cancellationToken);
        var advance = await FindAdvanceAsync(connection, null, actor.BusinessId, id, cancellationToken);
        if (advance.Employee == actor.UserId) throw new PayrollException("لا أحد يعدّل مستحقاته بنفسه.", StatusCodes.Status403Forbidden);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, advance.Employee, cancellationToken);
        if (await PaymentAsync(connection, transaction, actor.BusinessId, request.Key, cancellationToken) is null)
        {
            advance = await FindAdvanceAsync(connection, transaction, actor.BusinessId, id, cancellationToken);
            if (amount > advance.Item.Remaining) throw new PayrollException($"المتبقي على السلفة {PayrollRules.Money(advance.Item.Remaining)}.", StatusCodes.Status409Conflict);
            var number = await NextNumberAsync(connection, transaction, actor.BusinessId, "PayrollPayments", "PaymentNumber", cancellationToken);
            await RunAsync(Command(connection, transaction,
                """
                INSERT INTO dbo.PayrollPayments (PaymentID, BusinessID, PaymentNumber, EmployeeID, EmployeeName, Kind, Method, Amount, Status, AdvanceID, BranchID, BranchName, Note, CreatedByID, CreatedByName, ConfirmedAt)
                VALUES (@id, @business, @number, @employee, @name, N'Repay', N'Cash', @amount, N'Confirmed', @advance, @branch, (SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch), @note, @actor, @actorName, SYSUTCDATETIME());
                """,
                ("@id", request.Key), ("@business", actor.BusinessId), ("@number", number), ("@employee", advance.Employee), ("@name", advance.EmployeeName), ("@amount", amount), ("@advance", id), ("@branch", actor.BranchId),
                ("@note", Cut(request.Note, 300)), ("@actor", actor.UserId), ("@actorName", NameOf(actor))), cancellationToken);
            await LogAsync(connection, transaction, actor, "AdvanceRepaid", advance.Employee, id, new { number, amount }, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new { message = "سُجّل السداد." };
    }

    private static async Task<AdvanceRow> FindAdvanceAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid id, CancellationToken cancellationToken) =>
        (await OpenAdvancesAsync(connection, transaction, business, null, cancellationToken)).FirstOrDefault(row => row.Item.Id == id) ?? throw new PayrollException("السلفة غير موجودة أو سُدّدت.", StatusCodes.Status404NotFound);

    // ------------------------------------------------------------------ التعيين والعلاوات والإجازات

    public async Task<object> JobsAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return new
        {
            jobs = await ListAsync(Command(connection, null, "SELECT EmployeeID, StartDate, FixedDate, EndDate, JobTitle, BankName, BankAccount FROM dbo.StaffEmployment WHERE BusinessID = @business;", ("@business", actor.BusinessId)),
                reader => new { employeeId = reader.GetGuid(0), startDate = DayOrNull(reader, 1), fixedDate = DayOrNull(reader, 2), endDate = DayOrNull(reader, 3), jobTitle = Text(reader, 4), bankName = Text(reader, 5), bankAccount = Text(reader, 6) }, cancellationToken),
        };
    }

    public async Task<object> SaveJobAsync(PosDeviceContext actor, Guid employee, Employment request, CancellationToken cancellationToken)
    {
        if (request.EndDate < request.StartDate) throw new PayrollException("تاريخ نهاية العمل قبل بدايته.");
        await using var connection = await OpenAsync(cancellationToken);
        await RequireEmployeeAsync(connection, null, actor.BusinessId, employee, cancellationToken);
        var job = request with { JobTitle = Cut(request.JobTitle, 100), BankName = Cut(request.BankName, 100), BankAccount = Cut(request.BankAccount, 60) };
        await RunAsync(Command(connection, null,
            """
            UPDATE dbo.StaffEmployment SET StartDate = @start, FixedDate = @fixed, EndDate = @end, JobTitle = @title, BankName = @bank, BankAccount = @account, UpdatedAt = SYSUTCDATETIME(), UpdatedByName = @by WHERE EmployeeID = @employee AND BusinessID = @business;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.StaffEmployment (EmployeeID, BusinessID, StartDate, FixedDate, EndDate, JobTitle, BankName, BankAccount, UpdatedByName) VALUES (@employee, @business, @start, @fixed, @end, @title, @bank, @account, @by);
            """, ("@employee", employee), ("@business", actor.BusinessId), ("@title", job.JobTitle), ("@bank", job.BankName), ("@account", job.BankAccount), ("@by", NameOf(actor)))
            .With("@start", SqlDbType.Date, job.StartDate?.ToDateTime(TimeOnly.MinValue)).With("@fixed", SqlDbType.Date, job.FixedDate?.ToDateTime(TimeOnly.MinValue)).With("@end", SqlDbType.Date, job.EndDate?.ToDateTime(TimeOnly.MinValue)), cancellationToken);
        // رقم الحساب البنكي لا يُكتب في السجل.
        await LogAsync(connection, null, actor, "JobSaved", employee, null, new { job.StartDate, job.FixedDate, job.EndDate, job.JobTitle, job.BankName, hasAccount = job.BankAccount is not null }, cancellationToken);
        return new { message = "حُفظت بيانات العمل." };
    }

    public sealed record AllowanceRequest(Guid EmployeeId, string? Label, decimal? Amount, DateOnly? From, DateOnly? To);

    public async Task<object> AddAllowanceAsync(PosDeviceContext actor, AllowanceRequest request, CancellationToken cancellationToken)
    {
        var label = Cut(request.Label, 100) ?? throw new PayrollException("اكتب اسم العلاوة.");
        var amount = Amount(request.Amount, "أدخل مبلغ العلاوة الشهري.");
        if (request.From is not DateOnly from) throw new PayrollException("حدد من أي يوم تسري.");
        if (request.To < from) throw new PayrollException("تاريخ النهاية قبل البداية.");
        if (request.EmployeeId == actor.UserId) throw new PayrollException("لا أحد يعدّل مستحقاته بنفسه.", StatusCodes.Status403Forbidden);
        await using var connection = await OpenAsync(cancellationToken);
        await RequireEmployeeAsync(connection, null, actor.BusinessId, request.EmployeeId, cancellationToken);
        var id = Guid.NewGuid();
        await RunAsync(Command(connection, null, "INSERT INTO dbo.StaffAllowances (AllowanceID, BusinessID, EmployeeID, Label, MonthlyAmount, FromDate, ToDate, CreatedByName) VALUES (@id, @business, @employee, @label, @amount, @from, @to, @by);",
            ("@id", id), ("@business", actor.BusinessId), ("@employee", request.EmployeeId), ("@label", label), ("@amount", amount), ("@from", from), ("@by", NameOf(actor)))
            .With("@to", SqlDbType.Date, request.To?.ToDateTime(TimeOnly.MinValue)), cancellationToken);
        await LogAsync(connection, null, actor, "AllowanceAdded", request.EmployeeId, id, new { label, amount, from, to = request.To }, cancellationToken);
        return new { id };
    }

    public sealed record EndRequest(DateOnly? To);

    public async Task<object> EndAllowanceAsync(PosDeviceContext actor, Guid id, EndRequest request, CancellationToken cancellationToken)
    {
        if (request.To is not DateOnly to) throw new PayrollException("حدد آخر يوم للعلاوة.");
        await using var connection = await OpenAsync(cancellationToken);
        var employee = await ListAsync(Command(connection, null, "UPDATE dbo.StaffAllowances SET ToDate = @to OUTPUT inserted.EmployeeID WHERE AllowanceID = @id AND BusinessID = @business AND EmployeeID <> @actor;",
            ("@id", id), ("@business", actor.BusinessId), ("@to", to), ("@actor", actor.UserId)), reader => reader.GetGuid(0), cancellationToken);
        if (employee.Count == 0) throw new PayrollException("العلاوة غير موجودة.", StatusCodes.Status404NotFound);
        await LogAsync(connection, null, actor, "AllowanceEnded", employee[0], id, new { to }, cancellationToken);
        return new { message = "حُفظ تاريخ نهاية العلاوة." };
    }

    public sealed record LeaveRequest(Guid EmployeeId, bool Paid, DateOnly? From, DateOnly? To, decimal? HoursPerDay, string? Note);

    public async Task<object> AddLeaveAsync(PosDeviceContext actor, LeaveRequest request, CancellationToken cancellationToken)
    {
        if (request.From is not DateOnly from || request.To is not DateOnly to || to < from || to.DayNumber - from.DayNumber > 366) throw new PayrollException("حدد أيام الإجازة.");
        if (request.HoursPerDay is <= 0 or > 24) throw new PayrollException("ساعات اليوم غير صحيحة.");
        if (request.EmployeeId == actor.UserId) throw new PayrollException("لا أحد يعدّل مستحقاته بنفسه.", StatusCodes.Status403Forbidden);
        await using var connection = await OpenAsync(cancellationToken);
        await RequireEmployeeAsync(connection, null, actor.BusinessId, request.EmployeeId, cancellationToken);
        var clash = await ListAsync(Command(connection, null, "SELECT COUNT(*) FROM dbo.StaffLeaves WHERE EmployeeID = @employee AND Cancelled = 0 AND FromDate <= @to AND ToDate >= @from;", ("@employee", request.EmployeeId), ("@from", from), ("@to", to)), reader => reader.GetInt32(0), cancellationToken);
        if (clash[0] > 0) throw new PayrollException("له إجازة مسجلة في بعض هذه الأيام.", StatusCodes.Status409Conflict);
        var id = Guid.NewGuid();
        await RunAsync(Command(connection, null, "INSERT INTO dbo.StaffLeaves (LeaveID, BusinessID, EmployeeID, IsPaid, FromDate, ToDate, HoursPerDay, Note, CreatedByName) VALUES (@id, @business, @employee, @paid, @from, @to, @hours, @note, @by);",
            ("@id", id), ("@business", actor.BusinessId), ("@employee", request.EmployeeId), ("@paid", request.Paid), ("@from", from), ("@to", to), ("@hours", request.HoursPerDay), ("@note", Cut(request.Note, 300)), ("@by", NameOf(actor))), cancellationToken);
        await LogAsync(connection, null, actor, "LeaveAdded", request.EmployeeId, id, new { paid = request.Paid, from, to, hours = request.HoursPerDay }, cancellationToken);
        return new { id };
    }

    public async Task<object> CancelLeaveAsync(PosDeviceContext actor, Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var employee = await ListAsync(Command(connection, null, "UPDATE dbo.StaffLeaves SET Cancelled = 1 OUTPUT inserted.EmployeeID WHERE LeaveID = @id AND BusinessID = @business AND Cancelled = 0 AND EmployeeID <> @actor;",
            ("@id", id), ("@business", actor.BusinessId), ("@actor", actor.UserId)), reader => reader.GetGuid(0), cancellationToken);
        if (employee.Count == 0) throw new PayrollException("الإجازة غير موجودة.", StatusCodes.Status404NotFound);
        await LogAsync(connection, null, actor, "LeaveCancelled", employee[0], id, null, cancellationToken);
        return new { message = "أُلغيت الإجازة." };
    }

    // ------------------------------------------------------------------ الإعدادات والسجل

    public async Task<object> ReadSettingsAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var versions = await ListAsync(Command(connection, null, "SELECT TOP (20) VersionID, CreatedAt, CreatedByName FROM dbo.PayrollSettings WHERE BusinessID = @business ORDER BY VersionID DESC;", ("@business", actor.BusinessId)),
            reader => new { version = reader.GetInt32(0), at = Utc(reader, 1), by = reader.GetString(2) }, cancellationToken);
        return new { settings = await SettingsAsync(connection, null, actor.BusinessId, cancellationToken), today = await TodayAsync(connection, null, cancellationToken), timeZone = Zone.Id, versions };
    }

    public async Task<object> SaveSettingsAsync(PosDeviceContext actor, PayrollSettings request, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var today = await TodayAsync(connection, null, cancellationToken);
        if (request.Problem(today) is string problem) throw new PayrollException(problem);
        var current = await SettingsAsync(connection, null, actor.BusinessId, cancellationToken);
        if (current.StartDate != request.StartDate)
        {
            var approved = await ListAsync(Command(connection, null, "SELECT COUNT(*) FROM dbo.PayrollSlips WHERE BusinessID = @business AND Status = N'Approved';", ("@business", actor.BusinessId)), reader => reader.GetInt32(0), cancellationToken);
            if (approved[0] > 0) throw new PayrollException("اعتُمدت قسائم من تاريخ البداية الحالي، فلا يتغير.", StatusCodes.Status409Conflict);
        }

        await RunAsync(Command(connection, null, "INSERT INTO dbo.PayrollSettings (BusinessID, Settings, CreatedByID, CreatedByName) VALUES (@business, @settings, @actor, @name);",
            ("@business", actor.BusinessId), ("@settings", request.ToJson()), ("@actor", actor.UserId), ("@name", NameOf(actor))), cancellationToken);
        await LogAsync(connection, null, actor, "SettingsSaved", null, null, new { old = current, saved = request }, cancellationToken);
        return await ReadSettingsAsync(actor, cancellationToken);
    }

    public async Task<object> LogViewAsync(PosDeviceContext actor, Guid? employee, long? before, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return new
        {
            timeZone = Zone.Id,
            rows = await ListAsync(Command(connection, null,
                """
                SELECT TOP (200) entry.LogID, entry.Action, entry.Details, entry.ActorName, entry.CreatedAt, staff.DisplayName
                FROM dbo.PayrollLog AS entry LEFT JOIN dbo.Users AS staff ON staff.UserID = entry.EmployeeID
                WHERE entry.BusinessID = @business AND (@all = 1 OR entry.EmployeeID = @employee) AND entry.LogID < @before ORDER BY entry.LogID DESC;
                """, ("@business", actor.BusinessId), ("@all", employee is null), ("@employee", employee ?? Guid.Empty), ("@before", (decimal)(before ?? long.MaxValue))),
                reader => new { id = reader.GetInt64(0), action = reader.GetString(1), details = Text(reader, 2), by = reader.GetString(3), at = Utc(reader, 4), employeeName = Text(reader, 5) }, cancellationToken),
        };
    }
}
