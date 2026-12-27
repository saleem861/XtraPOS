using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;
using static XtraPOS.Api.DailyTasks.DailyTaskStore;

namespace XtraPOS.Api.DailyTasks;

/// <summary>قرارات المسؤول على مهمة: اعتماد وإعادة ورفض وإعفاء وتأجيل وإعادة إسناد، والمهمة الطارئة. كل قرار حدث في السجل بسببه.</summary>
public sealed partial class DailyTaskService
{
    /// <param name="Action">approve، return، reject، exempt، unexempt، postpone، reassign.</param>
    /// <param name="Time">HH:mm للتأجيل، واختياري عند الإعادة للتصحيح.</param>
    public sealed record ManageRequest(string? Action, Guid Key, int Version, string? Note = null, Guid? EmployeeId = null, string? Time = null);

    /// <param name="Key">معرّف الطلب، وهو معرّف المهمة الطارئة: الإرسال مرتين لا ينشئها مرتين.</param>
    /// <param name="EmployeeId">null: مهمة جماعية للفرع.</param>
    public sealed record UrgentRequest(Guid Key, string? Title, string? Details = null, Guid? EmployeeId = null, Guid? BranchId = null, string? Time = null, bool Photo = false, bool High = true);

    public async Task<object> ManageAsync(PosDeviceContext actor, bool all, Guid id, ManageRequest request, CancellationToken cancellationToken)
    {
        var name = request.Action switch
        {
            "approve" => "Approve", "return" => "Return", "reject" => "Reject", "exempt" => "Exempt", "unexempt" => "Unexempt", "postpone" => "Postpone", "reassign" => "Reassign",
            _ => throw new DailyTaskException("القرار غير صالح."),
        };
        if (request.Key == Guid.Empty) throw new DailyTaskException("طلب القرار غير مكتمل.");
        var note = TaskDefinition.Text(request.Note, 500);
        if (note is null && request.Action is not ("approve" or "unexempt")) throw new DailyTaskException("اكتب السبب باختصار.");

        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var now = await NowAsync(connection, null, cancellationToken);
        Guid? target = null;
        DateOnly day;
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            var item = (await ItemsAsync(connection, transaction, $"item.ItemID = @id AND item.BusinessID = @business AND {string.Format(Mine, "item")}", cancellationToken, [.. Scope(actor, all), ("@id", id)])).FirstOrDefault() ?? throw NotFound();
            day = item.WorkDate;
            if (!await SeenAsync(connection, transaction, request.Key, cancellationToken))
            {
                // فصل المهام: المشرف لا يقرر في عمله، والمدير يقرر في الجميع.
                if (!all && (item.EmployeeId == actor.UserId || item.DoneById == actor.UserId)) throw new DailyTaskException("هذه مهمتك أنت، فالقرار فيها للمدير.", StatusCodes.Status403Forbidden);
                var next = Rule(item, request, note, await DayOfAsync(connection, transaction, actor, item, now, cancellationToken), now);
                if (request.Action is "approve" or "return" or "reject") next = next with { ReviewedById = actor.UserId, ReviewedByName = actor.DisplayName, ReviewedAt = now };
                if (request.Action == "reassign")
                {
                    var person = await AssigneeAsync(connection, transaction, actor, all, request.EmployeeId, cancellationToken);
                    if (person.Id == item.EmployeeId) throw new DailyTaskException($"المهمة عند {person.Name} أصلاً.");
                    target = person.Id;
                    next = next with { EmployeeId = person.Id, EmployeeName = person.Name };
                }

                if (await SaveItemAsync(connection, transaction, next, request.Version, cancellationToken) == 0) throw new DailyTaskException("تغيّرت هذه المهمة من جهاز آخر. راجع حالتها الآن.", StatusCodes.Status409Conflict);
                // في السجل: السبب مع ما تغيّر، بجملة يقرؤها المدير.
                var text = request.Action switch
                {
                    "reassign" => $"من {item.EmployeeName ?? "الفرع"} إلى {next.EmployeeName}: {note}",
                    "postpone" => $"إلى {request.Time}: {note}",
                    _ => note,
                };
                await EventAsync(connection, transaction, actor.BusinessId, id, item.TemplateId, name, actor.UserId, actor.DisplayName, Snapshot(item),
                    JsonSerializer.Serialize(new { status = next.Status, review = next.Review, employee = target, due = next.DueAt, reason = text }, TaskDefinition.Json), request.Key, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return await DayAsync(actor, all, day, cancellationToken);
    }

    private static TaskItem Rule(TaskItem item, ManageRequest request, string? note, TaskDay day, DateTime now)
    {
        DailyTaskException Bad(string message) => new(message, StatusCodes.Status409Conflict);
        var open = item.Status is Pending or Draft;
        switch (request.Action)
        {
            case "approve":
                if (item is not { Status: Done, Review: Waiting }) throw Bad("هذه المهمة لا تنتظر الاعتماد.");
                return item with { Review = Approved, ReviewNote = note };
            case "reject":
                if (item.Status != Done || item.Review == Rejected) throw Bad("تُرفض المهمة المسلّمة فقط.");
                return item with { Review = Rejected, ReviewNote = note };
            case "return":
                if (item.Status is not (Done or Unable)) throw Bad("تُعاد للتصحيح المهمة المسلّمة فقط.");
                // بلا موعد: حتى نهاية يومها، أو يوم كامل من الآن إن انتهى يومها.
                var due = request.Time is null ? now < day.Ends ? day.Ends : now.AddDays(1) : At(request.Time, day, now);
                return item with
                {
                    Status = Draft, Review = Returned, ReviewNote = note, DueKind = request.Time is null ? "day" : "times", OpensAt = null, DueAt = due, Held = true,
                    FinishedAt = null, DoneById = null, DoneByName = null, Late = false, Issue = false, Reason = null, SentAt = null,
                };
            case "exempt":
                if (!open && item.Status != Unable) throw Bad("يُعفى مما لم يُنفذ فقط.");
                return item with { Status = Exempt, Reason = note, Review = null, FinishedAt = null, DoneById = null, DoneByName = null, SentAt = null };
            case "unexempt":
                if (item.Status != Exempt) throw Bad("هذه المهمة غير معفاة.");
                return item with { Status = item.Values is null ? Pending : Draft, Reason = null };
            case "postpone":
                if (!open) throw Bad("يؤجَّل ما لم يُنفذ فقط.");
                return item with { DueKind = "times", OpensAt = null, DueAt = At(request.Time, day, now), Held = true };
            default:
                if (!open) throw Bad("تُنقل المهمة التي لم تُنفذ فقط.");
                return item with { Held = true };
        }
    }

    private static DateTime At(string? time, TaskDay day, DateTime now)
    {
        if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock)) throw new DailyTaskException("حدد الساعة.");
        var at = day.Clock(clock);
        return at > now ? at : throw new DailyTaskException("هذا الوقت مضى. اختر وقتاً لاحقاً من اليوم نفسه.");
    }

