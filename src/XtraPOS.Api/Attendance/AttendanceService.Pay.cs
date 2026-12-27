using Microsoft.Data.SqlClient;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Attendance;

/// <summary>
/// «طبيعة العمل» لكل موظف، وتكلفة الرواتب من الدوام في «تقرير الربح والخسارة». للمدير وحده.
/// حساب تكلفة فقط: لا يصرف راتباً ولا يخصم منه.
/// </summary>
public sealed partial class AttendanceService
{
    /// <param name="PayCycle">كل كم تُحسب قسيمته: Monthly أو Weekly أو Daily أو Custom. فارغ: حسب نوع الأجر.</param>
    public sealed record PayRequest(string? PayType, decimal? Amount, DateOnly? EffectiveFrom, string? PayCycle = null);

    public static readonly string[] PayCycles = ["Monthly", "Weekly", "Daily", "Custom"];

    /// <summary>من داوم خلال هذه الأيام بلا طبيعة عمل يُذكر للمدير.</summary>
    private const int MissingPayDays = 35;
    private const int NightHours = 6;
    private const string PayManagerOnly = "طبيعة العمل والرواتب للمدير فقط.";

    public async Task<object> PayAsync(PosDeviceContext actor, bool all, CancellationToken cancellationToken)
    {
        if (!all) throw new AttendanceException(PayManagerOnly, StatusCodes.Status403Forbidden);
        await using var central = await OpenPayDatabaseAsync(cancellationToken);
        return await ReadPayAsync(central, actor.BusinessId, cancellationToken);
    }

    public async Task<object> SavePayAsync(PosDeviceContext actor, bool all, Guid employee, PayRequest request, CancellationToken cancellationToken)
    {
        if (!all) throw new AttendanceException(PayManagerOnly, StatusCodes.Status403Forbidden);
        await using var central = await OpenPayDatabaseAsync(cancellationToken);
        var today = AttendanceRules.LocalDay(await NowAsync(central, null, cancellationToken), Zone);
        if (WageCostRules.Check(request.PayType, request.Amount, request.EffectiveFrom, today) is string problem) throw new AttendanceException(problem);
        if (request.PayCycle is not null && !PayCycles.Contains(request.PayCycle)) throw new AttendanceException("اختر دورة الاستحقاق.");
        if (await CountAsync(central, null,
                "SELECT COUNT(*) FROM dbo.UserBranchAccess AS access INNER JOIN dbo.Branches AS branch ON branch.BranchID = access.BranchID WHERE access.UserID = @employee AND branch.BusinessID = @business;",
                cancellationToken, ("@employee", employee), ("@business", actor.BusinessId)) == 0)
        {
            throw new AttendanceException("الموظف غير موجود.", StatusCodes.Status404NotFound);
        }

        await RunAsync(Command(central, null,
            "INSERT INTO dbo.StaffPay (BusinessID, EmployeeID, PayType, Amount, EffectiveFrom, CreatedByID, CreatedByName, PayCycle) VALUES (@business, @employee, @type, @amount, @from, @actor, @actorName, @cycle);",
            ("@business", actor.BusinessId), ("@employee", employee), ("@type", request.PayType), ("@amount", request.PayType == WageCostRules.None ? 0m : request.Amount!.Value),
            ("@from", request.EffectiveFrom!.Value), ("@actor", actor.UserId), ("@actorName", actor.DisplayName), ("@cycle", request.PayType == WageCostRules.None ? null : request.PayCycle)), cancellationToken);
        return await ReadPayAsync(central, actor.BusinessId, cancellationToken);
    }

