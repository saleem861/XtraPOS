using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Targets;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.DailyTasks;

/// <param name="Enabled">مطفأة حتى يفعّلها المدير: لا مهام تُنشأ ولا بطاقة تظهر للموظفين.</param>
/// <param name="KeepDays">أيام حفظ الصور والفيديو. بعدها يُمحى المحتوى ويبقى سجل المهمة.</param>
/// <param name="RemindMinutes">تذكير الموظف قبل الموعد. 0: بلا تذكير.</param>
/// <param name="AgainMinutes">تكرار التنبيه ما دام السبب قائماً. 0: مرة واحدة.</param>
/// <param name="EscalateMinutes">بعد الموعد بهذه المدة تصل المتأخرة إلى المسؤول، والعالية الأهمية فوراً. 0: لا تصل.</param>
/// <param name="Substitutes">من ينوب عن الموظف في يوم إجازته.</param>
/// <param name="Excluded">المستثنون من السجل كله، مهما شملتهم النماذج.</param>
public sealed record DailyTaskSettings(
    bool Enabled = false, string? Title = null, int? KeepDays = null, int? RemindMinutes = null, int? AgainMinutes = null, int? EscalateMinutes = null, Dictionary<Guid, Guid>? Substitutes = null, List<Guid>? Excluded = null)
{
    public int Remind => RemindMinutes ?? 30;
    public int Again => AgainMinutes ?? 60;
    public int Escalate => EscalateMinutes ?? 30;
    public const int DefaultKeepDays = 90;
    public int Keep => KeepDays ?? DefaultKeepDays;

    public const string DefaultTitle = "مهامي اليومية";
}

/// <summary>كل ما يلزم لحساب مهام يوم واحد، مقروءاً مرة واحدة.</summary>
/// <param name="Present">من سجّل حضوره ذلك اليوم.</param>
/// <param name="Left">من أنهى دوامه، ووقت خروجه.</param>
/// <param name="Attendance">«دوامي» مفعّل، فغياب الموظف معروف.</param>
internal sealed record TaskContext(TaskDay Day, List<TaskTemplate> Templates, List<TaskStaff> Staff, List<TaskBranch> Branches, HashSet<Guid> Present, Dictionary<Guid, DateTime> Left, bool Attendance);

/// <summary>مهمة محفوظة كما في dbo.DailyTaskItems.</summary>
internal sealed record TaskItem(
    Guid Id, DateOnly WorkDate, Guid TemplateId, Guid VersionId, Guid TaskKey, int Slot, Guid OwnerId, Guid? EmployeeId, string? EmployeeName, Guid BranchId, string BranchName,
    string Title, int Priority, decimal Weight, int Order, string DueKind, DateTime? OpensAt, DateTime? DueAt, int Grace, string Status, DateTime? FinishedAt, Guid? DoneById, string? DoneByName,
    bool Late, bool Issue, string? Reason, string? Values, int RecordVersion,
    string? Review, string? ReviewNote, Guid? ReviewedById, string? ReviewedByName, DateTime? ReviewedAt, bool Held, DateTime? SentAt)
{
    public (Guid, Guid, int, Guid) Key => (TemplateId, TaskKey, Slot, OwnerId);
}

/// <summary>ملف إثبات بلا محتواه.</summary>
internal sealed record TaskFile(Guid Id, Guid ItemId, string Field, string Type, bool Repeated, DateTime? TakenAt, DateTime At, string By, bool Kept);

internal static class DailyTaskStore
{
    public const string Pending = "Pending";
    public const string Draft = "Draft";
    public const string Done = "Done";
    public const string Unable = "Unable";
    public const string Cancelled = "Void";
    public const string Exempt = "Exempt";

    public const string Waiting = "Waiting";
    public const string Approved = "Approved";
    public const string Returned = "Returned";
    public const string Rejected = "Rejected";

    public static readonly Guid SystemId = Guid.Empty;
    public const string SystemName = "النظام";