    private static async Task<TaskDay> DayOfAsync(SqlConnection connection, SqlTransaction transaction, PosDeviceContext actor, TaskItem item, DateTime now, CancellationToken cancellationToken)
    {
        var general = (await LoadPolicyAsync(connection, transaction, actor.BusinessId, cancellationToken)).GeneralOn(Attendance.AttendanceRules.LocalDay(now, Zone));
        return new(item.WorkDate, general.Shifts.NewDay?.Hour ?? 0, default, Zone);
    }

    /// <summary>موظف فعال، وللمشرف: من أحد فروعه.</summary>
    private static async Task<(Guid Id, string Name)> AssigneeAsync(SqlConnection connection, SqlTransaction? transaction, PosDeviceContext actor, bool all, Guid? employee, CancellationToken cancellationToken)
    {
        if (employee is not Guid id) throw new DailyTaskException("اختر الموظف.");
        var found = await ListAsync(Command(connection, transaction,
            $"""
             SELECT staff.UserID, staff.DisplayName FROM dbo.Users AS staff
             WHERE staff.UserID = @employee AND staff.IsActive = 1 AND EXISTS (
                 SELECT 1 FROM dbo.UserBranchAccess AS theirs INNER JOIN dbo.Branches AS branch ON branch.BranchID = theirs.BranchID
                 WHERE theirs.UserID = staff.UserID AND theirs.IsActive = 1 AND branch.BusinessID = @business AND branch.IsActive = 1 AND {string.Format(Mine, "branch")});
             """, [.. Scope(actor, all), ("@employee", id)]), reader => (reader.GetGuid(0), reader.GetString(1)), cancellationToken);
        return found.Count > 0 ? found[0] : throw new DailyTaskException("هذا الموظف ليس من فروعك أو لم يعد فعالاً.");
    }

