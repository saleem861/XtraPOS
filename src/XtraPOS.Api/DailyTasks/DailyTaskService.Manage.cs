using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;
using static XtraPOS.Api.DailyTasks.DailyTaskStore;

namespace XtraPOS.Api.DailyTasks;

/// <summary>«متابعة المهمات» للمدير (كل الفروع) والمشرف (فروعه)، و«إعدادات المهمات والنماذج» للمدير وحده.</summary>
public sealed partial class DailyTaskService
{
    /// <param name="Version">آخر إصدار رآه من يعدّل: تعديلان معاً لا يمحو أحدهما الآخر.</param>
    /// <param name="Tomorrow">يسري من الغد. وإلا من اليوم، فتتغير المهام التي لم تبدأ وحدها.</param>
    public sealed record TemplateRequest(Guid? Id, string? Name, TaskDefinition? Definition, int Version = 0, bool Tomorrow = false);

    public sealed record StateRequest(string? State);

    public sealed record PreviewRequest(Guid? Id, string? Name, TaskDefinition? Definition, DateOnly? Date);

    private const string Mine = "(@all = 1 OR {0}.BranchID IN (SELECT access.BranchID FROM dbo.UserBranchAccess AS access WHERE access.UserID = @actor AND access.IsActive = 1))";

    private static (string, object?)[] Scope(PosDeviceContext actor, bool all) => [("@business", actor.BusinessId), ("@actor", actor.UserId), ("@all", all)];

    private static void ManagerOnly(bool all)
    {
        if (!all) throw new DailyTaskException("إعدادات المهمات والنماذج للمدير فقط.", StatusCodes.Status403Forbidden);
    }

    public async Task<object> DayAsync(PosDeviceContext actor, bool all, DateOnly? date, CancellationToken cancellationToken)
    {
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var settings = await SettingsAsync(connection, actor.BusinessId, cancellationToken);
        var now = await NowAsync(connection, null, cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken);
        var today = context.Day.Date;
        var day = date ?? today;
        if (day > today) throw new DailyTaskException("المتابعة لليوم وما قبله.");
        if (day == today && settings.Enabled) await SyncAsync(connection, actor.BusinessId, context, settings, now, cancellationToken);
        if (day != today) context = await ContextAsync(connection, actor.BusinessId, now, day, cancellationToken);
        var items = await ItemsAsync(connection, null, $"item.BusinessID = @business AND item.WorkDate = @day AND item.Status <> N'Void' AND {string.Format(Mine, "item")}", cancellationToken, [.. Scope(actor, all), ("@day", day)]);
        var definitions = await DefinitionsAsync(connection, items.Select(item => item.VersionId), cancellationToken);
        // من لم يداوم ولم يعمل شيئاً: يظهر ولا تُحسب مهامه عليه.
        var active = items.Where(item => item.Status != Pending && item.EmployeeId is not null).Select(item => item.EmployeeId!.Value).ToHashSet();
        var files = await FilesAsync(connection, null, items.Select(item => item.Id), cancellationToken);
        var branches = await BranchesAsync(connection, null, actor, all, cancellationToken);
        var shifts = (await ShiftsAsync(connection, actor.BusinessId, "WorkDate = @day", cancellationToken, ("@day", day))).ToDictionary(entry => entry.EmployeeId);
        return new
        {
            enabled = settings.Enabled, now, today, day, timeZone = Zone.Id, canDecideOwn = all,
            branches = branches.Select(branch => new { id = branch.Id, name = branch.Name }),
            // من يُكلَّف بمهمة: موظفو فروع هذا المسؤول.
            staff = context.Staff.Where(person => branches.Any(branch => person.Branches.Contains(branch.Id))).Select(person => new { id = person.Id, name = person.Name }),
            absent = context.Attendance ? items.Where(item => item.EmployeeId is Guid id && !context.Present.Contains(id) && !active.Contains(id)).Select(item => item.EmployeeId).Distinct().ToList() : [],
            left = context.Left.Select(entry => new { id = entry.Key, at = entry.Value }), attendance = context.Attendance, ended = now >= context.Day.Ends,
            substitutes = settings.Substitutes ?? [],
            shifts = shifts.Values.Where(entry => items.Any(item => Belongs(item, entry.EmployeeId))).Select(entry => new
            {
                id = entry.EmployeeId, state = entry.State, note = entry.Note, by = entry.By, at = entry.At, version = entry.Version,
                // تسليم وصل متأخراً بعد الاعتماد، أو قرار تغيّر: يراه المسؤول ولا يتغير ما اعتمده بصمت.
                changed = all && entry.State == Approved && entry.Summary != SummaryOf(items.Where(item => Belongs(item, entry.EmployeeId))),
            }),
            tasks = items.Select(item => ItemView(item, definitions, files, context, now, Guid.Empty)),
        };
    }

