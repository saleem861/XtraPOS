using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Payroll;

public sealed class PayrollException(string message, int statusCode = StatusCodes.Status400BadRequest, object? details = null) : AttendanceException(message, statusCode, details);

/// <summary>
/// «الرواتب والمستحقات» و«مستحقاتي» (تصميم المالك 27 ديسمبر 2026)، على القاعدة نفسها التي فيها الدوام:
/// مع المركز عليه، والجهاز الواحد على قاعدته. هذا الجزء: قراءة الموظفين وما استُحق لهم. الاحتساب نفسه في <see cref="PayrollRules"/>.
/// </summary>
public sealed partial class PayrollService(
    AttendanceService attendance, CashExpenseService expenses, CashExpenseReviewService expenseReview, CashSessionService sessions, ILogger<PayrollService> logger)
{
    private const string NotReady = "قاعدة البيانات لم تُحدَّث بعد للرواتب. حدّث التطبيق ثم أعد المحاولة.";
    private const string SelfForbidden = "لا أحد يعتمد مستحقاته بنفسه. يعتمدها مسؤول آخر له صلاحية الاعتماد.";
    private const int MaxDays = 400;
    /// <summary>أجر على الشركة كلها، لا على فرع بيع.</summary>
    private static readonly Guid NoBranch = Guid.Empty;

    /// <summary>موظف وكل ما يلزم لحسابه حتى يوم.</summary>
    private sealed record Person(Guid Id, string Name, string? Number, bool Active)
    {
        public IReadOnlyList<StaffPayRate> Rates { get; init; } = [];
        public string? Cycle { get; init; }
        public Employment Job { get; init; } = new(null, null, null, null, null, null);
        public PayrollInput Input { get; init; } = null!;
        public PayrollDraft Draft { get; init; } = null!;
        /// <summary>ما يحتاج معالجة ولا يوقف الجزء المؤكد.</summary>
        public IReadOnlyList<string> Problems { get; init; } = [];
        public decimal Unpaid { get; init; }
        public decimal AdvancesLeft { get; init; }
        public decimal Paid { get; init; }
        public StaffPayRate? Rate => WageCostRules.RateOn(Rates, Input.Through);
        public string CycleNow => Cycle ?? PayrollRules.DefaultCycle(Rate?.Type);
    }

    public sealed record Employment(DateOnly? StartDate, DateOnly? FixedDate, DateOnly? EndDate, string? JobTitle, string? BankName, string? BankAccount, int? LeaveDays = null);

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = await attendance.OpenPayDatabaseAsync(cancellationToken);
        if (await ReadyAsync(connection, cancellationToken)) return connection;
        await connection.DisposeAsync();
        throw new PayrollException(NotReady, StatusCodes.Status503ServiceUnavailable);
    }

    public static async Task<bool> ReadyAsync(SqlConnection connection, CancellationToken cancellationToken) =>
        (await ListAsync(Command(connection, null, "SELECT CASE WHEN OBJECT_ID(N'dbo.PayrollLegacy', N'U') IS NULL THEN 0 ELSE 1 END;"), reader => reader.GetInt32(0), cancellationToken))[0] == 1;

    private static async Task<T?> OneAsync<T>(SqlCommand command, Func<SqlDataReader, T> map, CancellationToken cancellationToken) where T : class =>
        (await ListAsync(command, map, cancellationToken)).FirstOrDefault();

    private static DateOnly Day(SqlDataReader reader, int index) => DateOnly.FromDateTime(reader.GetDateTime(index));
    private static DateOnly? DayOrNull(SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : Day(reader, index);

    private static async Task<DateOnly> TodayAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken) =>
        AttendanceRules.LocalDay(await NowAsync(connection, transaction, cancellationToken), Zone);

    private static async Task<PayrollSettings> SettingsAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, CancellationToken cancellationToken) =>
        PayrollSettings.Parse(await OneAsync(Command(connection, transaction, "SELECT TOP (1) Settings FROM dbo.PayrollSettings WHERE BusinessID = @business ORDER BY VersionID DESC;", ("@business", business)), reader => reader.GetString(0), cancellationToken));

    /// <summary>نسخ الإعدادات بترتيب حفظها: كل يوم يُحسب بالنسخة السارية فيه، فلا يغيّر تعديل لاحق ما اعتُمد.</summary>
    private static async Task<List<PayrollSettings>> SettingsHistoryAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, CancellationToken cancellationToken) =>
        (await ListAsync(Command(connection, transaction, "SELECT Settings FROM dbo.PayrollSettings WHERE BusinessID = @business ORDER BY VersionID;", ("@business", business)), reader => reader.GetString(0), cancellationToken)).Select(PayrollSettings.Parse).ToList();

    /// <summary>كل ما يغيّر حساب موظف يجري واحداً بعد الآخر: اعتمادان معاً أو دفعتان من جهازين.</summary>
    private static async Task LockAsync(SqlConnection connection, SqlTransaction transaction, string key, CancellationToken cancellationToken)
    {
        await using var gate = Command(connection, transaction,
            """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @key, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 15000;
            SELECT @result;
            """, ("@key", key));
        if (Convert.ToInt32(await gate.ExecuteScalarAsync(cancellationToken)) < 0) throw new PayrollException("يجري تعديل حساب هذا الموظف الآن. أعد المحاولة.", StatusCodes.Status409Conflict);
    }

    private static Task LockEmployeeAsync(SqlConnection connection, SqlTransaction transaction, Guid employee, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"payroll:{employee:N}", cancellationToken);

    private static async Task<int> NextNumberAsync(SqlConnection connection, SqlTransaction transaction, Guid business, string table, string column, CancellationToken cancellationToken)
    {
        await LockAsync(connection, transaction, $"payroll-number:{table}:{business:N}", cancellationToken);
        return (await ListAsync(Command(connection, transaction, $"SELECT ISNULL(MAX({column}), 0) + 1 FROM dbo.{table} WHERE BusinessID = @business;", ("@business", business)), reader => reader.GetInt32(0), cancellationToken))[0];
    }

    private static Task LogAsync(SqlConnection connection, SqlTransaction? transaction, PosDeviceContext actor, string action, Guid? employee, Guid? target, object? details, CancellationToken cancellationToken) =>
        RunAsync(Command(connection, transaction,
            "INSERT INTO dbo.PayrollLog (BusinessID, EmployeeID, Action, TargetID, Details, ActorID, ActorName) VALUES (@business, @employee, @action, @target, @details, @actor, @name);",
            ("@business", actor.BusinessId), ("@action", action), ("@actor", actor.UserId), ("@name", NameOf(actor)))
            .With("@employee", SqlDbType.UniqueIdentifier, employee).With("@target", SqlDbType.UniqueIdentifier, target)
            .With("@details", SqlDbType.NVarChar, details is null ? null : JsonSerializer.Serialize(details, Canonical)), cancellationToken);

    private static string NameOf(PosDeviceContext actor) => string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : Cut(actor.DisplayName.Trim(), 150)!;

    private static string? Cut(string? text, int max)
    {
        var clean = text?.Trim();
        return string.IsNullOrEmpty(clean) ? null : clean.Length > max ? clean[..max] : clean;
    }

    // ------------------------------------------------------------------ القراءة

    /// <param name="only">موظف واحد (داخل معاملة الاعتماد)، أو الكل.</param>
    private static async Task<List<Person>> LoadAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid business, Guid? only, DateOnly through, PayrollSettings settings, IReadOnlyDictionary<Guid, decimal>? chosen, CancellationToken cancellationToken)
    {
        var start = settings.StartDate ?? through.AddDays(1);
        DateOnly? cutsFrom = null;
        if (through.DayNumber - start.DayNumber > MaxDays) (start, cutsFrom) = (through.AddDays(-MaxDays), through.AddDays(45 - MaxDays));
        var history = await SettingsHistoryAsync(connection, transaction, business, cancellationToken);
        var today = await TodayAsync(connection, transaction, cancellationToken);
        var policy = await LoadPolicyAsync(connection, transaction, business, cancellationToken);
        (string, object?)[] scope = [("@business", business), ("@only", only ?? Guid.Empty), ("@all", only is null), ("@from", start), ("@to", through)];
        SqlCommand Read(string sql) => Command(connection, transaction, sql, scope);
        const string Mine = "(@all = 1 OR {0} = @only)";
        static string For(string column) => Mine.Replace("{0}", column);

        var pays = await ListAsync(Read($"SELECT EmployeeID, PayType, Amount, EffectiveFrom, PayID, PayCycle FROM dbo.StaffPay WHERE BusinessID = @business AND {For("EmployeeID")} ORDER BY EffectiveFrom DESC, PayID DESC;"),
            reader => (Rate: new StaffPayRate(reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), Day(reader, 3), reader.GetInt64(4)), Cycle: Text(reader, 5)), cancellationToken);
        var periods = settings.StartDate is null ? [] : await WorkedAsync(connection, transaction, business, only, start, through, cancellationToken);
        var covered = await ListAsync(Read(
                $"""
                 SELECT part.EmployeeID, part.WorkDate, part.Kind, SUM(part.Amount) FROM dbo.PayrollDays AS part INNER JOIN dbo.PayrollSlips AS slip ON slip.SlipID = part.SlipID
                 WHERE slip.BusinessID = @business AND slip.Status = N'Approved' AND part.Kind <> N'Extra' AND {For("part.EmployeeID")} GROUP BY part.EmployeeID, part.WorkDate, part.Kind;
                 """),
            reader => (Employee: reader.GetGuid(0), Entry: new PayrollCovered(Day(reader, 1), reader.GetString(2), reader.GetDecimal(3))), cancellationToken);
        var items = await OpenItemsAsync(connection, transaction, business, only, cancellationToken);
        var advances = await OpenAdvancesAsync(connection, transaction, business, only, cancellationToken);
        var allowances = await ListAsync(Read($"SELECT EmployeeID, Label, MonthlyAmount, FromDate, ToDate, Unit FROM dbo.StaffAllowances WHERE BusinessID = @business AND {For("EmployeeID")} ORDER BY CreatedAt;"),
            reader => (Employee: reader.GetGuid(0), Entry: new PayrollAllowance(reader.GetString(1), reader.GetDecimal(2), Day(reader, 3), DayOrNull(reader, 4), Text(reader, 5) ?? PayrollAllowance.Fixed)), cancellationToken);
        var excuses = await ListAsync(Read($"SELECT EmployeeID, WorkDate FROM dbo.PayrollExcuses WHERE BusinessID = @business AND {For("EmployeeID")};"), reader => (Employee: reader.GetGuid(0), Date: Day(reader, 1)), cancellationToken);
        var leaves = await ListAsync(Read($"SELECT EmployeeID, IsPaid, FromDate, ToDate, HoursPerDay FROM dbo.StaffLeaves WHERE BusinessID = @business AND Cancelled = 0 AND {For("EmployeeID")};"),
            reader => (Employee: reader.GetGuid(0), Entry: new PayrollLeave(reader.GetBoolean(1), Day(reader, 2), Day(reader, 3), reader.IsDBNull(4) ? null : reader.GetDecimal(4))), cancellationToken);
        var jobs = (await ListAsync(Read($"SELECT EmployeeID, StartDate, FixedDate, EndDate, JobTitle, BankName, BankAccount, LeaveDays FROM dbo.StaffEmployment WHERE BusinessID = @business AND {For("EmployeeID")};"),
            reader => (Id: reader.GetGuid(0), Job: new Employment(DayOrNull(reader, 1), DayOrNull(reader, 2), DayOrNull(reader, 3), Text(reader, 4), Text(reader, 5), Text(reader, 6), reader.IsDBNull(7) ? null : reader.GetInt32(7))), cancellationToken)).ToDictionary(row => row.Id, row => row.Job);
        var totals = (await ListAsync(Read(
                $"""
                 SELECT EmployeeID, SUM(Due), SUM(Paid) FROM (
                     SELECT EmployeeID, Net AS Due, CAST(0 AS decimal(19, 2)) AS Paid FROM dbo.PayrollSlips WHERE BusinessID = @business AND Status = N'Approved' AND {For("EmployeeID")}
                     UNION ALL SELECT EmployeeID, 0, Amount FROM dbo.PayrollPayments WHERE BusinessID = @business AND Kind = N'Wage' AND Status <> N'Reversed' AND {For("EmployeeID")}) AS moves
                 GROUP BY EmployeeID;
                 """),
            reader => (Id: reader.GetGuid(0), Due: reader.GetDecimal(1), Paid: reader.GetDecimal(2)), cancellationToken)).ToDictionary(row => row.Id);

        var ids = pays.Select(entry => entry.Rate.EmployeeId).Concat(periods.Select(entry => entry.Employee)).Concat(items.Select(entry => entry.Employee))
            .Concat(advances.Select(entry => entry.Employee)).Concat(totals.Keys).ToHashSet();
        if (only is Guid wanted) ids.Add(wanted);
        var numbered = (await ListAsync(Read("SELECT CASE WHEN COL_LENGTH(N'dbo.Users', N'EmployeeNumber') IS NULL THEN 0 ELSE 1 END;"), reader => reader.GetInt32(0), cancellationToken))[0] == 1;
        var people = (await ListAsync(Read($"SELECT UserID, DisplayName, {(numbered ? "EmployeeNumber" : "CAST(NULL AS nvarchar(50))")}, IsActive FROM dbo.Users WHERE {For("UserID")};"),
            reader => new Person(reader.GetGuid(0), reader.GetString(1), Text(reader, 2), reader.GetBoolean(3)), cancellationToken)).Where(person => ids.Contains(person.Id));

        return people.Select(person =>
        {
            var own = pays.Where(entry => entry.Rate.EmployeeId == person.Id).ToList();
            var job = jobs.GetValueOrDefault(person.Id) ?? person.Job;
            var worked = periods.Where(entry => entry.Employee == person.Id).ToList();
            var input = new PayrollInput(person.Id, start, through, own.Select(entry => entry.Rate).ToList(), worked.SelectMany(entry => entry.Days).ToList(),
                covered.Where(entry => entry.Employee == person.Id).Select(entry => entry.Entry).ToList(), settings)
            {
                // حساب أُوقف بلا تاريخ نهاية: راتبه الشهري لا يستمر بعد آخر يوم داوم فيه.
                EmployedFrom = job.StartDate,
                EmployedTo = job.EndDate ?? (person.Active ? null : worked.SelectMany(entry => entry.Days).Select(day => (DateOnly?)day.Date).Max() ?? start.AddDays(-1)),
                Allowances = allowances.Where(entry => entry.Employee == person.Id).Select(entry => entry.Entry).ToList(),
                Leaves = leaves.Where(entry => entry.Employee == person.Id).Select(entry => entry.Entry).ToList(),
                Items = items.Where(entry => entry.Employee == person.Id && entry.Status == "Approved").Select(entry => entry.Item).ToList(),
                Advances = advances.Where(entry => entry.Employee == person.Id).Select(entry => entry.Item).ToList(),
                Unsettled = worked.Where(entry => entry.Problems.Count > 0).Select(entry => entry.Date).ToHashSet(),
                Chosen = chosen ?? new Dictionary<Guid, decimal>(),
                History = history,
                Today = today,
                CutsFrom = cutsFrom,
                Present = worked.Select(entry => entry.Date).ToHashSet(),
                Excused = excuses.Where(entry => entry.Employee == person.Id).Select(entry => entry.Date).ToHashSet(),
                Plans = PlansOf(policy, person.Id, start, through, worked),
            };
            var draft = PayrollRules.Build(input);
            var money = totals.GetValueOrDefault(person.Id);
            return person with
            {
                Rates = input.Rates.ToList(),
                Cycle = own.FirstOrDefault(entry => entry.Rate.From <= through).Cycle,
                Job = job,
                Input = input,
                Draft = draft,
                // راتب شهري غير مقيد بالتسجيل: دوام ناقص لا يغيّر مستحقه، فلا يُنبَّه عليه.
                Problems = [.. worked.Where(entry => !(input.Plans.GetValueOrDefault(entry.Date) is { Free: true } && WageCostRules.RateOn(input.Rates, entry.Date)?.Type == WageCostRules.Monthly)).SelectMany(entry => entry.Problems), .. draft.Problems],
                Unpaid = money.Due - money.Paid,
                Paid = money.Paid,
                AdvancesLeft = input.Advances.Sum(advance => advance.Remaining),
            };
        }).OrderBy(person => person.Name, StringComparer.Ordinal).ToList();
    }

    /// <param name="ArrivedAt">أول حضور في اليوم، وفرعه.</param>
    private sealed record WorkedDate(Guid Employee, DateOnly Date, IReadOnlyList<WorkedDay> Days, IReadOnlyList<string> Problems, DateTime? ArrivedAt, Guid? BranchId);

    /// <summary>أيام العطلة والتأخير حسب «إعدادات الدوام» السارية في كل يوم. بلا وقت بداية محدد هناك لا يوجد تأخير.</summary>
    private static Dictionary<DateOnly, PayrollDayPlan> PlansOf(AttendancePolicy policy, Guid employee, DateOnly from, DateOnly to, IReadOnlyCollection<WorkedDate> worked)
    {
        var plans = new Dictionary<DateOnly, PayrollDayPlan>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var entry = worked.FirstOrDefault(row => row.Date == day);
            var settings = policy.On(day, employee, entry?.BranchId);
            var off = settings.IsDayOff(day);
            var (late, required) = (0, 0);
            var free = !settings.On(AttendanceSettings.MustPunch);
            if (!off && !free && settings.ScheduleOn(day) is var (opens, closes))
            {
                required = (int)(closes - opens).TotalMinutes;
                if (entry?.ArrivedAt is DateTime arrived && AttendanceRules.ToUtc(day, opens.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), Zone) is DateTime opening) late = Math.Max(0, AttendanceRules.MinutesBetween(opening, arrived));
            }

            plans[day] = new(off, settings.On("weekend") || settings.On("weekSchedule"), late, required, free);
        }

        return plans;
    }

    /// <summary>دوام كل يوم: المكتمل المعتمد وحده يُحسب، والباقي يُذكر استثناءً ولا يعد غياباً. الجاري الآن ينتظر انتهاءه بلا تنبيه.</summary>
    private static async Task<List<WorkedDate>> WorkedAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid business, Guid? only, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        (string, object?)[] scope = [("@business", business), ("@only", only ?? Guid.Empty), ("@all", only is null), ("@from", from), ("@to", to)];
        var now = await NowAsync(connection, transaction, cancellationToken);
        var policy = await LoadPolicyAsync(connection, transaction, business, cancellationToken);
        var shifts = (await LoadSettingsAsync(connection, transaction, business, cancellationToken)).Shifts;
        var periods = await PeriodsAsync(connection, transaction, "period.BusinessID = @business AND (@all = 1 OR period.EmployeeID = @only) AND period.WorkDate BETWEEN @from AND @to", now, shifts, cancellationToken, scope);
        var asked = await RequestsAsync(connection, transaction, "request.BusinessID = @business AND request.Status = N'Pending' AND (@all = 1 OR request.EmployeeID = @only) AND request.WorkDate BETWEEN @from AND @to", cancellationToken, scope);
        var retail = (await ListAsync(Command(connection, transaction, "SELECT BranchID FROM dbo.Branches WHERE BusinessID = @business AND BranchType = N'Retail';", scope), reader => reader.GetGuid(0), cancellationToken)).ToHashSet();
        return periods.Select(period => (period.EmployeeId, period.WorkDate)).Concat(asked.Select(request => (request.EmployeeId, request.WorkDate))).Distinct().Select(key =>
        {
            var day = periods.Where(period => period.EmployeeId == key.EmployeeId && period.WorkDate == key.WorkDate).ToList();
            var problems = day.Select(period => period.State switch
            {
                AttendanceRules.Incomplete => "بلا انصراف",
                AttendanceRules.Estimated => "وقت انصرافه تقديري",
                AttendanceRules.Unapproved => "وقته ينتظر الموافقة",
                _ => null,
            }).OfType<string>().Distinct().Select(text => $"دوام يوم {PayrollRules.Text(key.WorkDate)} {text}.").ToList();
            if (asked.Any(request => request.EmployeeId == key.EmployeeId && request.WorkDate == key.WorkDate)) problems.Add($"طلب تصحيح دوام يوم {PayrollRules.Text(key.WorkDate)} ينتظر القرار.");
            var done = day.Where(period => period.State == AttendanceRules.Completed).ToList();
            var minutes = done.Count == 0 ? [] : AttendanceService.WorkedDays(policy, done, retail, now).Where(entry => entry.Minutes > 0).ToList();
            var shared = PayrollRules.Overlap(done.Select(period => (period.InAt, period.OutAt!.Value)));
            if (shared >= 1)
            {
                problems.Add($"فترات متداخلة يوم {PayrollRules.Text(key.WorkDate)}: حُسب الوقت المشترك مرة واحدة ({shared:0} دقيقة).");
                var total = minutes.Sum(entry => entry.Minutes);
                minutes = total <= 0 ? [] : minutes.Select(entry => entry with { Minutes = entry.Minutes * Math.Max(0, total - shared) / total }).ToList();
            }

            var first = day.MinBy(period => period.InAt);
            return new WorkedDate(key.EmployeeId, key.WorkDate, minutes, problems, first?.InAt, first?.BranchId);
        }).ToList();
    }

    private sealed record ItemRow(Guid Employee, string EmployeeName, PayrollOpenItem Item, decimal Amount, string? Note, string Status, string Source, Guid? SourceId, DateTime CreatedAt, string CreatedBy);

    /// <summary>بنود لم تُلغَ ولم تُستوفَ. الباقي = مبلغها ناقص ما دخل منها في قسائم معتمدة.</summary>
    private static async Task<List<ItemRow>> OpenItemsAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid? only, CancellationToken cancellationToken) =>
        (await ListAsync(Command(connection, transaction,
            """
            SELECT item.ItemID, item.EmployeeID, item.EmployeeName, item.Kind, item.Amount, item.ItemDate, item.Note, item.Status, item.Source, item.SourceID, item.CreatedAt, item.CreatedByName,
                   item.Amount - ISNULL((SELECT SUM(ABS(line.Amount)) FROM dbo.PayrollSlipLines AS line INNER JOIN dbo.PayrollSlips AS slip ON slip.SlipID = line.SlipID AND slip.Status = N'Approved' WHERE line.SourceID = item.ItemID), 0)
            FROM dbo.PayrollItems AS item
            WHERE item.BusinessID = @business AND item.Status <> N'Cancelled' AND (@all = 1 OR item.EmployeeID = @only)
              -- نقص أعفاه المشرف بعد طلب خصمه لا يُخصم.
              AND NOT (item.Source = N'CashError' AND EXISTS (
                  SELECT 1 FROM dbo.EmployeeCashErrors AS error INNER JOIN dbo.CashDrawerDecisions AS decision ON decision.CountID = error.CountID AND decision.DecisionCode = N'Waive' WHERE error.ErrorID = item.SourceID))
            ORDER BY item.ItemDate, item.CreatedAt;
            """, ("@business", business), ("@all", only is null), ("@only", only ?? Guid.Empty)),
            reader =>
            {
                var kind = reader.GetString(3);
                var note = Text(reader, 6);
                var label = PayrollRules.ItemLabel(kind) + (note is null ? "" : $": {note}");
                return new ItemRow(reader.GetGuid(1), reader.GetString(2), new(reader.GetGuid(0), kind, Cut(label, 300)!, reader.GetDecimal(12), Day(reader, 5)),
                    reader.GetDecimal(4), note, reader.GetString(7), reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetGuid(9), Utc(reader, 10), reader.GetString(11));
            }, cancellationToken)).Where(row => row.Item.Remaining > 0).ToList();

    private sealed record AdvanceRow(Guid Employee, string EmployeeName, PayrollOpenItem Item, decimal Amount, DateOnly GivenOn, decimal? Installment, bool IsOpening, string? Note);

    private static async Task<List<AdvanceRow>> OpenAdvancesAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid? only, CancellationToken cancellationToken) =>
        (await ListAsync(Command(connection, transaction,
            """
            SELECT advance.AdvanceID, advance.EmployeeID, advance.EmployeeName, advance.Amount, advance.GivenOn, advance.Installment, advance.RepayFrom, advance.IsOpening, advance.Note,
                   advance.Amount
                   - ISNULL((SELECT SUM(ABS(line.Amount)) FROM dbo.PayrollSlipLines AS line INNER JOIN dbo.PayrollSlips AS slip ON slip.SlipID = line.SlipID AND slip.Status = N'Approved' WHERE line.SourceID = advance.AdvanceID), 0)
                   - ISNULL((SELECT SUM(paid.Amount) FROM dbo.PayrollPayments AS paid WHERE paid.AdvanceID = advance.AdvanceID AND paid.Kind = N'Repay' AND paid.Status <> N'Reversed'), 0)
            FROM dbo.PayrollAdvances AS advance
            WHERE advance.BusinessID = @business AND advance.Status = N'Active' AND (@all = 1 OR advance.EmployeeID = @only)
              -- سلفة لم تُصرف بعد (تحويل لم يُؤكَّد) لا تُخصم.
              AND NOT EXISTS (SELECT 1 FROM dbo.PayrollPayments AS given WHERE given.PaymentID = advance.AdvanceID AND given.Status <> N'Confirmed')
            ORDER BY advance.GivenOn, advance.CreatedAt;
            """, ("@business", business), ("@all", only is null), ("@only", only ?? Guid.Empty)),
            reader =>
            {
                decimal? installment = reader.IsDBNull(5) ? null : reader.GetDecimal(5);
                var given = Day(reader, 4);
                var opening = reader.GetBoolean(7);
                return new AdvanceRow(reader.GetGuid(1), reader.GetString(2),
                    new(reader.GetGuid(0), PayrollRules.AdvanceRepay, opening ? "سداد سلفة سابقة" : $"سداد سلفة {PayrollRules.Text(given)}", reader.GetDecimal(9), Day(reader, 6), installment),
                    reader.GetDecimal(3), given, installment, opening, Text(reader, 8));
            }, cancellationToken)).Where(row => row.Item.Remaining > 0).ToList();

    /// <summary>الأجور المعتمدة والمكافآت المصروفة مباشرة، لـ«تقرير الربح والخسارة». دفع المستحق نفسه لا يضيف تكلفة.</summary>
    public static async Task<IReadOnlyCollection<ApprovedWage>> ApprovedCostAsync(SqlConnection connection, Guid business, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        if (!await ReadyAsync(connection, cancellationToken)) return [];
        (string, object?)[] range = [("@business", business), ("@from", from), ("@to", to)];
        var slips = await ListAsync(Command(connection, null,
            """
            SELECT part.EmployeeID, part.WorkDate, part.BranchID, part.Kind, SUM(part.Minutes), SUM(part.Amount)
            FROM dbo.PayrollDays AS part INNER JOIN dbo.PayrollSlips AS slip ON slip.SlipID = part.SlipID
            WHERE slip.BusinessID = @business AND slip.Status = N'Approved' AND part.WorkDate BETWEEN @from AND @to
            GROUP BY part.EmployeeID, part.WorkDate, part.BranchID, part.Kind;
            """, range),
            reader => new ApprovedWage(reader.GetGuid(0), Day(reader, 1), reader.GetGuid(2) is var branch && branch == NoBranch ? null : branch, reader.GetDecimal(4), reader.GetDecimal(5), reader.GetString(3) == PayrollRules.Wage), cancellationToken);
        var (start, end) = SalesInquiryLocal.LocalDayBounds(from, to, Zone);
        var direct = await ListAsync(Command(connection, null,
            """
            SELECT paid.EmployeeID, paid.CreatedAt, CASE WHEN branch.BranchType = N'Retail' THEN paid.BranchID END, paid.Amount
            FROM dbo.PayrollPayments AS paid LEFT JOIN dbo.Branches AS branch ON branch.BranchID = paid.BranchID
            WHERE paid.BusinessID = @business AND paid.Kind IN (N'Bonus', N'Overtime') AND paid.Status = N'Confirmed' AND paid.CreatedAt >= @start AND paid.CreatedAt < @end;
            """, ("@business", business), ("@start", start), ("@end", end)),
            reader => new ApprovedWage(reader.GetGuid(0), AttendanceRules.LocalDay(Utc(reader, 1), Zone), reader.IsDBNull(2) ? null : reader.GetGuid(2), 0, reader.GetDecimal(3), false), cancellationToken);
        return [.. slips, .. direct];
    }

    // ------------------------------------------------------------------ الشاشات

    private static object LineView(PayrollLine line) => new { kind = line.Kind, label = line.Label, quantity = line.Quantity, rate = line.Rate, amount = line.Amount, sourceId = line.SourceId, open = line.Open, date = line.Date };

    private static object DraftView(Person person) => new
    {
        from = person.Draft.From,
        to = person.Draft.To,
        gross = person.Draft.Gross,
        deductions = person.Draft.Deductions,
        net = person.Draft.Net,
        hours = Math.Round(person.Draft.Minutes / 60m, 2),
        lines = person.Draft.Lines.Select(LineView),
        due = PayrollRules.IsDue(person.CycleNow, person.Draft.From, person.Draft.To),
        ready = person.Draft.Net >= 0 && person.Draft.Lines.Any(line => line.Amount != 0),
    };

    private static object PersonView(Person person) => new
    {
        id = person.Id,
        name = person.Name,
        number = person.Number,
        active = person.Active,
        payType = person.Rate?.Type,
        rate = person.Rate?.Amount,
        cycle = person.Rate is null ? null : person.CycleNow,
        draft = DraftView(person),
        problems = person.Problems,
        unpaid = person.Unpaid,
        advances = person.AdvancesLeft,
    };

    private static bool Shown(Person person) => (person.Active && person.Rate is { Type: not WageCostRules.None }) || person.Draft.Lines.Count > 0 || person.Problems.Count > 0 || person.Unpaid != 0 || person.AdvancesLeft > 0;

    private async Task<(DateOnly Today, DateOnly Through)> ThroughAsync(SqlConnection connection, SqlTransaction? transaction, DateOnly? through, CancellationToken cancellationToken)
    {
        var today = await TodayAsync(connection, transaction, cancellationToken);
        if (through is DateOnly day && day > today) throw new PayrollException("لا تُحسب مستحقات أيام لم تأتِ بعد.");
        return (today, through ?? today);
    }

    /// <summary>«المستحقات الحالية»: كل موظف وما استُحق له حتى اليوم المختار.</summary>
    public async Task<object> CurrentAsync(PosDeviceContext actor, DateOnly? until, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        var settings = await SettingsAsync(connection, null, actor.BusinessId, cancellationToken);
        var (today, through) = await ThroughAsync(connection, null, until, cancellationToken);
        var people = await LoadAsync(connection, null, actor.BusinessId, null, through, settings, null, cancellationToken);
        (string, object?)[] self = [("@business", actor.BusinessId), ("@month", AttendanceRules.ToUtc(new DateOnly(today.Year, today.Month, 1), "00:00", Zone))];
        var month = (await ListAsync(Command(connection, null,
            """
            SELECT ISNULL((SELECT SUM(Amount) FROM dbo.PayrollPayments WHERE BusinessID = @business AND Kind = N'Wage' AND Status = N'Confirmed' AND CreatedAt >= @month), 0),
                   (SELECT COUNT(*) FROM dbo.PayrollDocuments WHERE BusinessID = @business AND AckStatus = N'Pending'),
                   (SELECT COUNT(*) FROM dbo.PayrollObjections WHERE BusinessID = @business AND RepliedAt IS NULL),
                   (SELECT COUNT(*) FROM dbo.PayrollItems WHERE BusinessID = @business AND Status = N'Proposed'),
                   (SELECT COUNT(*) FROM dbo.PayrollPayments WHERE BusinessID = @business AND Status = N'Pending');
            """, self), reader => (Paid: reader.GetDecimal(0), Unsigned: reader.GetInt32(1), Objections: reader.GetInt32(2), Proposed: reader.GetInt32(3), Pending: reader.GetInt32(4)), cancellationToken))[0];
        return new
        {
            today,
            through,
            startDate = settings.StartDate,
            started = settings.StartDate is DateOnly start && start <= today,
            settings,
            me = actor.UserId,
            people = people.Where(Shown).Select(PersonView),
            totals = new
            {
                unapproved = people.Sum(person => Math.Max(0, person.Draft.Net)),
                unpaid = people.Sum(person => person.Unpaid),
                paidThisMonth = month.Paid,
                unsigned = month.Unsigned,
                objections = month.Objections,
                proposed = month.Proposed,
                pending = month.Pending,
                exceptions = people.Count(person => person.Problems.Count > 0),
            },
        };
    }

    /// <summary>«الحساب المالي للموظف»، وهو نفسه ما يظهر للموظف في «مستحقاتي» بلا أدوات الإدارة.</summary>
    public async Task<object> AccountAsync(PosDeviceContext actor, Guid employee, DateOnly? until, bool self, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        return await ReadAccountAsync(connection, actor, employee, until, self, null, cancellationToken);
    }

    public sealed record PreviewRequest(Guid EmployeeId, DateOnly? Through, Dictionary<Guid, decimal>? Chosen);

    /// <summary>المسودة نفسها بعد أن غيّر المسؤول ما يُخصم فيها، بلا حفظ.</summary>
    public async Task<object> PreviewAsync(PosDeviceContext actor, PreviewRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadAccountAsync(connection, actor, request.EmployeeId, request.Through, false, request.Chosen, cancellationToken);
    }

    private async Task<object> ReadAccountAsync(SqlConnection connection, PosDeviceContext actor, Guid employee, DateOnly? until, bool self, Dictionary<Guid, decimal>? chosen, CancellationToken cancellationToken)
    {
        await RequireEmployeeAsync(connection, null, actor.BusinessId, employee, cancellationToken);
        var settings = await SettingsAsync(connection, null, actor.BusinessId, cancellationToken);
        if (self && !settings.EmployeeAccount) throw new PayrollException("شاشة «مستحقاتي» غير مفعّلة.", StatusCodes.Status403Forbidden);
        var (today, through) = await ThroughAsync(connection, null, until, cancellationToken);
        var person = (await LoadAsync(connection, null, actor.BusinessId, employee, through, settings, chosen, cancellationToken)).Single();
        (string, object?)[] who = [("@business", actor.BusinessId), ("@employee", employee)];
        var slips = await SlipsAsync(connection, null, actor.BusinessId, employee, cancellationToken);
        var payments = await PaymentsAsync(connection, "paid.EmployeeID = @employee", 200, cancellationToken, who);
        var items = (await OpenItemsAsync(connection, null, actor.BusinessId, employee, cancellationToken)).Where(item => !self || item.Status == "Approved");
        var advances = await OpenAdvancesAsync(connection, null, actor.BusinessId, employee, cancellationToken);
        var objections = await ListAsync(Command(connection, null, "SELECT TOP (50) ObjectionID, DocumentID, Note, CreatedAt, Reply, RepliedAt, RepliedByName FROM dbo.PayrollObjections WHERE BusinessID = @business AND EmployeeID = @employee ORDER BY CreatedAt DESC;", who),
            reader => new { id = reader.GetGuid(0), documentId = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1), note = reader.GetString(2), at = Utc(reader, 3), reply = Text(reader, 4), repliedAt = UtcOrNull(reader, 5), repliedBy = Text(reader, 6) }, cancellationToken);
        var allowances = await ListAsync(Command(connection, null, "SELECT AllowanceID, Label, MonthlyAmount, FromDate, ToDate, Unit FROM dbo.StaffAllowances WHERE BusinessID = @business AND EmployeeID = @employee ORDER BY FromDate DESC;", who),
            reader => new { id = reader.GetGuid(0), label = reader.GetString(1), amount = reader.GetDecimal(2), from = Day(reader, 3), to = DayOrNull(reader, 4), unit = Text(reader, 5) ?? PayrollAllowance.Fixed }, cancellationToken);
        var leaves = await ListAsync(Command(connection, null, "SELECT LeaveID, IsPaid, FromDate, ToDate, HoursPerDay, Note, Label FROM dbo.StaffLeaves WHERE BusinessID = @business AND EmployeeID = @employee AND Cancelled = 0 ORDER BY FromDate DESC;", who),
            reader => new { id = reader.GetGuid(0), paid = reader.GetBoolean(1), from = Day(reader, 2), to = Day(reader, 3), hours = reader.IsDBNull(4) ? (decimal?)null : reader.GetDecimal(4), note = Text(reader, 5), label = Text(reader, 6) }, cancellationToken);
        var excuses = await ListAsync(Command(connection, null, "SELECT WorkDate, Note, CreatedByName FROM dbo.PayrollExcuses WHERE BusinessID = @business AND EmployeeID = @employee ORDER BY WorkDate DESC;", who),
            reader => new { date = Day(reader, 0), note = Text(reader, 1), by = reader.GetString(2) }, cancellationToken);
        var legacy = await ListAsync(Command(connection, null, "SELECT COUNT(*) FROM dbo.PayrollLegacy WHERE BusinessID = @business AND EmployeeID = @employee;", who), reader => reader.GetInt32(0), cancellationToken);
        return new
        {
            today,
            through,
            startDate = settings.StartDate,
            started = settings.StartDate is DateOnly start && start <= today,
            timeZone = Zone.Id,
            settings,
            person = PersonView(person),
            job = person.Job,
            slips = slips.Select(slip => new
            {
                id = slip.Id, number = slip.Number, cycle = slip.Cycle, from = slip.From, to = slip.To, gross = slip.Gross, deductions = slip.Deductions, net = slip.Net, paid = slip.Paid,
                status = slip.Status, approvedAt = slip.ApprovedAt, approvedBy = slip.ApprovedBy, documentId = slip.DocumentId, cancelReason = slip.CancelReason,
            }),
            payments,
            items = items.Select(ItemView),
            advances = advances.Select(AdvanceView),
            objections,
            allowances,
            leaves,
            leaveBalances = settings.Leaves ? await BalancesAsync(connection, null, settings, person.Job, employee, today.Year, cancellationToken) : [],
            excuses,
            legacy = !self && legacy[0] > 0,
        };
    }

    private static object ItemView(ItemRow row) => new
    {
        id = row.Item.Id, employeeId = row.Employee, employeeName = row.EmployeeName, kind = row.Item.Kind, label = row.Item.Label, adds = PayrollRules.Adds(row.Item.Kind), amount = row.Amount,
        remaining = row.Item.Remaining, date = row.Item.Date, note = row.Note, status = row.Status, source = row.Source, createdAt = row.CreatedAt, createdBy = row.CreatedBy,
    };

    private static object AdvanceView(AdvanceRow row) => new
    {
        id = row.Item.Id, employeeId = row.Employee, employeeName = row.EmployeeName, amount = row.Amount, remaining = row.Item.Remaining, givenOn = row.GivenOn, installment = row.Installment,
        repayFrom = row.Item.Date, opening = row.IsOpening, note = row.Note,
    };

    private static async Task<string> RequireEmployeeAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid employee, CancellationToken cancellationToken) =>
        await OneAsync(Command(connection, transaction,
            """
            SELECT staff.DisplayName FROM dbo.Users AS staff
            WHERE staff.UserID = @employee AND EXISTS (SELECT 1 FROM dbo.UserBranchAccess AS access INNER JOIN dbo.Branches AS branch ON branch.BranchID = access.BranchID WHERE access.UserID = staff.UserID AND branch.BusinessID = @business);
            """, ("@employee", employee), ("@business", business)), reader => reader.GetString(0), cancellationToken)
        ?? throw new PayrollException("الموظف غير موجود.", StatusCodes.Status404NotFound);
}
