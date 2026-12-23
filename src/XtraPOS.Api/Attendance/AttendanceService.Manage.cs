using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Attendance;

/// <summary>
/// «إدارة الدوام»: المدير لكل الفروع، والمشرف للفروع المصرح له بها (UserBranchAccess). النطاق يُطبق هنا على الخادم.
/// </summary>
public sealed partial class AttendanceService
{
    public sealed record DecisionRequest(string? Action, DateOnly? Date, string? InTime, string? OutTime, string? Note);

    public sealed record ManualRequest(Guid? AttendanceId, Guid? EmployeeId, Guid? BranchId, DateOnly? Date, string? InTime, string? OutTime, string? Reason);

    public sealed record VoidRequest(string? Reason);

    /// <summary>شرط الفرع على جدول اسمه المستعار {0}: المدير كل فروع المنشأة، والمشرف فروعه.</summary>
    private const string Scope = "(@all = 1 OR {0}.BranchID IN (SELECT access.BranchID FROM dbo.UserBranchAccess AS access WHERE access.UserID = @actor AND access.IsActive = 1))";

    private static (string, object?)[] ScopeValues(PosDeviceContext actor, bool all) => [("@business", actor.BusinessId), ("@actor", actor.UserId), ("@all", all)];

    public sealed record BranchRow(Guid Id, string Name);

    /// <param name="Since">يوم إضافة الموظف: لا يُحتسب عليه ما قبله.</param>
    public sealed record EmployeeRow(Guid Id, string Name, string? Number, Guid? BranchId, DateOnly Since);

    private static Task<List<BranchRow>> BranchesAsync(SqlConnection central, (string, object?)[] scope, CancellationToken cancellationToken) =>
        ListAsync(Command(central, null,
            $"SELECT branch.BranchID, branch.BranchName FROM dbo.Branches AS branch WHERE branch.BusinessID = @business AND branch.IsActive = 1 AND {string.Format(Scope, "branch")} ORDER BY branch.BranchName;", scope),
            reader => new BranchRow(reader.GetGuid(0), reader.GetString(1)), cancellationToken);

    /// <summary>فرع الموظف: آخر فرع سجّل فيه، وإلا فرعه الوحيد المصرح به. الموظف مرة واحدة مهما تعددت فروعه.</summary>
    private static Task<List<EmployeeRow>> EmployeesAsync(SqlConnection central, (string, object?)[] scope, CancellationToken cancellationToken) =>
        ListAsync(Command(central, null,
            """
            SELECT staff.UserID, staff.DisplayName, staff.EmployeeNumber, COALESCE(latest.BranchID, only_one.BranchID), staff.CreatedAt
            FROM dbo.Users AS staff
            OUTER APPLY (SELECT TOP (1) period.BranchID FROM dbo.StaffAttendance AS period WHERE period.BusinessID = @business AND period.EmployeeID = staff.UserID AND period.Voided = 0 ORDER BY period.InAt DESC) AS latest
            OUTER APPLY (SELECT CASE WHEN COUNT(*) = 1 THEN MAX(CONVERT(nvarchar(36), access.BranchID)) END AS BranchID FROM dbo.UserBranchAccess AS access WHERE access.UserID = staff.UserID AND access.IsActive = 1) AS only_one
            WHERE staff.IsActive = 1
              AND EXISTS (SELECT 1 FROM dbo.UserBranchAccess AS mine INNER JOIN dbo.Branches AS branch ON branch.BranchID = mine.BranchID AND branch.BusinessID = @business
                          WHERE mine.UserID = staff.UserID AND mine.IsActive = 1
                            AND (@all = 1 OR mine.BranchID IN (SELECT access.BranchID FROM dbo.UserBranchAccess AS access WHERE access.UserID = @actor AND access.IsActive = 1)))
            ORDER BY staff.DisplayName;
            """, scope),
            reader => new EmployeeRow(
                reader.GetGuid(0), reader.GetString(1), Text(reader, 2)?.Trim(), reader.IsDBNull(3) ? null : Guid.Parse(reader.GetValue(3).ToString()!), AttendanceRules.LocalDay(Utc(reader, 4), Zone)),
            cancellationToken);