    private static Task<List<(Guid Id, string Name)>> BranchesAsync(SqlConnection connection, SqlTransaction? transaction, PosDeviceContext actor, bool all, CancellationToken cancellationToken) =>
        ListAsync(Command(connection, transaction, $"SELECT branch.BranchID, branch.BranchName FROM dbo.Branches AS branch WHERE branch.BusinessID = @business AND branch.IsActive = 1 AND {string.Format(Mine, "branch")} ORDER BY branch.BranchName;", Scope(actor, all)),
            reader => (reader.GetGuid(0), reader.GetString(1)), cancellationToken);

    public async Task<object> EventsAsync(PosDeviceContext actor, bool all, Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var events = await ListAsync(Command(connection, null,
            $"""
             SELECT entry.EventID, entry.Action, entry.ActorName, entry.CreatedAt, entry.OldValues, entry.NewValues
             FROM dbo.DailyTaskEvents AS entry INNER JOIN dbo.DailyTaskItems AS item ON item.ItemID = entry.ItemID
             WHERE entry.ItemID = @id AND item.BusinessID = @business AND {string.Format(Mine, "item")}
             ORDER BY entry.EventID;
             """, [.. Scope(actor, all), ("@id", id)]),
            reader => new { id = reader.GetInt64(0), action = reader.GetString(1), by = reader.GetString(2), at = Utc(reader, 3), before = ReasonOf(Text(reader, 4)), after = ReasonOf(Text(reader, 5)), files = reader.GetString(1) is "Done" or "Unable" ? Guids(Text(reader, 5)) : [] }, cancellationToken);
        return new { events };
    }

