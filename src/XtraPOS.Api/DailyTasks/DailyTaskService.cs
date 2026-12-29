using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using static XtraPOS.Api.Attendance.AttendanceStore;
using static XtraPOS.Api.DailyTasks.DailyTaskStore;

namespace XtraPOS.Api.DailyTasks;

/// <summary>
/// «سجل المهمات اليومية» (المالك 26 ديسمبر 2026، المرحلة الأولى). مع المركز: كل البيانات عليه من أي فرع أو هاتف. الجهاز الواحد بلا مركز: على قاعدته نفسها.
/// مهام اليوم تُنشأ من النماذج عند أول فتح للبرنامج من أي موظف، بمفتاح فريد يمنع التكرار. هذا الجزء للموظف، والإدارة في DailyTaskService.Manage.cs.
/// </summary>
public sealed partial class DailyTaskService(SqlConnectionFactory connections, SyncEndpointStore endpoints, ILogger<DailyTaskService> logger)
{
    private const string CentralRequired = "المهام تحتاج الاتصال بالمركز، والمركز غير متاح الآن.";
    /// <summary>ضغطة «تم» بالخطأ يتراجع عنها صاحبها خلال هذه الدقائق. بعدها النتيجة ثابتة.</summary>
    public const int UndoMinutes = 10;
    private const int HistoryDays = 60;
    /// <summary>أكثر من هذا بين التنفيذ ووصوله = سُجل بلا اتصال.</summary>
    private const int OfflineSeconds = 120;
    private const int MaxOfflineHours = 36;
    private const int FutureDays = 7;

    /// <param name="Action">draft أو done أو unable أو undo.</param>
    /// <param name="Key">معرّف الضغطة: إعادة الإرسال بعد انقطاع لا تُسجَّل مرتين.</param>
    /// <param name="Version">نسخة المهمة التي رآها الموظف: من سبقه من جهاز آخر لا يُكتب فوقه.</param>
    /// <param name="AgoSeconds">حُفظت على الجهاز بلا اتصال قبل هذه المدة: وقت التنفيذ بساعة الجهاز، ووقت الوصول يُسجَّل معه.</param>
    public sealed record ActRequest(string? Action, Guid Key, int Version, Dictionary<string, TaskFieldValue>? Values = null, string? Reason = null, int AgoSeconds = 0);

    public async Task<object> MineAsync(PosDeviceContext actor, DateOnly? date, CancellationToken cancellationToken)
    {
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var settings = await SettingsAsync(connection, actor.BusinessId, cancellationToken);
        if (!settings.Enabled) return new { enabled = false };
        return await ReadMineAsync(connection, actor, settings, date, cancellationToken);
    }

