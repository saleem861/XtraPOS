using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;
using static XtraPOS.Api.DailyTasks.DailyTaskStore;

namespace XtraPOS.Api.DailyTasks;

/// <summary>ما يخص وردية الموظف كاملة: تنبيهات المسؤول، ومهام الغائب، وملخص الوردية واعتماده.</summary>
public sealed partial class DailyTaskService
{
    private const string Answered = "Answered";

    /// <param name="ToId">null: إعفاء الغائب من مهام اليوم بدل نقلها.</param>
    public sealed record AbsentRequest(Guid Key, Guid FromId, Guid? ToId = null, string? Note = null);

    /// <param name="Version">0: لم يُتخذ قرار من قبل.</param>
    public sealed record ShiftRequest(Guid Key, Guid EmployeeId, DateOnly Day, string? Action, int Version, string? Note = null);

    public sealed record AnswerRequest(Guid Key, DateOnly Day);

    private sealed record ShiftReview(DateOnly Day, Guid EmployeeId, string State, string? Summary, string? Note, string By, DateTime At, int Version);

    /// <summary>ما يحتاج المسؤول الآن: للتنبيه داخل البرنامج، بلا تحميل اليوم كله.</summary>
    public async Task<object> AlertsAsync(PosDeviceContext actor, bool all, CancellationToken cancellationToken)
    {
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var settings = await SettingsAsync(connection, actor.BusinessId, cancellationToken);
        if (!settings.Enabled) return new { enabled = false };
        var now = await NowAsync(connection, null, cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken);
        await SyncAsync(connection, actor.BusinessId, context, settings, now, cancellationToken);
        var items = await ItemsAsync(connection, null,
            $"item.BusinessID = @business AND item.WorkDate BETWEEN DATEADD(DAY, -7, @day) AND @day AND (item.WorkDate = @day OR item.Review = N'Waiting') AND item.Status <> N'Void' AND {string.Format(Mine, "item")}",
            cancellationToken, [.. Scope(actor, all), ("@day", context.Day.Date)]);
        var today = items.Where(item => item.WorkDate == context.Day.Date && item.Status is Pending or Draft).ToList();
        var staff = context.Staff.ToDictionary(person => person.Id);
        // الغائب له تنبيهه، فلا تُكرر مهامه بين المتأخرات.
        var active = items.Where(item => item.WorkDate == context.Day.Date && item.DoneById is not null).Select(item => item.DoneById!.Value).ToHashSet();
        bool Away(TaskItem item) => context.Attendance && item.EmployeeId is Guid id && !context.Present.Contains(id) && !active.Contains(id);
        var late = today.Where(item => settings.Escalate > 0 && !Away(item)
            && now > (item.DueAt ?? context.Day.Ends).AddMinutes(item.Grace + (item.Priority == 1 ? 0 : settings.Escalate)));
        return new
        {
            enabled = true, again = settings.Again,
            // قرار المشرف لا يكون في عمله هو.
            waiting = items.Count(item => item.Review == Waiting && (all || item.DoneById != actor.UserId)),
            late = late.Select(item => new { id = item.Id, title = item.Title, name = item.EmployeeName ?? item.BranchName }),
            absent = today.Where(item => Away(item) && staff.TryGetValue(item.EmployeeId!.Value, out var person) && person.Start is DateTime start && now > start.AddMinutes(30))
                .Select(item => item.EmployeeName).Distinct(),
        };
    }