    /// <summary>بند فوري لليوم: نموذج ليوم واحد لا يظهر بين النماذج، فتسري عليه قواعد التنفيذ والمتابعة نفسها.</summary>
    public async Task<object> UrgentAsync(PosDeviceContext actor, bool all, UrgentRequest request, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty) throw new DailyTaskException("طلب المهمة غير مكتمل.");
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        if (!(await SettingsAsync(connection, actor.BusinessId, cancellationToken)).Enabled) throw new DailyTaskException("سجل المهمات غير مفعّل.", StatusCodes.Status409Conflict);
        var now = await NowAsync(connection, null, cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken);
        var branches = await BranchesAsync(connection, null, actor, all, cancellationToken);
        if (request.Time is not null) At(request.Time, context.Day, now);
        TaskAudience audience;
        if (request.EmployeeId is null)
        {
            if (branches.All(branch => branch.Id != request.BranchId)) throw new DailyTaskException("اختر الموظف أو الفرع.");
            audience = new("Shared", [request.BranchId!.Value]);
        }
        else
        {
            audience = new("Each", Employees: [(await AssigneeAsync(connection, null, actor, all, request.EmployeeId, cancellationToken)).Id]);
        }

        var definition = new TaskDefinition(audience, [],
        [
            new(Guid.NewGuid(), null, request.Title, request.Details, request.High ? 1 : 2, 1, false, new("daily"), request.Time is null ? new("day") : new("times", [request.Time]), 0,
                request.Photo ? [new("photo", "photo", "صورة النتيجة", true, Min: 1, Max: 5)] : []),
        ]).Clean();
        if (DailyTaskPlanner.Plan(context.Day, [new(request.Key, "", Guid.Empty, definition, true)], context.Staff, context.Branches).Tasks.Count == 0) throw new DailyTaskException("لا فرع مسجل لهذا الموظف، فلا يمكن تكليفه.");

        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            var added = await RunAsync(Command(connection, transaction,
                """
                INSERT INTO dbo.DailyTaskTemplates (TemplateID, BusinessID, TemplateName, LastVersion, CreatedByID, CreatedByName, Urgent)
                SELECT @id, @business, @title, 1, @actor, @actorName, 1 WHERE NOT EXISTS (SELECT 1 FROM dbo.DailyTaskTemplates WITH (UPDLOCK, HOLDLOCK) WHERE TemplateID = @id);
                """, ("@id", request.Key), ("@business", actor.BusinessId), ("@title", TaskDefinition.Text(definition.Tasks![0].Title, 120)), ("@actor", actor.UserId), ("@actorName", actor.DisplayName)), cancellationToken);
            if (added > 0)
            {
                await RunAsync(Command(connection, transaction,
                    "INSERT INTO dbo.DailyTaskVersions (VersionID, TemplateID, VersionNumber, EffectiveFrom, Definition, CreatedByID, CreatedByName) VALUES (NEWID(), @id, 1, @day, @definition, @actor, @actorName);",
                    ("@id", request.Key), ("@day", context.Day.Date), ("@definition", definition.ToJson()), ("@actor", actor.UserId), ("@actorName", actor.DisplayName)), cancellationToken);
                await EventAsync(connection, transaction, actor.BusinessId, null, request.Key, "Urgent", actor.UserId, actor.DisplayName, null, definition.ToJson(), null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return await DayAsync(actor, all, null, cancellationToken);
    }
}