    /// <summary>ملفات المحاولة كما سُلّمت: المحاولات السابقة تبقى ظاهرة بعد إعادة التصحيح.</summary>
    private static List<Guid> Guids(string? snapshot)
    {
        if (snapshot is null) return [];
        using var document = JsonDocument.Parse(snapshot);
        return !document.RootElement.TryGetProperty("values", out var values) ? [] : values.EnumerateObject()
            .Where(entry => entry.Value.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
            .SelectMany(entry => entry.Value.GetProperty("list").EnumerateArray().Select(value => Guid.TryParse(value.GetString(), out var id) ? id : Guid.Empty)).Where(id => id != Guid.Empty).ToList();
    }

    /// <summary>سبب التعذر من لقطة الحدث، وهو ما يهم قراءته في السجل.</summary>
    private static string? ReasonOf(string? snapshot)
    {
        if (snapshot is null || !snapshot.StartsWith('{')) return null;
        using var document = JsonDocument.Parse(snapshot);
        return document.RootElement.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;
    }

    public async Task<object> SetupAsync(PosDeviceContext actor, bool all, CancellationToken cancellationToken)
    {
        ManagerOnly(all);
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        return await ReadSetupAsync(connection, actor, cancellationToken);
    }

    private static async Task<object> ReadSetupAsync(SqlConnection connection, PosDeviceContext actor, CancellationToken cancellationToken, IReadOnlyList<string>? warnings = null, Guid? saved = null)
    {
        var settings = await SettingsAsync(connection, actor.BusinessId, cancellationToken);
        var now = await NowAsync(connection, null, cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken);
        var templates = await ListAsync(Command(connection, null,
            """
            SELECT template.TemplateID, template.TemplateName, template.State, template.LastVersion, version.EffectiveFrom, version.Definition, version.CreatedAt, version.CreatedByName
            FROM dbo.DailyTaskTemplates AS template INNER JOIN dbo.DailyTaskVersions AS version ON version.TemplateID = template.TemplateID AND version.VersionNumber = template.LastVersion
            WHERE template.BusinessID = @business AND template.Urgent = 0 ORDER BY template.CreatedAt, template.TemplateID;
            """, ("@business", actor.BusinessId)),
            reader => new
            {
                id = reader.GetGuid(0), name = reader.GetString(1), state = reader.GetString(2), version = reader.GetInt32(3), effectiveFrom = DateOnly.FromDateTime(reader.GetDateTime(4)),
                definition = TaskDefinition.Parse(reader.GetString(5)), updatedAt = Utc(reader, 6), updatedBy = reader.GetString(7),
            }, cancellationToken);
        var roles = await ListAsync(Command(connection, null, "SELECT RoleID, RoleName FROM dbo.Roles WHERE IsActive = 1 ORDER BY RoleName;"), reader => new { id = reader.GetGuid(0), name = reader.GetString(1) }, cancellationToken);
        var groups = await ListAsync(Command(connection, null, "SELECT GroupID, GroupName FROM dbo.StaffAttendanceGroups WHERE BusinessID = @business AND IsActive = 1 ORDER BY GroupName;", ("@business", actor.BusinessId)),
            reader => new { id = reader.GetGuid(0), name = reader.GetString(1) }, cancellationToken);
        return new
        {
            settings = new { settings.Enabled, title = settings.Title ?? DailyTaskSettings.DefaultTitle, keepDays = settings.Keep, remindMinutes = settings.Remind, againMinutes = settings.Again, escalateMinutes = settings.Escalate, substitutes = settings.Substitutes ?? [] }, today = context.Day.Date, timeZone = Zone.Id, attendance = context.Attendance,
            eveningStart = SalesTargetTime(context.Day.EveningStart), templates,
            // المستثنون، ومن يشمله نموذج فعّال لولا الاستثناء: إلغاء الاستثناء يعيد المهام لهؤلاء وحدهم.
            excluded = context.Staff.Where(person => person.Excluded).Select(person => person.Id),
            covered = context.Staff.Where(person => templates.Any(template => template.state == "Active" && DailyTaskPlanner.Covers(template.definition.Audience!, person))).Select(person => person.Id),
            branches = context.Branches.Select(branch => new { id = branch.Id, name = branch.Name }),
            employees = context.Staff.Select(person => new { id = person.Id, name = person.Name }), roles, groups, warnings = warnings ?? [], saved,
        };
    }

    private static string SalesTargetTime(TimeSpan time) => Targets.SalesTargetRules.FormatTime(time);

    public async Task<object> SaveSettingsAsync(PosDeviceContext actor, bool all, DailyTaskSettings request, CancellationToken cancellationToken)
    {
        ManagerOnly(all);
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        if (request.Keep is < 7 or > 730) throw new DailyTaskException("مدة حفظ الصور من 7 أيام إلى 730 يوماً.");
        if (new[] { request.Remind, request.Again, request.Escalate }.Any(minutes => minutes is < 0 or > 720)) throw new DailyTaskException("مدة التنبيه من 0 إلى 720 دقيقة.");
        var staff = (await ContextAsync(connection, actor.BusinessId, await NowAsync(connection, null, cancellationToken), null, cancellationToken)).Staff.Select(person => person.Id).ToHashSet();
        // من تُرك عمله لا يبقى بديلاً ولا أصيلاً.
        var substitutes = request.Substitutes?.Where(entry => entry.Key != entry.Value && staff.Contains(entry.Key) && staff.Contains(entry.Value)).ToDictionary();
        // المستثنون لهم شاشتهم: حفظ الإعدادات من جهاز لا يعيد من استُثني من جهاز آخر.
        await ChangeSettingsAsync(connection, actor, before => request with { Title = TaskDefinition.Text(request.Title, 40), Substitutes = substitutes, Excluded = before.Excluded }, cancellationToken);
        return await ReadSetupAsync(connection, actor, cancellationToken);
    }

    public sealed record ExcludeRequest(Guid EmployeeId, bool Excluded);

    /// <summary>«استثناء موظفين» (المالك 29 ديسمبر 2026): يسري فوراً على كل النماذج، الحالية والقادمة. ما لم يبدأه اليوم يُلغى، وما سلّمه يبقى، وإلغاء الاستثناء يعيد مهام اليوم.</summary>
    public async Task<object> ExcludeAsync(PosDeviceContext actor, bool all, ExcludeRequest request, CancellationToken cancellationToken)
    {
        ManagerOnly(all);
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var now = await NowAsync(connection, null, cancellationToken);
        var staff = (await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken)).Staff.Select(person => person.Id).ToHashSet();
        if (!staff.Contains(request.EmployeeId)) throw new DailyTaskException("هذا الموظف لم يعد فعالاً.", StatusCodes.Status404NotFound);
        var settings = await ChangeSettingsAsync(connection, actor, before =>
        {
            var others = (before.Excluded ?? []).Where(id => id != request.EmployeeId && staff.Contains(id));
            return before with { Excluded = [.. others, .. request.Excluded ? [request.EmployeeId] : Array.Empty<Guid>()] };
        }, cancellationToken);
        if (settings.Enabled) await SyncAsync(connection, actor.BusinessId, await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken), settings, now, cancellationToken);
        return await ReadSetupAsync(connection, actor, cancellationToken);
    }

    /// <summary>قراءة الإعدادات وتعديلها تحت قفل واحد: تعديلان معاً من جهازين لا يضيع أحدهما.</summary>
    private static async Task<DailyTaskSettings> ChangeSettingsAsync(SqlConnection connection, PosDeviceContext actor, Func<DailyTaskSettings, DailyTaskSettings> change, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var before = ParseSettings((await ListAsync(Command(connection, transaction, "SELECT Settings FROM dbo.DailyTaskSettings WITH (UPDLOCK, HOLDLOCK) WHERE BusinessID = @business;", ("@business", actor.BusinessId)),
            reader => reader.GetString(0), cancellationToken)).FirstOrDefault());
        var next = change(before);
        await RunAsync(Command(connection, transaction,
            """
            UPDATE dbo.DailyTaskSettings SET Settings = @settings, UpdatedAt = SYSUTCDATETIME(), UpdatedByID = @actor, UpdatedByName = @name WHERE BusinessID = @business;
            IF @@ROWCOUNT = 0 INSERT INTO dbo.DailyTaskSettings (BusinessID, Settings, UpdatedByID, UpdatedByName) VALUES (@business, @settings, @actor, @name);
            """, ("@business", actor.BusinessId), ("@settings", JsonSerializer.Serialize(next, TaskDefinition.Json)), ("@actor", actor.UserId), ("@name", actor.DisplayName)), cancellationToken);
        await EventAsync(connection, transaction, actor.BusinessId, null, null, "Settings", actor.UserId, actor.DisplayName,
            JsonSerializer.Serialize(before, TaskDefinition.Json), JsonSerializer.Serialize(next, TaskDefinition.Json), null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return next;
    }

    public async Task<object> SaveTemplateAsync(PosDeviceContext actor, bool all, TemplateRequest request, CancellationToken cancellationToken)
    {
        ManagerOnly(all);
        var name = TaskDefinition.Text(request.Name, 120) ?? throw new DailyTaskException("اكتب اسم النموذج.");
        var definition = (request.Definition ?? new(null, null, null)).Clean();
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, await NowAsync(connection, null, cancellationToken), null, cancellationToken);
        await CheckAudienceAsync(connection, actor, definition.Audience!, context, cancellationToken);
        var id = request.Id ?? Guid.NewGuid();
        var from = request.Tomorrow ? context.Day.Date.AddDays(1) : context.Day.Date;
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            string? before = null;
            var number = 1;
            if (request.Id is null)
            {
                await RunAsync(Command(connection, transaction, "INSERT INTO dbo.DailyTaskTemplates (TemplateID, BusinessID, TemplateName, LastVersion, CreatedByID, CreatedByName) VALUES (@id, @business, @name, 1, @actor, @actorName);",
                    ("@id", id), ("@business", actor.BusinessId), ("@name", name), ("@actor", actor.UserId), ("@actorName", actor.DisplayName)), cancellationToken);
            }
            else
            {
                var current = (await ListAsync(Command(connection, transaction,
                    """
                    SELECT template.LastVersion, version.Definition FROM dbo.DailyTaskTemplates AS template WITH (UPDLOCK, HOLDLOCK)
                    INNER JOIN dbo.DailyTaskVersions AS version ON version.TemplateID = template.TemplateID AND version.VersionNumber = template.LastVersion
                    WHERE template.TemplateID = @id AND template.BusinessID = @business;
                    """, ("@id", id), ("@business", actor.BusinessId)), reader => (Version: reader.GetInt32(0), Definition: reader.GetString(1)), cancellationToken)).FirstOrDefault();
                if (current.Definition is null) throw new DailyTaskException("النموذج غير موجود.", StatusCodes.Status404NotFound);
                if (current.Version != request.Version) throw new DailyTaskException("عُدّل هذا النموذج من جهاز آخر بعد أن فتحته. ارجع وافتحه من جديد حتى لا يضيع التعديل الآخر.", StatusCodes.Status409Conflict);
                before = current.Definition;
                number = current.Version + 1;
                await RunAsync(Command(connection, transaction, "UPDATE dbo.DailyTaskTemplates SET TemplateName = @name, LastVersion = @number WHERE TemplateID = @id;", ("@id", id), ("@name", name), ("@number", number)), cancellationToken);
            }

            await RunAsync(Command(connection, transaction,
                "INSERT INTO dbo.DailyTaskVersions (VersionID, TemplateID, VersionNumber, EffectiveFrom, Definition, CreatedByID, CreatedByName) VALUES (@version, @id, @number, @from, @definition, @actor, @actorName);",
                ("@version", Guid.NewGuid()), ("@id", id), ("@number", number), ("@from", from), ("@definition", definition.ToJson()), ("@actor", actor.UserId), ("@actorName", actor.DisplayName)), cancellationToken);
            await EventAsync(connection, transaction, actor.BusinessId, null, id, request.Id is null ? "TemplateCreate" : "TemplateEdit", actor.UserId, actor.DisplayName, before, definition.ToJson(), null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        logger.LogInformation("Daily task template {Template} saved by {User}, effective {From}.", id, actor.UserId, from);
        var warnings = Warnings(Simulate(context with { Day = context.Day with { Date = from } }, new(id, name, Guid.Empty, definition)), id);
        return await ReadSetupAsync(connection, actor, cancellationToken, warnings, id);
    }

    public async Task<object> SetStateAsync(PosDeviceContext actor, bool all, Guid id, StateRequest request, CancellationToken cancellationToken)
    {
        ManagerOnly(all);
        if (request.State is not ("Active" or "Stopped" or "Archived")) throw new DailyTaskException("حالة النموذج غير صالحة.");
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            var before = (await ListAsync(Command(connection, transaction, "SELECT State FROM dbo.DailyTaskTemplates WITH (UPDLOCK, HOLDLOCK) WHERE TemplateID = @id AND BusinessID = @business;", ("@id", id), ("@business", actor.BusinessId)),
                reader => reader.GetString(0), cancellationToken)).FirstOrDefault() ?? throw new DailyTaskException("النموذج غير موجود.", StatusCodes.Status404NotFound);
            if (before != request.State)
            {
                await RunAsync(Command(connection, transaction, "UPDATE dbo.DailyTaskTemplates SET State = @state WHERE TemplateID = @id;", ("@id", id), ("@state", request.State)), cancellationToken);
                await EventAsync(connection, transaction, actor.BusinessId, null, id, "TemplateState", actor.UserId, actor.DisplayName, before, request.State, null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return await ReadSetupAsync(connection, actor, cancellationToken);
    }

    /// <summary>من تصله المهام في يوم معين، قبل الحفظ. لا يكتب شيئاً.</summary>
    public async Task<object> PreviewAsync(PosDeviceContext actor, bool all, PreviewRequest request, CancellationToken cancellationToken)
    {
        ManagerOnly(all);
        var definition = (request.Definition ?? new(null, null, null)).Clean();
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, await NowAsync(connection, null, cancellationToken), request.Date, cancellationToken);
        await CheckAudienceAsync(connection, actor, definition.Audience!, context, cancellationToken);
        var id = request.Id ?? Guid.NewGuid();
        var plan = Simulate(context, new(id, TaskDefinition.Text(request.Name, 120) ?? "هذا النموذج", Guid.Empty, definition));
        return new
        {
            day = context.Day.Date,
            timeZone = Zone.Id,
            people = plan.Tasks.Where(task => task.Template.Id == id).GroupBy(task => task.OwnerId).Select(group => new
            {
                id = group.Key, name = group.First().EmployeeName, branch = group.First().BranchName,
                tasks = group.OrderBy(task => task.DueAt ?? DateTime.MaxValue).ThenBy(task => task.Order).Select(task => new { title = task.Line.Title, dueKind = task.Line.Timing!.Kind, opensAt = task.OpensAt, dueAt = task.DueAt }),
            }),
            // لم تُعرف ورديته بعد: تظهر مهامه عند تسجيل حضوره.
            waitsForShift = definition.Audience!.Shift != "all" && !definition.Audience.Shared && context.Staff.Any(person => person.Shift is null),
            warnings = Warnings(plan, id),
        };
    }

    private static TaskPlan Simulate(TaskContext context, TaskTemplate template) =>
        DailyTaskPlanner.Plan(context.Day, [.. context.Templates.Where(entry => entry.Id != template.Id), template], context.Staff, context.Branches);

    private static List<string> Warnings(TaskPlan plan, Guid template)
    {
        static string People(IEnumerable<PlannedTask> tasks) => tasks.Select(task => task.EmployeeName).Distinct().ToList() is var names && names.Count > 3 ? $"{string.Join("، ", names.Take(3))} وغيرهم" : string.Join("، ", names);
        var repeated = plan.Repeated.Where(pair => pair.First.Template.Id == template || pair.Second.Template.Id == template)
            .GroupBy(pair => (pair.First.Line.Title, Other: pair.First.Template.Id == template ? pair.Second.Template.Name : pair.First.Template.Name))
            .Select(group => $"«{group.Key.Title}» مكررة: موجودة أيضاً في نموذج «{group.Key.Other}» لـ{People(group.Select(pair => pair.First))}. ستظهر مرتين.");
        var overridden = plan.Overridden.Where(pair => pair.Hidden.Template.Id == template || pair.Winner.Template.Id == template)
            .GroupBy(pair => (pair.Hidden.Line.Title, From: pair.Winner.Template.Name, Instead: pair.Hidden.Template.Name))
            .Select(group => $"«{group.Key.Title}» لـ{People(group.Select(pair => pair.Hidden))} تؤخذ من «{group.Key.From}» لأنه أخص من «{group.Key.Instead}».");
        return [.. repeated, .. overridden];
    }

    private static async Task CheckAudienceAsync(SqlConnection connection, PosDeviceContext actor, TaskAudience audience, TaskContext context, CancellationToken cancellationToken)
    {
        if (audience.Branches!.Any(id => context.Branches.All(branch => branch.Id != id))) throw new DailyTaskException("أحد الفروع المختارة غير موجود. راجع «لمن المهام».");
        if (audience.Employees!.Any(id => context.Staff.All(person => person.Id != id))) throw new DailyTaskException("أحد الموظفين المختارين لم يعد فعالاً. راجع «لمن المهام».");
        await using var command = Command(connection, null,
            """
            SELECT (SELECT COUNT(*) FROM dbo.Roles WHERE IsActive = 1 AND RoleID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@roles)))
                 + (SELECT COUNT(*) FROM dbo.StaffAttendanceGroups WHERE BusinessID = @business AND IsActive = 1 AND GroupID IN (SELECT CONVERT(uniqueidentifier, value) FROM OPENJSON(@groups)));
            """, ("@business", actor.BusinessId), ("@roles", JsonSerializer.Serialize(audience.Roles)), ("@groups", JsonSerializer.Serialize(audience.Groups)));
        if ((int)(await command.ExecuteScalarAsync(cancellationToken))! != audience.Roles!.Count + audience.Groups!.Count) throw new DailyTaskException("أحد الأدوار أو المجموعات المختارة لم يعد موجوداً. راجع «لمن المهام».");
    }
}