    /// <summary>كل ما لم ينفذه الغائب اليوم ينتقل لبديل أو يُعفى منه، بقرار واحد وسبب واحد. كل مهمة لها حدثها في السجل.</summary>
    public async Task<object> AbsentAsync(PosDeviceContext actor, bool all, AbsentRequest request, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty) throw new DailyTaskException("طلب القرار غير مكتمل.");
        if (!all && request.FromId == actor.UserId) throw new DailyTaskException("هذه مهامك أنت، فالقرار فيها للمدير.", StatusCodes.Status403Forbidden);
        var note = TaskDefinition.Text(request.Note, 500) ?? "غائب اليوم";
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, await NowAsync(connection, null, cancellationToken), null, cancellationToken);
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            if (!await SeenAsync(connection, transaction, request.Key, cancellationToken))
            {
                (Guid Id, string Name)? to = request.ToId is null ? null : await AssigneeAsync(connection, transaction, actor, all, request.ToId, cancellationToken);
                if (to?.Id == request.FromId) throw new DailyTaskException("اختر موظفاً آخر.");
                var items = await ItemsAsync(connection, transaction, $"item.BusinessID = @business AND item.WorkDate = @day AND item.EmployeeID = @from AND item.Status IN (N'Pending', N'Draft') AND {string.Format(Mine, "item")}",
                    cancellationToken, [.. Scope(actor, all), ("@day", context.Day.Date), ("@from", request.FromId)]);
                if (items.Count == 0) throw new DailyTaskException("لا مهام متبقية لهذا الموظف اليوم.", StatusCodes.Status409Conflict);
                Guid? key = request.Key;
                foreach (var item in items)
                {
                    var next = to is var (id, name)
                        ? item with { EmployeeId = id, EmployeeName = name, Held = true }
                        : item with { Status = Exempt, Reason = note, Review = null };
                    if (await SaveItemAsync(connection, transaction, next, item.RecordVersion, cancellationToken) == 0) throw new DailyTaskException("تغيّرت إحدى المهام الآن. أعد المحاولة.", StatusCodes.Status409Conflict);
                    await EventAsync(connection, transaction, actor.BusinessId, item.Id, item.TemplateId, to is null ? "Exempt" : "Reassign", actor.UserId, actor.DisplayName, Snapshot(item),
                        JsonSerializer.Serialize(new { status = next.Status, employee = next.EmployeeId, reason = to is null ? note : $"من {item.EmployeeName} إلى {next.EmployeeName}: {note}" }, TaskDefinition.Json), key, cancellationToken);
                    key = null;
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return await DayAsync(actor, all, null, cancellationToken);
    }

    /// <summary>اعتماد ملخص الوردية، أو طلب تصحيح يصل الموظف مع سببه.</summary>
    public async Task<object> ReviewShiftAsync(PosDeviceContext actor, bool all, ShiftRequest request, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty || request.Action is not ("approve" or "return")) throw new DailyTaskException("طلب القرار غير مكتمل.");
        var approve = request.Action == "approve";
        var note = TaskDefinition.Text(request.Note, 500);
        if (!approve && note is null) throw new DailyTaskException("اكتب المطلوب تصحيحه باختصار.");
        if (!all && request.EmployeeId == actor.UserId) throw new DailyTaskException("هذه ورديتك أنت، فالقرار فيها للمدير.", StatusCodes.Status403Forbidden);
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var now = await NowAsync(connection, null, cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, now, request.Day, cancellationToken);
        if (context.Attendance && now < context.Day.Ends && context.Present.Contains(request.EmployeeId) && !context.Left.ContainsKey(request.EmployeeId)) throw new DailyTaskException("ما زال على رأس عمله. يُراجع الملخص بعد خروجه.", StatusCodes.Status409Conflict);
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            if (!await SeenAsync(connection, transaction, request.Key, cancellationToken))
            {
                // المشرف يرى ملخص من له مهام في فروعه فقط.
                var items = await ItemsAsync(connection, transaction, $"item.BusinessID = @business AND item.WorkDate = @day AND item.Status <> N'Void' AND {Theirs}", cancellationToken, ("@business", actor.BusinessId), ("@day", request.Day), ("@employee", request.EmployeeId));
                var branches = (await BranchesAsync(connection, transaction, actor, all, cancellationToken)).Select(branch => branch.Id).ToHashSet();
                if (!items.Any(item => branches.Contains(item.BranchId))) throw NotFound();
                var saved = await RunAsync(Command(connection, transaction,
                    """
                    IF @version = 0
                        INSERT INTO dbo.DailyTaskShifts (BusinessID, WorkDate, EmployeeID, State, Summary, Note, ReviewedByID, ReviewedByName, ReviewedAt)
                        SELECT @business, @day, @employee, @state, @summary, @note, @actor, @actorName, @now
                        WHERE NOT EXISTS (SELECT 1 FROM dbo.DailyTaskShifts WITH (UPDLOCK, HOLDLOCK) WHERE BusinessID = @business AND WorkDate = @day AND EmployeeID = @employee);
                    ELSE
                        UPDATE dbo.DailyTaskShifts SET State = @state, Summary = @summary, Note = @note, ReviewedByID = @actor, ReviewedByName = @actorName, ReviewedAt = @now, RecordVersion = RecordVersion + 1
                        WHERE BusinessID = @business AND WorkDate = @day AND EmployeeID = @employee AND RecordVersion = @version;
                    """, ("@business", actor.BusinessId), ("@day", request.Day), ("@employee", request.EmployeeId), ("@state", approve ? Approved : Returned), ("@version", request.Version),
                    ("@actor", actor.UserId), ("@actorName", actor.DisplayName), ("@now", now), ("@summary", SummaryOf(items)))
                    .With("@note", System.Data.SqlDbType.NVarChar, note), cancellationToken);
                if (saved <= 0) throw new DailyTaskException("سبقك مسؤول آخر إلى هذا الملخص. راجع حالته الآن.", StatusCodes.Status409Conflict);
                await EventAsync(connection, transaction, actor.BusinessId, null, null, approve ? "ShiftApprove" : "ShiftReturn", actor.UserId, actor.DisplayName, null,
                    JsonSerializer.Serialize(new { employee = request.EmployeeId, day = request.Day, summary = SummaryOf(items), reason = note }, TaskDefinition.Json), request.Key, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return await DayAsync(actor, all, request.Day, cancellationToken);
    }

    /// <summary>«أنهيت التصحيح» من الموظف.</summary>
    public async Task<object> AnswerShiftAsync(PosDeviceContext actor, AnswerRequest request, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty) throw new DailyTaskException("الطلب غير مكتمل.");
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            if (!await SeenAsync(connection, transaction, request.Key, cancellationToken))
            {
                var saved = await RunAsync(Command(connection, transaction,
                    "UPDATE dbo.DailyTaskShifts SET State = N'Answered', RecordVersion = RecordVersion + 1 WHERE BusinessID = @business AND WorkDate = @day AND EmployeeID = @me AND State = N'Returned';",
                    ("@business", actor.BusinessId), ("@day", request.Day), ("@me", actor.UserId)), cancellationToken);
                if (saved == 0) throw new DailyTaskException("لا يوجد طلب تصحيح مفتوح لهذه الوردية.", StatusCodes.Status409Conflict);
                await EventAsync(connection, transaction, actor.BusinessId, null, null, "ShiftAnswer", actor.UserId, actor.DisplayName, null,
                    JsonSerializer.Serialize(new { employee = actor.UserId, day = request.Day }, TaskDefinition.Json), request.Key, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return await ReadMineAsync(connection, actor, await SettingsAsync(connection, actor.BusinessId, cancellationToken), null, cancellationToken);
    }

    /// <summary>مهام الموظف، وما نفّذه من المهام الجماعية.</summary>
    private const string Theirs = "(item.EmployeeID = @employee OR (item.EmployeeID IS NULL AND item.DoneByID = @employee))";

    private static bool Belongs(TaskItem item, Guid employee) => item.EmployeeId == employee || (item.EmployeeId is null && item.DoneById == employee);

    /// <summary>الأرقام التي اعتمدها المسؤول، بترتيب ثابت لتُقارن لاحقاً.</summary>
    private static string SummaryOf(IEnumerable<TaskItem> items)
    {
        var list = items.ToList();
        return JsonSerializer.Serialize(new
        {
            total = list.Count(item => item.Status != Exempt), done = list.Count(item => item.Status == Done), late = list.Count(item => item.Status == Done && item.Late), unable = list.Count(item => item.Status == Unable),
            issues = list.Count(item => item.Issue || item.Review == Rejected), exempt = list.Count(item => item.Status == Exempt),
        }, TaskDefinition.Json);
    }

    private static Task<List<ShiftReview>> ShiftsAsync(SqlConnection connection, Guid business, string where, CancellationToken cancellationToken, params (string, object?)[] values) =>
        ListAsync(Command(connection, null, $"SELECT WorkDate, EmployeeID, State, Summary, Note, ReviewedByName, ReviewedAt, RecordVersion FROM dbo.DailyTaskShifts WHERE BusinessID = @business AND {where} ORDER BY WorkDate DESC;", [("@business", business), .. values]),
            reader => new ShiftReview(DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetGuid(1), reader.GetString(2), Text(reader, 3), Text(reader, 4), reader.GetString(5), Utc(reader, 6), reader.GetInt32(7)), cancellationToken);
}