    public static DailyTaskSettings ParseSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<DailyTaskSettings>(json, TaskDefinition.Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public static async Task<DailyTaskSettings> SettingsAsync(SqlConnection connection, Guid business, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, "SELECT Settings FROM dbo.DailyTaskSettings WHERE BusinessID = @business;", ("@business", business));
        return ParseSettings(await command.ExecuteScalarAsync(cancellationToken) as string);
    }

    public static async Task<TaskContext> ContextAsync(SqlConnection connection, Guid business, DateTime now, DateOnly? date, CancellationToken cancellationToken)
    {
        var policy = await LoadPolicyAsync(connection, null, business, cancellationToken);
        var general = policy.GeneralOn(AttendanceRules.LocalDay(now, Zone));
        var newDay = general.Shifts.NewDay?.Hour ?? 0;
        var workday = date ?? TaskDay.Of(now, newDay, Zone);
        var attendance = general.On("enabled");

        await using var command = Command(connection, null,
            """
            SELECT BranchID, BranchName FROM dbo.Branches WHERE BusinessID = @business AND IsActive = 1 ORDER BY BranchName;

            SELECT staff.UserID, staff.DisplayName, last.BranchID
            FROM dbo.Users AS staff
            OUTER APPLY (SELECT TOP (1) period.BranchID FROM dbo.StaffAttendance AS period
                         WHERE period.BusinessID = @business AND period.EmployeeID = staff.UserID AND period.Voided = 0 AND period.WorkDate <= @day ORDER BY period.WorkDate DESC, period.InAt) AS last
            WHERE staff.IsActive = 1 AND EXISTS (SELECT 1 FROM dbo.UserBranchAccess AS access INNER JOIN dbo.Branches AS branch ON branch.BranchID = access.BranchID
                                                WHERE access.UserID = staff.UserID AND access.IsActive = 1 AND branch.BusinessID = @business AND branch.IsActive = 1)
            ORDER BY staff.DisplayName;

            SELECT access.UserID, access.BranchID FROM dbo.UserBranchAccess AS access INNER JOIN dbo.Branches AS branch ON branch.BranchID = access.BranchID
            WHERE access.IsActive = 1 AND branch.BusinessID = @business AND branch.IsActive = 1;

            SELECT assigned.UserID, role.RoleID, role.RoleCode, role.RoleName FROM dbo.UserRoles AS assigned INNER JOIN dbo.Roles AS role ON role.RoleID = assigned.RoleID WHERE role.IsActive = 1;

            SELECT EmployeeID, GroupID FROM dbo.StaffAttendanceGroupMembers WHERE BusinessID = @business AND FromDate <= @day AND (ToDate IS NULL OR ToDate > @day);

            SELECT EmployeeID, MIN(InAt), CASE WHEN COUNT(*) = COUNT(OutAt) THEN MAX(OutAt) END FROM dbo.StaffAttendance WHERE BusinessID = @business AND WorkDate = @day AND Voided = 0 GROUP BY EmployeeID;

            SELECT template.TemplateID, template.TemplateName, version.VersionID, version.Definition, template.Urgent
            FROM dbo.DailyTaskTemplates AS template
            CROSS APPLY (SELECT TOP (1) entry.VersionID, entry.Definition, entry.EffectiveFrom FROM dbo.DailyTaskVersions AS entry
                         WHERE entry.TemplateID = template.TemplateID AND entry.EffectiveFrom <= @day ORDER BY entry.VersionNumber DESC) AS version
            WHERE template.BusinessID = @business AND template.State = N'Active' AND (template.Urgent = 0 OR version.EffectiveFrom = @day)
            ORDER BY template.CreatedAt, template.TemplateID;

            SELECT Settings FROM dbo.DailyTaskSettings WHERE BusinessID = @business;

            -- «أهداف البائعين» على المركز وحده؛ الجهاز الواحد يأخذ الحد الافتراضي بين الصباحي والمسائي.
            IF OBJECT_ID(N'dbo.SalesTargetSettings', N'U') IS NOT NULL
                EXEC sp_executesql N'SELECT EveningShiftStart FROM dbo.SalesTargetSettings WHERE BusinessID = @business;', N'@business uniqueidentifier', @business = @business;
            """, ("@business", business), ("@day", workday));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        async Task<List<T>> NextAsync<T>(Func<SqlDataReader, T> map, bool first = false)
        {
            var rows = new List<T>();
            if (!first && !await reader.NextResultAsync(cancellationToken)) return rows;
            while (await reader.ReadAsync(cancellationToken)) rows.Add(map(reader));
            return rows;
        }

        var branches = await NextAsync(row => (Id: row.GetGuid(0), Name: row.GetString(1)), first: true);
        var users = await NextAsync(row => (Id: row.GetGuid(0), Name: row.GetString(1), Last: row.IsDBNull(2) ? (Guid?)null : row.GetGuid(2)));
        var access = (await NextAsync(row => (User: row.GetGuid(0), Branch: row.GetGuid(1)))).ToLookup(row => row.User, row => row.Branch);
        var roles = (await NextAsync(row => (User: row.GetGuid(0), Id: row.GetGuid(1), Code: row.GetString(2), Name: row.GetString(3)))).ToLookup(row => row.User);
        var groups = (await NextAsync(row => (User: row.GetGuid(0), Group: row.GetGuid(1)))).ToLookup(row => row.User, row => row.Group);
        var shifts = await NextAsync(row => (User: row.GetGuid(0), At: Utc(row, 1), Out: UtcOrNull(row, 2)));
        var punches = shifts.ToDictionary(row => row.User, row => row.At);
        var templates = await NextAsync(row => new TaskTemplate(row.GetGuid(0), row.GetString(1), row.GetGuid(2), TaskDefinition.Parse(row.GetString(3)), row.GetBoolean(4)));
        var excluded = (ParseSettings((await NextAsync(row => row.GetString(0))).FirstOrDefault()).Excluded ?? []).ToHashSet();
        var evening = SalesTargetRules.NormalizeEveningStart((await NextAsync(row => row.GetString(0))).FirstOrDefault());

        var day = new TaskDay(workday, newDay, evening, Zone);
        (DateTime? Start, DateTime? End) Span(AttendanceSettings settings)
        {
            if (!attendance || settings.IsDayOff(workday) || settings.ScheduleOn(workday) is not var (from, to)) return (null, null);
            return (AttendanceRules.ToUtc(workday, from.ToString("HH:mm"), Zone), AttendanceRules.ToUtc(to <= from ? workday.AddDays(1) : workday, to.ToString("HH:mm"), Zone));
        }

        var staff = users.Select(user =>
        {
            var allowed = access[user.Id].ToHashSet();
            var home = user.Last is Guid last && (allowed.Contains(last) || punches.ContainsKey(user.Id)) ? last : allowed.Count == 1 ? allowed.First() : (Guid?)null;
            var settings = policy.On(workday, user.Id, home);
            var (start, end) = Span(settings);
            var punched = punches.TryGetValue(user.Id, out var at);
            if (punched) start = at;
            return new TaskStaff(
                user.Id, user.Name, roles[user.Id].Any(role => role.Code is "Admin" or "Manager" || role.Name is "مدير" or "مدير النظام"),
                allowed, home, roles[user.Id].Select(role => role.Id).ToHashSet(), groups[user.Id].ToHashSet(), start, end,
                start is DateTime begins ? begins < day.Clock(TimeOnly.FromTimeSpan(evening)) ? "morning" : "evening" : null,
                attendance && !punched && settings.IsDayOff(workday), excluded.Contains(user.Id));
        }).ToList();
        var places = branches.Select(branch =>
        {
            var (start, end) = Span(policy.On(workday, Guid.Empty, branch.Id));
            return new TaskBranch(branch.Id, branch.Name, start, end);
        }).ToList();
        return new(day, templates, staff, places, [.. punches.Keys], shifts.Where(row => row.Out is not null).ToDictionary(row => row.User, row => row.Out!.Value), attendance);
    }