    /// <summary>نتيجة كل يوم عمل لكل موظف، بإعدادات ذلك اليوم. لا شيء إن لم يُفعّل ما يُحتسب.</summary>
    private static List<AttendanceDay> Days(
        AttendancePolicy policy, IEnumerable<EmployeeRow> employees, List<AttendancePeriod> periods, List<Request> requests, HashSet<(Guid, DateOnly)> elsewhere, DateOnly start, DateOnly end, DateTime now)
    {
        var today = AttendanceRules.LocalDay(now, Zone);
        var last = end < today ? end : today;
        var worked = periods.ToLookup(period => (period.EmployeeId, period.WorkDate));
        var pending = requests.Where(request => request.Status == "Pending").Select(request => (request.EmployeeId, request.WorkDate)).ToHashSet();
        var days = new List<AttendanceDay>();
        foreach (var employee in employees)
        {
            for (var date = start; date <= last; date = date.AddDays(1))
            {
                var own = worked[(employee.Id, date)].ToList();
                if (own.Count == 0 && (date == today || date < employee.Since)) continue;
                var branch = own.Count > 0 ? own.MinBy(period => period.InAt)!.BranchId : employee.BranchId;
                var settings = policy.On(date, employee.Id, branch);
                if (!AttendanceDiscipline.Applies(settings)) continue;
                var waiting = pending.Contains((employee.Id, date)) || elsewhere.Contains((employee.Id, date));
                var day = AttendanceDiscipline.Evaluate(employee.Id, employee.Name, branch, date, settings, own, waiting, now, Zone);
                if (own.Count > 0 || day.Required > 0) days.Add(day);
            }
        }

        return days;
    }

    private static readonly string[] Counted = ["late", "earlyLeave", "overtime", "shortage", "absence"];

    private static List<string> Used(AttendancePolicy policy, List<AttendanceDay> days) =>
        Counted.Where(key => days.Any(day => policy.On(day.Date, day.EmployeeId, day.BranchId).On(key))).ToList();

    public async Task<object> ManageAsync(PosDeviceContext actor, bool all, DateOnly? from, DateOnly? to, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        await CloseStaleAsync(central, actor.BusinessId, cancellationToken);
        var settings = await LoadSettingsAsync(central, null, actor.BusinessId, cancellationToken);
        var shifts = settings.Shifts;
        var now = await NowAsync(central, null, cancellationToken);
        var today = AttendanceRules.LocalDay(now, Zone);
        var (start, end) = from is null && to is null ? (today, today) : Range(from, to, today);
        var scope = ScopeValues(actor, all);
        (string, object?)[] range = [.. scope, ("@from", start), ("@to", end)];

        var branches = await BranchesAsync(central, scope, cancellationToken);
        var employees = await EmployeesAsync(central, scope, cancellationToken);
        var periods = await PeriodsAsync(central, null, $"period.BusinessID = @business AND period.WorkDate BETWEEN @from AND @to AND {string.Format(Scope, "period")}", now, shifts, cancellationToken, range);
        // دوام بدأ أمس وما زال جارياً يظهر مع حضور اليوم، والناقص السابق يظهر مهما كانت الفترة المعروضة.
        var unfinished = await PeriodsAsync(central, null, $"period.BusinessID = @business AND (period.OutAt IS NULL OR period.NeedsReview = 1) AND {string.Format(Scope, "period")}", now, shifts, cancellationToken, scope);
        var requests = await RequestsAsync(central, null, $"request.BusinessID = @business AND (request.Status = N'Pending' OR request.WorkDate BETWEEN @from AND @to) AND {string.Format(Scope, "request")}", cancellationToken, range);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var forgotThisMonth = await ListAsync(Command(central, null,
            $"SELECT request.EmployeeID, COUNT(*) FROM dbo.StaffAttendanceRequests AS request WHERE request.BusinessID = @business AND request.Kind <> N'Fix' AND request.Status IN (N'Pending', N'Approved') AND request.WorkDate >= @month AND {string.Format(Scope, "request")} GROUP BY request.EmployeeID;",
            [.. scope, ("@month", monthStart)]), reader => new { employeeId = reader.GetGuid(0), count = reader.GetInt32(1) }, cancellationToken);

        // من سجّل في فرع خارج نطاق المشرف: يُعرف أنه سجّل، بلا وقت ولا فرع.
        var elsewhere = await ListAsync(Command(central, null,
            $"SELECT DISTINCT period.EmployeeID, period.WorkDate FROM dbo.StaffAttendance AS period WHERE period.BusinessID = @business AND period.Voided = 0 AND period.WorkDate BETWEEN @from AND @to AND NOT {string.Format(Scope, "period")};", range),
            reader => (Employee: reader.GetGuid(0), Date: DateOnly.FromDateTime(reader.GetDateTime(1))), cancellationToken);
        var policy = await LoadPolicyAsync(central, null, actor.BusinessId, cancellationToken);
        var days = Days(policy, employees, periods, requests, elsewhere.ToHashSet(), start, end, now);

        return new
        {
            now,
            today,
            from = start,
            to = end,
            timeZone = ZoneId,
            all,
            selfId = actor.UserId,
            canManual = all || settings.On("supervisorManual"),
            settings = settings.Effective(),
            branches,
            employees,
            periods,
            working = unfinished.Where(period => period.State == AttendanceRules.Working),
            incomplete = unfinished.Where(period => period.State is AttendanceRules.Incomplete or AttendanceRules.Estimated),
            requests,
            forgotThisMonth,
            elsewhere = elsewhere.Select(entry => entry.Employee).Distinct(),
            days,
            // أي الأعمدة والتقارير تظهر: المفعّل في أي نطاق (عام أو فرع أو مجموعة أو موظف).
            uses = Used(policy, days),
        };
    }