    private static async Task<object> ReadMineAsync(SqlConnection connection, PosDeviceContext actor, DailyTaskSettings settings, DateOnly? date, CancellationToken cancellationToken)
    {
        var now = await NowAsync(connection, null, cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken);
        var business = context.Day.Date;
        // من بقي على رأس العمل بعد بداية اليوم الجديد يكمل مهام ورديته، لا مهام اليوم التالي.
        var running = await ListAsync(Command(connection, null,
            "SELECT TOP (1) WorkDate FROM dbo.StaffAttendance WHERE BusinessID = @business AND EmployeeID = @employee AND OutAt IS NULL AND Voided = 0 AND NeedsReview = 0 AND InAt > DATEADD(HOUR, -18, @now) ORDER BY InAt DESC;",
            ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@now", now)), reader => DateOnly.FromDateTime(reader.GetDateTime(0)), cancellationToken);
        var today = context.Attendance && running.Count > 0 ? running[0] : business;
        var day = date ?? today;
        if (day < today.AddDays(-HistoryDays) || day > today.AddDays(FutureDays)) throw new DailyTaskException("التاريخ خارج ما يمكن عرضه.");
        if (day != business) context = await ContextAsync(connection, actor.BusinessId, now, day, cancellationToken);

        var shift = (await ShiftsAsync(connection, actor.BusinessId, "EmployeeID = @me AND State = N'Returned' AND WorkDate >= DATEADD(DAY, -7, @day)", cancellationToken, ("@me", actor.UserId), ("@day", today)))
            .Select(entry => new { day = entry.Day, note = entry.Note, by = entry.By }).FirstOrDefault();
        object View(IEnumerable<object> tasks) => new
        {
            enabled = true, title = settings.Title ?? DailyTaskSettings.DefaultTitle, now, today, day, timeZone = Zone.Id, undoMinutes = UndoMinutes, remind = settings.Remind, again = settings.Again, tasks, shift,
        };
        var me = context.Staff.FirstOrDefault(person => person.Id == actor.UserId);
        // الموظف يرى مهامه بالترتيب الذي ضبطه المدير في النموذج: الطارئة أولاً، ثم النماذج بترتيب إنشائها، ثم ترتيب المهام داخل النموذج.
        var rank = context.Templates.Select((template, index) => (template, index)).ToDictionary(entry => entry.template.Id, entry => entry.template.Urgent ? -1 : entry.index);
        if (day > today && day > business)
        {
            // القادمة عرض فقط: تُنشأ في يومها، وقد يتغير النموذج قبله.
            var coming = DailyTaskPlanner.Plan(context.Day, context.Templates, context.Staff, context.Branches, settings.Substitutes).Tasks
                .Where(task => task.EmployeeId == actor.UserId || (task.EmployeeId is null && task.BranchId == actor.BranchId && me is not null && DailyTaskPlanner.Shares(task.Template.Definition.Audience!, me, task.BranchId)))
                .OrderBy(task => task.Template.Urgent ? 0 : 1).ThenBy(task => rank.GetValueOrDefault(task.Template.Id, int.MaxValue)).ThenBy(task => task.Template.Definition.Tasks!.IndexOf(task.Line)).ThenBy(task => task.Slot);
            return View(coming.Select(task => (object)new
            {
                id = (Guid?)null, title = task.Line.Title, details = task.Line.Details, section = SectionOf(task.Template.Definition, task.Line), priority = task.Line.Priority, status = Pending, dueKind = task.Line.Timing!.Kind,
                opensAt = task.OpensAt, dueAt = task.DueAt, late = false, locked = true, shared = task.EmployeeId is null, fields = task.Line.Fields, values = new { }, version = 0,
            }));
        }

        if (day >= business) await SyncAsync(connection, actor.BusinessId, context, settings, now, cancellationToken);
        var items = await ItemsAsync(connection, null,
            // المعادة للتصحيح من يوم سابق تبقى أمام صاحبها حتى يسلمها.
            """
            item.BusinessID = @business AND item.Status <> N'Void'
            AND (item.WorkDate = @day OR (@day = @today AND item.WorkDate BETWEEN DATEADD(DAY, -7, @day) AND @day AND item.Review = N'Returned' AND item.Status = N'Draft'))
            AND (item.EmployeeID = @me OR (item.EmployeeID IS NULL AND item.BranchID = @branch))
            """,
            cancellationToken, ("@business", actor.BusinessId), ("@day", day), ("@today", today), ("@me", actor.UserId), ("@branch", actor.BranchId));
        var definitions = await DefinitionsAsync(connection, items.Select(item => item.VersionId), cancellationToken);
        var files = await FilesAsync(connection, null, items.Select(item => item.Id), cancellationToken);
        // المستثنى لا تظهر له البطاقة أصلاً، إلا إن بقي له ما بدأه أو كُلّف بشيء باسمه. running: السجل شغّال لغيره، فمتابعة المدير والمشرف تبقى.
        if (me is { Excluded: true } && day == today && items.All(item => item.EmployeeId is null && item.DoneById != actor.UserId)) return new { enabled = false, running = true };
        return View(items
            .Where(item => item.EmployeeId is not null || item.DoneById == actor.UserId || (me is not null && DailyTaskPlanner.Shares(definitions[item.VersionId].Audience!, me, item.BranchId)))
            .OrderBy(item => item.WorkDate).ThenBy(item => rank.GetValueOrDefault(item.TemplateId, int.MaxValue)).ThenBy(item => DailyTaskPlanner.Position(definitions[item.VersionId], item.TaskKey)).ThenBy(item => item.Slot)
            .Select(item => ItemView(item, definitions, files, context, now, actor.UserId)));
    }

    /// <summary>مهمة أمس تُكمَّل متأخرة خلال اليوم التالي، ثم تُقفل. والمعادة للتصحيح يُحسب لها موعدها الجديد.</summary>
    private static bool Locked(TaskItem item, TaskDay day, DateTime now) => now >= (item.Review == Returned && item.DueAt > day.Ends ? item.DueAt.Value : day.Ends).AddDays(1);

    private static string? SectionOf(TaskDefinition definition, TaskLine? line) => definition.Sections!.FirstOrDefault(section => section.Key == line?.Section)?.Name;

    /// <summary>التأخر علامة زمنية وحدها: لا تخفي أن المهمة سُلّمت.</summary>
    internal static bool IsLate(TaskItem item, TaskDay day, DateTime now) =>
        item.Status is Done or Unable or Exempt ? item.Late : now > (item.DueAt ?? day.Ends).AddMinutes(item.Grace);

    private static object ItemView(TaskItem item, Dictionary<Guid, TaskDefinition> definitions, ILookup<Guid, TaskFile> files, TaskContext context, DateTime now, Guid viewer)
    {
        var day = context.Day with { Date = item.WorkDate };
        var definition = definitions[item.VersionId];
        var line = definition.Tasks!.FirstOrDefault(task => task.Key == item.TaskKey);
        return new
        {
            id = (Guid?)item.Id, title = item.Title, details = line?.Details, link = line?.Link, section = SectionOf(definition, line), priority = item.Priority, weight = item.Weight, status = item.Status, dueKind = item.DueKind,
            opensAt = item.OpensAt, dueAt = item.DueAt, late = IsLate(item, day, now), issue = item.Issue, locked = Locked(item, day, now), shared = item.EmployeeId is null,
            employeeId = item.EmployeeId, employeeName = item.EmployeeName,
            // نُقلت إليه أو ينوب فيها عن غيره.
            insteadOf = item.EmployeeId is null || item.EmployeeId == item.OwnerId ? null : context.Staff.FirstOrDefault(person => person.Id == item.OwnerId)?.Name, branchId = item.BranchId, branchName = item.BranchName, templateId = item.TemplateId,
            finishedAt = item.FinishedAt, doneBy = item.DoneByName, reason = item.Reason, canUndo = CanUndo(item, viewer, now),
            fields = line?.Fields ?? [], values = ValuesOf(item), version = item.RecordVersion, workDate = item.WorkDate,
            review = item.Review, reviewNote = item.ReviewNote, reviewedBy = item.ReviewedByName, reviewedAt = item.ReviewedAt, sentAt = item.SentAt,
            files = files[item.Id].Select(file => new { id = file.Id, field = file.Field, video = file.Type.StartsWith("video/"), repeated = file.Repeated, takenAt = file.TakenAt, at = file.At, by = file.By, kept = file.Kept }),
        };
    }

    private static bool CanUndo(TaskItem item, Guid viewer, DateTime now) =>
        item.Status is Done or Unable && item.Review is null or Waiting && item.DoneById == viewer && item.FinishedAt is DateTime at && now <= at.AddMinutes(UndoMinutes);

    private static Dictionary<string, TaskFieldValue> ValuesOf(TaskItem item) =>
        item.Values is null ? [] : JsonSerializer.Deserialize<Dictionary<string, TaskFieldValue>>(item.Values, TaskDefinition.Json) ?? [];

    public async Task<object> ActAsync(PosDeviceContext actor, Guid id, ActRequest request, CancellationToken cancellationToken)
    {
        if (request.Action is not ("draft" or "done" or "unable" or "undo") || request.Key == Guid.Empty) throw new DailyTaskException("طلب التنفيذ غير مكتمل.");
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var settings = await SettingsAsync(connection, actor.BusinessId, cancellationToken);
        if (!settings.Enabled) throw new DailyTaskException("سجل المهمات غير مفعّل.", StatusCodes.Status409Conflict);
        var now = await NowAsync(connection, null, cancellationToken);
        var (found, context, definition) = await OwnAsync(connection, actor, id, now, cancellationToken);

        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            var item = (await ItemsAsync(connection, transaction, "item.ItemID = @id AND item.BusinessID = @business", cancellationToken, ("@id", id), ("@business", actor.BusinessId))).Single();
            if (!await SeenAsync(connection, transaction, request.Key, cancellationToken))
            {
                var files = (await FilesAsync(connection, transaction, [id], cancellationToken))[id].ToList();
                var next = Decide(item, request, definition, files, context.Day, now, actor);
                if (await SaveItemAsync(connection, transaction, next, request.Version, cancellationToken) == 0) throw new DailyTaskException("تغيّرت هذه المهمة من جهاز آخر. راجع حالتها الآن.", StatusCodes.Status409Conflict);
                await EventAsync(connection, transaction, actor.BusinessId, id, item.TemplateId, request.Action switch { "draft" => "Draft", "done" => "Done", "unable" => "Unable", _ => "Undo" },
                    actor.UserId, actor.DisplayName, Snapshot(item), Snapshot(next), request.Key, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        // المعادة من يوم سابق تُعرض مع مهام اليوم، فيُعاد اليوم الحالي لا يومها القديم.
        return await ReadMineAsync(connection, actor, settings, found.Review == Returned ? null : found.WorkDate, cancellationToken);
    }

    /// <summary>مهمة يحق لهذا الموظف العمل عليها. مهمة غيره كأنها غير موجودة: لا يُكشف وجودها بتجربة المعرّفات.</summary>
    private static async Task<(TaskItem Item, TaskContext Context, TaskDefinition Definition)> OwnAsync(SqlConnection connection, PosDeviceContext actor, Guid id, DateTime now, CancellationToken cancellationToken)
    {
        var found = await OneAsync(connection, null, actor, id, cancellationToken);
        if (found is null || (found.EmployeeId is Guid owner ? owner != actor.UserId : found.BranchId != actor.BranchId)) throw NotFound();
        var context = await ContextAsync(connection, actor.BusinessId, now, found.WorkDate, cancellationToken);
        var definition = (await DefinitionsAsync(connection, [found.VersionId], cancellationToken))[found.VersionId];
        if (found.EmployeeId is null && found.DoneById != actor.UserId
            && !(context.Staff.FirstOrDefault(person => person.Id == actor.UserId) is { } me && DailyTaskPlanner.Shares(definition.Audience!, me, found.BranchId))) throw NotFound();
        return (found, context, definition);
    }

    /// <summary>حالة المهمة بعد طلب الموظف، أو سبب رفضه.</summary>
    private static TaskItem Decide(TaskItem item, ActRequest request, TaskDefinition definition, List<TaskFile> files, TaskDay day, DateTime now, PosDeviceContext actor)
    {
        var offline = request.AgoSeconds > OfflineSeconds;
        // ساعة الجهاز تُقبل بحدود، ووقت الوصول يبقى مسجلاً بجانبها.
        var at = offline ? now.AddSeconds(-Math.Min(request.AgoSeconds, MaxOfflineHours * 3600)) : now;
        if (request.Action == "undo")
        {
            if (!CanUndo(item, actor.UserId, now)) throw new DailyTaskException($"التراجع متاح لمن نفّذ المهمة خلال {UndoMinutes} دقائق فقط.", StatusCodes.Status409Conflict);
            var again = item.ReviewNote is not null;
            return item with
            {
                Status = item.Values is null && !again ? Pending : Draft, FinishedAt = null, DoneById = null, DoneByName = null, Late = false, Issue = false, Reason = null, SentAt = null, Review = again ? Returned : null,
            };
        }

        if (item.Status == Cancelled) throw new DailyTaskException("أُلغيت هذه المهمة من الإدارة.", StatusCodes.Status409Conflict);
        if (item.Status == Exempt) throw new DailyTaskException("أعفاك المسؤول من هذه المهمة.", StatusCodes.Status409Conflict);
        if (item.Status == Done) throw new DailyTaskException(item.DoneById == actor.UserId ? "سلّمت هذه المهمة من قبل." : $"نفّذها {item.DoneByName}.", StatusCodes.Status409Conflict);
        if (Locked(item, day, now)) throw new DailyTaskException("انتهى وقت هذه المهمة ولا يمكن تسليمها.", StatusCodes.Status409Conflict);
        if (item.OpensAt > at) throw new DailyTaskException("لم يحن وقت هذه المهمة بعد.", StatusCodes.Status409Conflict);
        var line = definition.Tasks!.First(task => task.Key == item.TaskKey);
        var fields = line.Fields ?? [];
        var (values, issue) = DailyTaskAnswers.Check(fields, request.Values, finished: request.Action == "done", files.Select(file => (file.Field, file.Id)).ToHashSet());
        var used = values.Where(entry => fields.Any(field => field.IsFile && field.Key == entry.Key)).SelectMany(entry => entry.Value.List!).ToHashSet();
        issue |= files.Any(file => file.Repeated && used.Contains(file.Id.ToString()));
        var saved = values.Count == 0 ? null : JsonSerializer.Serialize(values, TaskDefinition.Json);
        if (request.Action == "draft")
        {
            // «تعذر» محفوظ لا تمحوه مسودة.
            if (item.Status == Unable) throw new DailyTaskException("سجّلت أنها تعذرت. سلّمها «تم التنفيذ» إن أنجزتها.", StatusCodes.Status409Conflict);
            return item with { Status = saved is null && item.Review != Returned ? Pending : Draft, Values = saved };
        }

        var reason = TaskDefinition.Text(request.Reason, 500);
        if (request.Action == "unable" && reason is null) throw new DailyTaskException("اكتب سبب تعذر التنفيذ باختصار.");
        var late = at > (item.DueAt ?? day.Ends).AddMinutes(item.Grace);
        var review = request.Action == "done" && (item.Review == Returned || line.Review switch
        {
            "all" => true,
            "issue" => issue || late,
            "sample" => issue || late || Random.Shared.Next(100) < line.Sample,
            _ => false,
        });
        return item with
        {
            Status = request.Action == "done" ? Done : Unable, FinishedAt = at, SentAt = offline ? now : null, Review = review ? Waiting : null, DoneById = actor.UserId, DoneByName = actor.DisplayName,
            Late = late, Issue = issue, Reason = request.Action == "done" ? null : reason, Values = saved,
        };
    }

    private static string Snapshot(TaskItem item) =>
        JsonSerializer.Serialize(new { status = item.Status, reason = item.Reason, review = item.Review, sentAt = item.SentAt, late = item.Late, issue = item.Issue, values = ValuesOf(item) }, TaskDefinition.Json);

    private static DailyTaskException NotFound() => new("المهمة غير موجودة.", StatusCodes.Status404NotFound);

    private static async Task<TaskItem?> OneAsync(SqlConnection connection, SqlTransaction? transaction, PosDeviceContext actor, Guid id, CancellationToken cancellationToken) =>
        (await ItemsAsync(connection, transaction, "item.ItemID = @id AND item.BusinessID = @business", cancellationToken, ("@id", id), ("@business", actor.BusinessId))).FirstOrDefault();

    private static async Task<bool> SeenAsync(SqlConnection connection, SqlTransaction transaction, Guid key, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "SELECT COUNT(*) FROM dbo.DailyTaskEvents WHERE RequestKey = @key;", ("@key", key));
        return (int)(await command.ExecuteScalarAsync(cancellationToken))! > 0;
    }

    private async Task<SqlConnection> OpenDatabaseAsync(CancellationToken cancellationToken)
    {
        var settings = CentralFollowerRoute.Current?.Central ?? await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        if (settings is not null && CentralReachability.IsOffline) throw new DailyTaskException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        var connection = new SqlConnection(settings is null
            ? connections.CreateBranchConnectionString()
            : new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName)) { ConnectTimeout = CentralReachability.ConnectTimeout(6) }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var ready = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.DailyTaskShifts', N'U') IS NULL THEN 0 ELSE 1 END;", connection);
            if ((int)(await ready.ExecuteScalarAsync(cancellationToken))! == 1) return connection;
        }
        catch (Exception exception)
        {
            await connection.DisposeAsync();
            if (exception is not (SqlException or InvalidOperationException or TimeoutException)) throw;
            logger.LogInformation(exception, "The daily tasks database was not reachable.");
            throw new DailyTaskException(settings is null ? "تعذر الاتصال بقاعدة البيانات." : CentralRequired, StatusCodes.Status503ServiceUnavailable);
        }

        await connection.DisposeAsync();
        throw new DailyTaskException("قاعدة البيانات لم تُحدَّث بعد لسجل المهمات.", StatusCodes.Status503ServiceUnavailable);
    }
}