    internal async Task<SqlConnection> OpenPayDatabaseAsync(CancellationToken cancellationToken)
    {
        var central = await OpenDatabaseAsync(cancellationToken);
        if (await PayReadyAsync(central, cancellationToken)) return central;
        await central.DisposeAsync();
        throw new AttendanceException(MigrationMissing, StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<bool> PayReadyAsync(SqlConnection central, CancellationToken cancellationToken) =>
        await CountAsync(central, null, "SELECT CASE WHEN OBJECT_ID(N'dbo.StaffPay', N'U') IS NULL OR OBJECT_ID(N'dbo.StaffAttendanceBreaks', N'U') IS NULL OR COL_LENGTH(N'dbo.StaffPay', N'PayCycle') IS NULL THEN 0 ELSE 1 END;", cancellationToken) == 1;

    private static async Task<object> ReadPayAsync(SqlConnection central, Guid business, CancellationToken cancellationToken)
    {
        var today = AttendanceRules.LocalDay(await NowAsync(central, null, cancellationToken), Zone);
        var saved = await ListAsync(
            Command(central, null, "SELECT EmployeeID, PayType, Amount, EffectiveFrom, PayID, CreatedAt, CreatedByName, PayCycle FROM dbo.StaffPay WHERE BusinessID = @business ORDER BY EffectiveFrom DESC, PayID DESC;", ("@business", business)),
            reader => (Rate: new StaffPayRate(reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), DateOnly.FromDateTime(reader.GetDateTime(3)), reader.GetInt64(4)), At: Utc(reader, 5), By: reader.GetString(6), Cycle: Text(reader, 7)),
            cancellationToken);
        var attendance = await ListAsync(
            Command(central, null,
                """
                SELECT period.EmployeeID, MAX(period.EmployeeName), MIN(period.WorkDate), MAX(period.WorkDate)
                FROM dbo.StaffAttendance AS period WHERE period.BusinessID = @business AND period.Voided = 0 GROUP BY period.EmployeeID;
                """, ("@business", business)),
            reader => (Id: reader.GetGuid(0), Name: reader.GetString(1), First: DateOnly.FromDateTime(reader.GetDateTime(2)), Last: DateOnly.FromDateTime(reader.GetDateTime(3))),
            cancellationToken);
        var (since, _) = SalesInquiryLocal.LocalDayBounds(today.AddDays(-MissingPayDays), today, Zone);
        // من يبيع ولم يبدأ تسجيل دوامه بعد يُذكر أيضاً.
        var sellers = await ListAsync(
            Command(central, null,
                """
                SELECT staff.UserID, staff.DisplayName, sold.LastAt
                FROM (SELECT CashierUserID, MAX(CompletedAt) AS LastAt FROM dbo.Sales WHERE BusinessID = @business AND Status = N'Completed' AND CompletedAt >= @since GROUP BY CashierUserID) AS sold
                INNER JOIN dbo.Users AS staff ON staff.UserID = sold.CashierUserID;
                """, ("@business", business), ("@since", since)),
            reader => (Id: reader.GetGuid(0), Name: reader.GetString(1), Last: AttendanceRules.LocalDay(Utc(reader, 2), Zone)), cancellationToken);
        var pays = saved.ToLookup(entry => entry.Rate.EmployeeId);
        return new
        {
            today,
            staff = pays.Select(own => new
            {
                employeeId = own.Key,
                current = WageCostRules.RateOn(own.Select(entry => entry.Rate), today) is { } rate ? new { payType = rate.Type, amount = rate.Amount, effectiveFrom = rate.From, payCycle = own.First(entry => entry.Rate == rate).Cycle } : null,
                history = own.Select(entry => new { payType = entry.Rate.Type, amount = entry.Rate.Amount, effectiveFrom = entry.Rate.From, payCycle = entry.Cycle, savedAt = entry.At, savedBy = entry.By }),
            }),
            attendance = attendance.Select(entry => new { employeeId = entry.Id, firstDay = entry.First }),
            missing = attendance.Select(entry => (entry.Id, entry.Name, entry.Last)).Concat(sellers)
                .GroupBy(entry => entry.Id)
                .Select(group => group.MaxBy(entry => entry.Last))
                .Where(entry => entry.Last >= today.AddDays(-MissingPayDays) && WageCostRules.RateOn(pays[entry.Id].Select(own => own.Rate), today) is null)
                .OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .Select(entry => new { employeeId = entry.Id, employeeName = entry.Name }),
        };
    }

    /// <summary>تكلفة الرواتب من الدوام بين يومين، أو null إن لم تُحدَّث القاعدة بعد.</summary>
    public static async Task<WageCost?> WageCostAsync(SqlConnection central, Guid business, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        if (!await PayReadyAsync(central, cancellationToken)) return null;
        (string, object?)[] range = [("@business", business), ("@from", from), ("@to", to)];
        var rates = await ListAsync(
            Command(central, null, "SELECT EmployeeID, PayType, Amount, EffectiveFrom, PayID FROM dbo.StaffPay WHERE BusinessID = @business AND EffectiveFrom <= @to;", range),
            reader => new StaffPayRate(reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), DateOnly.FromDateTime(reader.GetDateTime(3)), reader.GetInt64(4)),
            cancellationToken);
        var known = await ListAsync(
            Command(central, null,
                """
                SELECT staff.UserID, staff.DisplayName, staff.IsActive,
                       (SELECT MAX(period.WorkDate) FROM dbo.StaffAttendance AS period WHERE period.BusinessID = @business AND period.EmployeeID = staff.UserID AND period.Voided = 0)
                FROM dbo.Users AS staff
                WHERE EXISTS (SELECT 1 FROM dbo.StaffPay AS pay WHERE pay.BusinessID = @business AND pay.EmployeeID = staff.UserID);
                """, range),
            reader => (Id: reader.GetGuid(0), Name: reader.GetString(1), Active: reader.GetBoolean(2), Last: reader.IsDBNull(3) ? DateOnly.MinValue : DateOnly.FromDateTime(reader.GetDateTime(3))),
            cancellationToken);
        var started = (await ListAsync(
            Command(central, null, "SELECT MIN(WorkDate) FROM dbo.StaffAttendance WHERE BusinessID = @business AND Voided = 0;", range),
            reader => reader.IsDBNull(0) ? (DateOnly?)null : DateOnly.FromDateTime(reader.GetDateTime(0)), cancellationToken)).Single();
        var retail = (await ListAsync(
            Command(central, null, "SELECT BranchID FROM dbo.Branches WHERE BusinessID = @business AND BranchType = N'Retail';", range), reader => reader.GetGuid(0), cancellationToken)).ToHashSet();

        List<SoldDay> sold = [];
        if (started is DateOnly opening && opening <= to)
        {
            var (start, end) = SalesInquiryLocal.LocalDayBounds(opening > from ? opening : from, to, Zone);
            sold = (await ListAsync(
                Command(central, null,
                    """
                    SELECT DISTINCT sale.CashierUserID, staff.DisplayName, DATEADD(HOUR, DATEDIFF(HOUR, 0, sale.CompletedAt), 0)
                    FROM dbo.Sales AS sale INNER JOIN dbo.Users AS staff ON staff.UserID = sale.CashierUserID
                    WHERE sale.BusinessID = @business AND sale.Status = N'Completed' AND sale.CompletedAt >= @start AND sale.CompletedAt < @end;
                    """, ("@business", business), ("@start", start.AddHours(NightHours)), ("@end", end.AddHours(NightHours))),
                reader => new SoldDay(reader.GetGuid(0), reader.GetString(1), SaleDay(Utc(reader, 2))), cancellationToken)).Distinct().ToList();
        }

        var now = await NowAsync(central, null, cancellationToken);
        var shifts = (await LoadSettingsAsync(central, null, business, cancellationToken)).Shifts;
        var periods = await PeriodsAsync(central, null, "period.BusinessID = @business AND period.WorkDate BETWEEN @from AND @to", now, shifts, cancellationToken, range);
        var policy = await LoadPolicyAsync(central, null, business, cancellationToken);
        return WageCostRules.Compute(
            from, to, started, rates, periods.GroupBy(period => (period.EmployeeId, period.WorkDate)).SelectMany(day => WorkedDays(policy, day.ToList(), retail, now)).ToList(), sold,
            known.ToDictionary(person => person.Id, person => person.Name),
            known.Where(person => !person.Active).ToDictionary(person => person.Id, person => person.Last),
            await XtraPOS.Api.Payroll.PayrollService.ApprovedCostAsync(central, business, from, to, cancellationToken));
    }