    public async Task<object> LogAsync(PosDeviceContext actor, bool all, DateOnly? from, DateOnly? to, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var today = AttendanceRules.LocalDay(await NowAsync(central, null, cancellationToken), Zone);
        var (start, end) = Range(from, to, today);
        var rows = await ListAsync(Command(central, null,
            $"""
             SELECT TOP (3000) entry.LogID, entry.EmployeeID, entry.EmployeeName, entry.BranchID, entry.WorkDate, entry.Action, entry.Source, entry.OldIn, entry.OldOut, entry.NewIn, entry.NewOut,
                    entry.Reason, entry.ActorName, entry.CreatedAt
             FROM dbo.StaffAttendanceLog AS entry
             WHERE entry.BusinessID = @business AND entry.WorkDate BETWEEN @from AND @to AND {string.Format(Scope, "entry")}
             ORDER BY entry.LogID DESC;
             """, [.. ScopeValues(actor, all), ("@from", start), ("@to", end)]),
            reader => new
            {
                id = reader.GetInt64(0),
                employeeId = reader.GetGuid(1),
                employeeName = reader.GetString(2),
                branchId = reader.GetGuid(3),
                workDate = DateOnly.FromDateTime(reader.GetDateTime(4)),
                action = reader.GetString(5),
                source = reader.GetString(6),
                oldIn = UtcOrNull(reader, 7),
                oldOut = UtcOrNull(reader, 8),
                newIn = UtcOrNull(reader, 9),
                newOut = UtcOrNull(reader, 10),
                reason = Text(reader, 11),
                actorName = reader.GetString(12),
                createdAt = Utc(reader, 13),
            }, cancellationToken);
        return new { from = start, to = end, rows };
    }