    public static Task<List<TaskItem>> ItemsAsync(SqlConnection connection, SqlTransaction? transaction, string where, CancellationToken cancellationToken, params (string Name, object? Value)[] values) =>
        ListAsync(
            Command(connection, transaction,
                $"""
                 SELECT item.ItemID, item.WorkDate, item.TemplateID, item.VersionID, item.TaskKey, item.Slot, item.OwnerID, item.EmployeeID, item.EmployeeName, item.BranchID, item.BranchName,
                        item.Title, item.Priority, item.Weight, item.SortOrder, item.DueKind, item.OpensAt, item.DueAt, item.GraceMinutes, item.Status, item.FinishedAt, item.DoneByID, item.DoneByName,
                        item.Late, item.Issue, item.Reason, item.FieldValues, item.RecordVersion,
                        item.Review, item.ReviewNote, item.ReviewedByID, item.ReviewedByName, item.ReviewedAt, item.Held, item.SentAt
                 FROM dbo.DailyTaskItems AS item
                 WHERE {where}
                 ORDER BY ISNULL(item.DueAt, '9999-12-31'), item.Priority, item.SortOrder, item.Slot;
                 """, values),
            reader => new TaskItem(
                reader.GetGuid(0), DateOnly.FromDateTime(reader.GetDateTime(1)), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4), reader.GetInt32(5), reader.GetGuid(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7), Text(reader, 8), reader.GetGuid(9), reader.GetString(10), reader.GetString(11), reader.GetByte(12), reader.GetDecimal(13), reader.GetInt32(14),
                reader.GetString(15), UtcOrNull(reader, 16), UtcOrNull(reader, 17), reader.GetInt32(18), reader.GetString(19), UtcOrNull(reader, 20), reader.IsDBNull(21) ? null : reader.GetGuid(21), Text(reader, 22),
                reader.GetBoolean(23), reader.GetBoolean(24), Text(reader, 25), Text(reader, 26), reader.GetInt32(27),
                Text(reader, 28), Text(reader, 29), reader.IsDBNull(30) ? null : reader.GetGuid(30), Text(reader, 31), UtcOrNull(reader, 32), reader.GetBoolean(33), UtcOrNull(reader, 34)),
            cancellationToken);

    /// <summary>
    /// مهام اليوم في القاعدة تصبح كالجدول: تُنشأ الناقصة، وتُحدَّث التي لم تبدأ، ويُلغى ما لم يعد مطلوباً. ما بدأه الموظف أو سلّمه لا يُمس.
    /// تُستدعى عند كل فتح، ولا تكتب شيئاً إن لم يتغير شيء.
    /// </summary>
    public static async Task SyncAsync(SqlConnection connection, Guid business, TaskContext context, DailyTaskSettings settings, DateTime now, CancellationToken cancellationToken)
    {
        var plan = DailyTaskPlanner.Plan(context.Day, context.Templates, context.Staff, context.Branches, settings.Substitutes).Tasks;
        Task<List<TaskItem>> ReadAsync(SqlTransaction? transaction) =>
            ItemsAsync(connection, transaction, "item.BusinessID = @business AND item.WorkDate = @day", cancellationToken, ("@business", business), ("@day", context.Day.Date));
        if (Compare(plan, await ReadAsync(null), context, now).IsEmpty) return;

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var gate = Command(connection, transaction,
            "DECLARE @result int; EXEC @result = sp_getapplock @Resource = @key, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000; SELECT @result;", ("@key", $"dailytasks:{business:N}")))
        {
            if (Convert.ToInt32(await gate.ExecuteScalarAsync(cancellationToken)) < 0) throw new DailyTaskException("يجري تجهيز المهام الآن. أعد المحاولة.", StatusCodes.Status409Conflict);
        }

        var change = Compare(plan, await ReadAsync(transaction), context, now);
        object Row(Guid id, PlannedTask task) => new
        {
            id, template = task.Template.Id, version = task.Template.VersionId, key = task.Line.Key, slot = task.Slot, owner = task.OwnerId, employee = task.EmployeeId, employeeName = task.EmployeeName,
            branch = task.BranchId, branchName = task.BranchName, title = task.Line.Title, priority = task.Line.Priority, weight = task.Line.Weight, order = task.Order, kind = task.Line.Timing!.Kind,
            opens = task.OpensAt, due = task.DueAt, grace = task.Line.Grace,
        };
        const string Columns =
            """
            WITH (id uniqueidentifier, template uniqueidentifier, version uniqueidentifier, [key] uniqueidentifier, slot int, owner uniqueidentifier, employee uniqueidentifier, employeeName nvarchar(150),
                  branch uniqueidentifier, branchName nvarchar(200), title nvarchar(150), priority tinyint, weight decimal(9, 2), [order] int, kind nvarchar(10), opens datetime2(0), due datetime2(0), grace int)
            """;
        if (change.Insert.Count > 0)
        {
            await RunAsync(Command(connection, transaction,
                $"""
                 INSERT INTO dbo.DailyTaskItems (ItemID, BusinessID, WorkDate, TemplateID, VersionID, TaskKey, Slot, OwnerID, EmployeeID, EmployeeName, BranchID, BranchName, Title, Priority, Weight, SortOrder, DueKind, OpensAt, DueAt, GraceMinutes)
                 SELECT id, @business, @day, template, version, [key], slot, owner, employee, employeeName, branch, branchName, title, priority, weight, [order], kind, opens, due, grace
                 FROM OPENJSON(@rows) {Columns};
                 """, ("@business", business), ("@day", context.Day.Date), ("@rows", JsonSerializer.Serialize(change.Insert.Select(task => Row(Guid.NewGuid(), task)), TaskDefinition.Json))), cancellationToken);
        }

        if (change.Update.Count > 0)
        {
            await RunAsync(Command(connection, transaction,
                $"""
                 INSERT INTO dbo.DailyTaskEvents (BusinessID, ItemID, TemplateID, Action, ActorID, ActorName, OldValues, NewValues)
                 SELECT @business, item.ItemID, item.TemplateID, CASE WHEN item.Status = N'Void' THEN N'Restore' ELSE N'Upgrade' END, @system, @systemName, item.Title, line.title
                 FROM dbo.DailyTaskItems AS item INNER JOIN OPENJSON(@rows) {Columns} AS line ON line.id = item.ItemID
                 WHERE item.Status = N'Void' OR item.VersionID <> line.version;

                 UPDATE item SET VersionID = line.version, EmployeeID = line.employee, EmployeeName = line.employeeName, BranchID = line.branch, BranchName = line.branchName, Title = line.title, Priority = line.priority, Weight = line.weight,
                        SortOrder = line.[order], DueKind = line.kind, OpensAt = line.opens, DueAt = line.due, GraceMinutes = line.grace, Status = N'Pending', RecordVersion = item.RecordVersion + 1
                 FROM dbo.DailyTaskItems AS item INNER JOIN OPENJSON(@rows) {Columns} AS line ON line.id = item.ItemID;
                 """, ("@business", business), ("@system", SystemId), ("@systemName", SystemName),
                ("@rows", JsonSerializer.Serialize(change.Update.Select(entry => Row(entry.Item.Id, entry.Task)), TaskDefinition.Json))), cancellationToken);
        }

        if (change.Remove.Count > 0)
        {
            await RunAsync(Command(connection, transaction,
                """
                INSERT INTO dbo.DailyTaskEvents (BusinessID, ItemID, TemplateID, Action, ActorID, ActorName, OldValues)
                SELECT @business, item.ItemID, item.TemplateID, N'Void', @system, @systemName, item.Title
                FROM dbo.DailyTaskItems AS item WHERE item.ItemID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@rows));

                UPDATE dbo.DailyTaskItems SET Status = N'Void', RecordVersion = RecordVersion + 1 WHERE ItemID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@rows));
                """, ("@business", business), ("@system", SystemId), ("@systemName", SystemName), ("@rows", JsonSerializer.Serialize(change.Remove.Select(item => item.Id)))), cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        // مهام جديدة تُنشأ عادة مرة أول كل يوم، فيكفي التنظيف معها.
        if (change.Insert.Count > 0) await ForgetOldFilesAsync(connection, business, settings.Keep, cancellationToken);
    }

    public sealed record Difference(List<PlannedTask> Insert, List<(TaskItem Item, PlannedTask Task)> Update, List<TaskItem> Remove)
    {
        public bool IsEmpty => Insert.Count + Update.Count + Remove.Count == 0;
    }

    public static Difference Compare(List<PlannedTask> plan, List<TaskItem> items, TaskContext context, DateTime now)
    {
        var known = items.ToDictionary(item => item.Key);
        var planned = plan.Select(task => task.Key).ToHashSet();
        var current = context.Templates.ToDictionary(template => template.Id, template => template.VersionId);
        var excluded = context.Staff.Where(person => person.Excluded).Select(person => person.Id).ToHashSet();
        return new(
            plan.Where(task => !known.ContainsKey(task.Key)).ToList(),
            plan.Where(task => known.TryGetValue(task.Key, out var item) && (item.Status == Cancelled || item.Status == Pending && !item.Held && !Same(item, task))).Select(task => (known[task.Key], task)).ToList(),
            // تغيّر النموذج: يُلغى ما حُذف منه. تغيّر الموظف أو فرعه: يُلغى ما لم يفت موعده فقط، فلا يختفي تأخير وقع.
            // والمستثنى يُلغى كل ما لم يبدأه، حتى ما فات موعده أو أُجّل. ما نُقل منه إلى غيره يبقى عند من استلمه.
            items.Where(item => item.Status == Pending && !planned.Contains(item.Key) && (!item.Held || (excluded.Contains(item.OwnerId) && item.EmployeeId == item.OwnerId))
                && (excluded.Contains(item.OwnerId) || !current.TryGetValue(item.TemplateId, out var version) || version != item.VersionId || now <= (item.DueAt ?? context.Day.Ends).AddMinutes(item.Grace))).ToList());
    }

    public static Task<int> SaveItemAsync(SqlConnection connection, SqlTransaction transaction, TaskItem next, int version, CancellationToken cancellationToken) =>
        RunAsync(Command(connection, transaction,
            """
            UPDATE dbo.DailyTaskItems
            SET Status = @status, EmployeeID = @employee, EmployeeName = @employeeName, DueKind = @kind, OpensAt = @opens, DueAt = @due, FinishedAt = @finished, DoneByID = @doneBy, DoneByName = @doneName, Late = @late, Issue = @issue,
                Reason = @reason, FieldValues = @values, Review = @review, ReviewNote = @note, ReviewedByID = @reviewer, ReviewedByName = @reviewerName, ReviewedAt = @reviewed, Held = @held, SentAt = @sent, RecordVersion = RecordVersion + 1
            WHERE ItemID = @id AND RecordVersion = @version;
            """, ("@id", next.Id), ("@version", version), ("@status", next.Status), ("@kind", next.DueKind), ("@late", next.Late), ("@issue", next.Issue), ("@held", next.Held))
            .With("@employee", SqlDbType.UniqueIdentifier, next.EmployeeId).With("@employeeName", SqlDbType.NVarChar, next.EmployeeName)
            .With("@opens", SqlDbType.DateTime2, next.OpensAt).With("@due", SqlDbType.DateTime2, next.DueAt).With("@finished", SqlDbType.DateTime2, next.FinishedAt)
            .With("@doneBy", SqlDbType.UniqueIdentifier, next.DoneById).With("@doneName", SqlDbType.NVarChar, next.DoneByName)
            .With("@reason", SqlDbType.NVarChar, next.Reason).With("@values", SqlDbType.NVarChar, next.Values)
            .With("@review", SqlDbType.NVarChar, next.Review).With("@note", SqlDbType.NVarChar, next.ReviewNote).With("@reviewer", SqlDbType.UniqueIdentifier, next.ReviewedById)
            .With("@reviewerName", SqlDbType.NVarChar, next.ReviewedByName).With("@reviewed", SqlDbType.DateTime2, next.ReviewedAt).With("@sent", SqlDbType.DateTime2, next.SentAt), cancellationToken);

    public static async Task<ILookup<Guid, TaskFile>> FilesAsync(SqlConnection connection, SqlTransaction? transaction, IEnumerable<Guid> items, CancellationToken cancellationToken)
    {
        var ids = items.ToList();
        return (ids.Count == 0 ? [] : await ListAsync(
            Command(connection, transaction,
                """
                SELECT entry.FileID, entry.ItemID, entry.FieldKey, entry.ContentType, entry.Repeated, entry.TakenAt, entry.CreatedAt, entry.CreatedByName, CONVERT(bit, CASE WHEN entry.Content IS NULL THEN 0 ELSE 1 END)
                FROM dbo.DailyTaskFiles AS entry WHERE entry.ItemID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@ids)) ORDER BY entry.CreatedAt;
                """, ("@ids", JsonSerializer.Serialize(ids))),
            reader => new TaskFile(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), UtcOrNull(reader, 5), Utc(reader, 6), reader.GetString(7), reader.GetBoolean(8)),
            cancellationToken)).ToLookup(file => file.ItemId);
    }

    /// <summary>بعد مدة الحفظ يُمحى محتوى الصور والفيديو، ويبقى أنها رُفعت ومتى ومِمَّن.</summary>
    private static Task ForgetOldFilesAsync(SqlConnection connection, Guid business, int days, CancellationToken cancellationToken) =>
        RunAsync(Command(connection, null,
            "UPDATE dbo.DailyTaskFiles SET Content = NULL, Thumb = NULL WHERE BusinessID = @business AND Content IS NOT NULL AND CreatedAt < DATEADD(DAY, -@days, SYSUTCDATETIME());",
            ("@business", business), ("@days", days)), cancellationToken);

    private static bool Same(TaskItem item, PlannedTask task) =>
        item.VersionId == task.Template.VersionId && item.BranchId == task.BranchId && item.EmployeeId == task.EmployeeId && item.OpensAt == task.OpensAt && item.DueAt == task.DueAt;

    public static async Task<Dictionary<Guid, TaskDefinition>> DefinitionsAsync(SqlConnection connection, IEnumerable<Guid> versions, CancellationToken cancellationToken)
    {
        var ids = versions.Distinct().ToList();
        if (ids.Count == 0) return [];
        return (await ListAsync(
            Command(connection, null, "SELECT VersionID, Definition FROM dbo.DailyTaskVersions WHERE VersionID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@ids));", ("@ids", JsonSerializer.Serialize(ids))),
            reader => (Id: reader.GetGuid(0), Definition: TaskDefinition.Parse(reader.GetString(1))), cancellationToken)).ToDictionary(row => row.Id, row => row.Definition);
    }

    public static Task EventAsync(
        SqlConnection connection, SqlTransaction transaction, Guid business, Guid? item, Guid? template, string action, Guid actor, string actorName, string? before, string? after, Guid? key, CancellationToken cancellationToken) =>
        RunAsync(
            Command(connection, transaction,
                """
                INSERT INTO dbo.DailyTaskEvents (BusinessID, ItemID, TemplateID, Action, ActorID, ActorName, OldValues, NewValues, RequestKey)
                VALUES (@business, @item, @template, @action, @actor, @actorName, @before, @after, @key);
                """, ("@business", business), ("@action", action), ("@actor", actor), ("@actorName", actorName))
                .With("@item", System.Data.SqlDbType.UniqueIdentifier, item).With("@template", System.Data.SqlDbType.UniqueIdentifier, template)
                .With("@before", System.Data.SqlDbType.NVarChar, before).With("@after", System.Data.SqlDbType.NVarChar, after)
                .With("@key", System.Data.SqlDbType.UniqueIdentifier, key), cancellationToken);
}