    /// <summary>InSource لحضور بدأ بطلب «نسيت الحضور» ولم يقرر المسؤول فيه بعد.</summary>
    private const string AwaitingApproval = "Requested";

    private static bool PaidNow(AttendancePeriod period) => period.State == AttendanceRules.Working && period.InSource != AwaitingApproval;

    /// <summary>وقت يُدفع عنه: مكتمل أو جارٍ. الناقص والتقديري وما ينتظر الموافقة يُذكر في التقرير ولا يُحسب.</summary>
    private static bool PaidTime(AttendancePeriod period) => period.State == AttendanceRules.Completed || PaidNow(period);

    /// <summary>بيع بعد منتصف الليل وقبل السادسة صباحاً من دوام اليوم السابق.</summary>
    private static DateOnly SaleDay(DateTime soldAt) => AttendanceRules.LocalDay(soldAt.AddHours(-NightHours), Zone);

    /// <summary>يوم موظف حسب الفرع: ساعاته كما في «إدارة الدوام» (التقريب وخصم الاستراحة إن فُعّلا)، ومعها الجاري حتى الآن.</summary>
    public static IEnumerable<WorkedDay> WorkedDays(AttendancePolicy policy, IReadOnlyCollection<AttendancePeriod> day, IReadOnlySet<Guid> retail, DateTime now)
    {
        // دوامان جاريان معاً (تصحيح أُضيف فوق تسجيل): الوقت نفسه لا يُحسب مرتين.
        var running = day.Where(PaidNow).MinBy(period => period.InAt);
        day = day.Where(period => !PaidNow(period) || period == running).ToList();
        var first = day.MinBy(period => period.InAt)!;
        var settings = policy.On(first.WorkDate, first.EmployeeId, first.BranchId);
        var completed = AttendanceDiscipline.Evaluate(first.EmployeeId, first.EmployeeName, first.BranchId, first.WorkDate, settings, day, false, now, Zone).Actual ?? 0;
        var paid = completed + day.Where(PaidNow).Sum(period => period.Minutes ?? 0);
        var raw = day.Where(PaidTime).Sum(period => period.Minutes ?? 0);
        return day
            .GroupBy(period => retail.Contains(period.BranchId) ? period.BranchId : (Guid?)null)
            .Select(place => new WorkedDay(
                first.EmployeeId, first.EmployeeName, place.Key, first.WorkDate,
                raw == 0 ? 0m : (decimal)paid * place.Where(PaidTime).Sum(period => period.Minutes ?? 0) / raw,
                place.Any(period => !PaidTime(period))));
    }
}