    public async Task<object> DecideAsync(PosDeviceContext actor, bool all, Guid requestId, DecisionRequest decision, CancellationToken cancellationToken)
    {
        if (decision.Action is not ("approve" or "reject")) throw new AttendanceException("حدد القبول أو الرفض.");
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var found = await FindRequestAsync(central, null, actor, all, requestId, cancellationToken);
        if (found.EmployeeId == actor.UserId) throw new AttendanceException("لا يمكنك اعتماد طلبك الشخصي. يعتمده مسؤول آخر.", StatusCodes.Status403Forbidden);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(central, transaction, found.EmployeeId, cancellationToken);
        var request = await FindRequestAsync(central, transaction, actor, all, requestId, cancellationToken);
        if (request.Status != "Pending") throw new AttendanceException("بُتّ في هذا الطلب من قبل.", StatusCodes.Status409Conflict);
        if (decision.Action == "reject")
        {
            if (string.IsNullOrWhiteSpace(decision.Note)) throw new AttendanceException("اكتب سبب الرفض ليعرفه الموظف.");
            await DecideRowAsync(central, transaction, requestId, "Rejected", actor.UserId, actor.DisplayName, decision.Note, cancellationToken);
        }
        else
        {
            var settings = await LoadSettingsAsync(central, transaction, actor.BusinessId, cancellationToken);
            var now = await NowAsync(central, transaction, cancellationToken);
            var (inAt, outAt) = (request.NewIn, request.NewOut);
            // «التعديل والموافقة»: أوقات المسؤول بدل المطلوبة، ويبقى الطلب الأصلي محفوظاً كما هو.
            if (!string.IsNullOrWhiteSpace(decision.InTime) || !string.IsNullOrWhiteSpace(decision.OutTime))
            {
                var (editedIn, editedOut, error) = AttendanceRules.Times(decision.Date ?? request.WorkDate, decision.InTime, decision.OutTime, request.OldIn, settings.Shifts, now, Zone);
                if (error is not null) throw new AttendanceException(error);
                (inAt, outAt) = (editedIn ?? inAt, editedOut ?? outAt);
            }

            await ApplyAsync(central, transaction, actor, settings, request, inAt, outAt, AttendanceRules.Correction, now, cancellationToken);
            var edited = inAt != request.NewIn || outAt != request.NewOut;
            await DecideRowAsync(central, transaction, requestId, "Approved", actor.UserId, actor.DisplayName,
                string.IsNullOrWhiteSpace(decision.Note) && edited ? "تمت الموافقة بعد تعديل الوقت." : decision.Note, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Attendance request {Request} {Action} by {User}.", requestId, decision.Action, actor.UserId);
        return new { message = decision.Action == "approve" ? "تمت الموافقة على الطلب." : "رُفض الطلب." };
    }

    /// <summary>إضافة حركة يدوية أو تعديل فترة مسجلة. السبب إلزامي، ولا يعدّل أحد دوامه بنفسه.</summary>
    public async Task<object> ManualAsync(PosDeviceContext actor, bool all, ManualRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Reason)) throw new AttendanceException("اكتب سبب الحركة اليدوية.");
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var settings = await LoadSettingsAsync(central, null, actor.BusinessId, cancellationToken);
        if (!all && !settings.On("supervisorManual")) throw new AttendanceException("الحركات اليدوية للمدير فقط.", StatusCodes.Status403Forbidden);
        var shifts = settings.Shifts;
        var now = await NowAsync(central, null, cancellationToken);

        if (request.AttendanceId is Guid id)
        {
            var period = await FindPeriodAsync(central, null, actor, all, id, now, shifts, cancellationToken);
            if (period.EmployeeId == actor.UserId) throw new AttendanceException("لا يمكنك تعديل دوامك بنفسك.", StatusCodes.Status403Forbidden);
            var (inAt, outAt, error) = AttendanceRules.Times(request.Date ?? period.WorkDate, request.InTime, request.OutTime, period.InAt, shifts, now, Zone);
            if (error is not null) throw new AttendanceException(error);
            if (inAt is null && outAt is null) throw new AttendanceException("أدخل الوقت الصحيح.");
            await using var edit = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
            await LockEmployeeAsync(central, edit, period.EmployeeId, cancellationToken);
            period = await FindPeriodAsync(central, edit, actor, all, id, now, shifts, cancellationToken);
            CheckLock(settings, period.WorkDate);
            CheckLock(settings, AttendanceRules.LocalDay(inAt ?? period.InAt, Zone));
            await UpdateAsync(central, edit, actor, period, inAt ?? period.InAt, outAt ?? period.OutAt, AttendanceRules.Manual, null, Clip(request.Reason), shifts, now, cancellationToken);
            await edit.CommitAsync(cancellationToken);
            return new { message = "حُفظ التعديل." };
        }

        var employee = request.EmployeeId ?? throw new AttendanceException("اختر الموظف.");
        if (employee == actor.UserId) throw new AttendanceException("لا يمكنك إضافة دوام لنفسك. استعمل «نسيت التسجيل؟».", StatusCodes.Status403Forbidden);
        var date = request.Date ?? throw new AttendanceException("حدد التاريخ.");
        var (newIn, newOut, invalid) = AttendanceRules.Times(date, request.InTime, request.OutTime, null, shifts, now, Zone);
        if (invalid is not null) throw new AttendanceException(invalid);
        if (newIn is not DateTime start) throw new AttendanceException("أدخل وقت الحضور.");
        CheckLock(settings, date);
        var branch = request.BranchId ?? throw new AttendanceException("اختر الفرع.");
        var names = await ListAsync(Command(central, null,
            $"""
             SELECT staff.DisplayName FROM dbo.Users AS staff
             INNER JOIN dbo.UserBranchAccess AS mine ON mine.UserID = staff.UserID AND mine.IsActive = 1 AND mine.BranchID = @branch
             INNER JOIN dbo.Branches AS branch ON branch.BranchID = mine.BranchID AND branch.BusinessID = @business
             WHERE staff.UserID = @employee AND {string.Format(Scope, "branch")};
             """, [.. ScopeValues(actor, all), ("@branch", branch), ("@employee", employee)]), reader => reader.GetString(0), cancellationToken);
        if (names.Count == 0) throw new AttendanceException("الموظف غير مصرح له بهذا الفرع.", StatusCodes.Status403Forbidden);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(central, transaction, employee, cancellationToken);
        await CheckTimesAsync(central, transaction, actor.BusinessId, employee, null, start, newOut, shifts, now, cancellationToken);
        var created = await InsertAsync(central, transaction, actor, employee, names[0], branch, date, start, newOut, AttendanceRules.Manual, null, cancellationToken);
        await WriteLogAsync(central, transaction, actor.BusinessId, created, "Create", AttendanceRules.Manual, start, newOut, null, Clip(request.Reason), actor.UserId, actor.DisplayName, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new { message = "أُضيفت الحركة." };
    }

    /// <summary>إلغاء فترة خاطئة: تختفي من الدوام وتبقى في القاعدة وفي سجل التعديلات. للمدير فقط.</summary>
    public async Task<object> VoidAsync(PosDeviceContext actor, bool all, Guid id, VoidRequest request, CancellationToken cancellationToken)
    {
        if (!all) throw new AttendanceException("إلغاء الحركات للمدير فقط.", StatusCodes.Status403Forbidden);
        if (string.IsNullOrWhiteSpace(request.Reason)) throw new AttendanceException("اكتب سبب الإلغاء.");
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var settings = await LoadSettingsAsync(central, null, actor.BusinessId, cancellationToken);
        var now = await NowAsync(central, null, cancellationToken);
        var period = await FindPeriodAsync(central, null, actor, all, id, now, settings.Shifts, cancellationToken);
        if (period.EmployeeId == actor.UserId) throw new AttendanceException("لا يمكنك إلغاء دوامك بنفسك.", StatusCodes.Status403Forbidden);
        CheckLock(settings, period.WorkDate);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(central, transaction, period.EmployeeId, cancellationToken);
        period = await FindPeriodAsync(central, transaction, actor, all, id, now, settings.Shifts, cancellationToken);
        await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendance SET Voided = 1 WHERE AttendanceID = @id;", ("@id", id)), cancellationToken);
        await WriteLogAsync(central, transaction, actor.BusinessId, period, "Void", AttendanceRules.Manual, null, null, null, Clip(request.Reason), actor.UserId, actor.DisplayName, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new { message = "أُلغيت الحركة، وبقيت في سجل التعديلات." };
    }

    private static async Task<Request> FindRequestAsync(SqlConnection central, SqlTransaction? transaction, PosDeviceContext actor, bool all, Guid id, CancellationToken cancellationToken) =>
        (await RequestsAsync(central, transaction, $"request.RequestID = @id AND request.BusinessID = @business AND {string.Format(Scope, "request")}", cancellationToken, [.. ScopeValues(actor, all), ("@id", id)])).FirstOrDefault()
        ?? throw new AttendanceException("الطلب غير موجود ضمن فروعك.", StatusCodes.Status404NotFound);

    private static async Task<AttendancePeriod> FindPeriodAsync(SqlConnection central, SqlTransaction? transaction, PosDeviceContext actor, bool all, Guid id, DateTime now, ShiftRules shifts, CancellationToken cancellationToken) =>
        (await PeriodsAsync(central, transaction, $"period.AttendanceID = @id AND period.BusinessID = @business AND {string.Format(Scope, "period")}", now, shifts, cancellationToken, [.. ScopeValues(actor, all), ("@id", id)])).FirstOrDefault()
        ?? throw new AttendanceException("سجل الدوام غير موجود ضمن فروعك.", StatusCodes.Status404NotFound);
}
