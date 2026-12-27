using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;
using static XtraPOS.Api.DailyTasks.DailyTaskStore;

namespace XtraPOS.Api.DailyTasks;

/// <summary>«تقارير المهمات» للمدير (كل الفروع) والمشرف (فروعه): الأعداد والمؤشرات الثلاثة لمدة، حسب الموظف والمهمة واليوم، وتفاصيل للتصدير.</summary>
public sealed partial class DailyTaskService
{
    public const int ReportDays = 92;

    public async Task<object> ReportAsync(PosDeviceContext actor, bool all, DateOnly? from, DateOnly? to, Guid? branch, Guid? employee, int? priority, Guid? template, bool detail, CancellationToken cancellationToken)
    {
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var settings = await SettingsAsync(connection, actor.BusinessId, cancellationToken);
        var now = await NowAsync(connection, null, cancellationToken);
        var context = await ContextAsync(connection, actor.BusinessId, now, null, cancellationToken);
        var today = context.Day.Date;
        var last = to ?? today;
        var first = from ?? last.AddDays(-6);
        if (last > today) last = today;
        if (first > last) throw new DailyTaskException("تاريخ البداية بعد تاريخ النهاية.");
        if (last.DayNumber - first.DayNumber >= ReportDays) throw new DailyTaskException($"مدة التقرير {ReportDays} يوماً على الأكثر.");
        if (last == today && settings.Enabled) await SyncAsync(connection, actor.BusinessId, context, settings, now, cancellationToken);

        (string, object?)[] values = [.. Scope(actor, all), ("@from", first), ("@to", last)];
        var items = await ItemsAsync(connection, null, $"item.BusinessID = @business AND item.WorkDate BETWEEN @from AND @to AND item.Status <> N'Void' AND {string.Format(Mine, "item")}", cancellationToken, values);
        var punched = (await ListAsync(Command(connection, null, "SELECT DISTINCT WorkDate, EmployeeID FROM dbo.StaffAttendance WHERE BusinessID = @business AND WorkDate BETWEEN @from AND @to AND Voided = 0;", ("@business", actor.BusinessId), ("@from", first), ("@to", last)),
            reader => (DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetGuid(1)), cancellationToken)).ToHashSet();
        var names = (await ListAsync(Command(connection, null, "SELECT TemplateID, TemplateName FROM dbo.DailyTaskTemplates WHERE BusinessID = @business AND Urgent = 0;", ("@business", actor.BusinessId)),
            reader => (Id: reader.GetGuid(0), Name: reader.GetString(1)), cancellationToken)).ToDictionary(entry => entry.Id, entry => entry.Name);
        var branches = await BranchesAsync(connection, null, actor, all, cancellationToken);

        // كما في «متابعة المهمات»: من لم يداوم ولم يعمل شيئاً في يومه لا تُحسب مهامه عليه.
        var active = items.Where(item => item.Status != Pending && item.EmployeeId is not null).Select(item => (item.WorkDate, item.EmployeeId!.Value)).ToHashSet();
        bool Away(TaskItem item) => context.Attendance && item.EmployeeId is Guid id && !punched.Contains((item.WorkDate, id)) && !active.Contains((item.WorkDate, id));
        var scoped = items.Where(item => (branch is null || item.BranchId == branch) && (employee is null || item.EmployeeId == employee) && (priority is null || item.Priority == priority) && (template is null || item.TemplateId == template)).ToList();
        var counted = scoped.Where(item => !Away(item)).ToList();
        DailyTaskReport.Row Row(TaskItem item) => new(
            item.WorkDate, item.EmployeeId?.ToString() ?? $"branch:{item.BranchId}", item.EmployeeName ?? "مهام جماعية", item.BranchName, item.Title, item.Priority, item.Weight, item.Status, item.Review,
            IsLate(item, context.Day with { Date = item.WorkDate }, now), item.Issue);
        var rows = counted.Select(Row).ToList();
        return new
        {
            enabled = settings.Enabled, from = first, to = last, today, timeZone = Zone.Id, maxDays = ReportDays, attendance = context.Attendance,
            branches = branches.Select(entry => new { id = entry.Id, name = entry.Name }),
            // من له مهام في المدة، حتى من ترك العمل بعدها.
            staff = items.Where(item => item.EmployeeId is not null).GroupBy(item => item.EmployeeId!.Value).Select(group => new { id = group.Key, name = group.Last().EmployeeName }).OrderBy(person => person.name, StringComparer.Ordinal),
            templates = items.Select(item => item.TemplateId).Distinct().Where(names.ContainsKey).Select(id => new { id, name = names[id] }).OrderBy(entry => entry.name, StringComparer.Ordinal),
            totals = DailyTaskReport.Of(rows),
            // مهام الغائبين: خارج كل الأرقام، ويُذكر عددها.
            away = scoped.Count - counted.Count,
            people = DailyTaskReport.By(rows, row => (row.Key, row.Name, row.Branch)),
            tasks = DailyTaskReport.By(rows, row => (row.Title, row.Title, null)),
            days = DailyTaskReport.By(rows, row => (row.Day.ToString("yyyy-MM-dd"), row.Day.ToString("yyyy-MM-dd"), null)).OrderBy(entry => entry.Key, StringComparer.Ordinal),
            rows = !detail ? null : scoped.OrderBy(item => item.WorkDate).ThenBy(item => item.BranchName, StringComparer.Ordinal).ThenBy(item => item.EmployeeName, StringComparer.Ordinal).Select(item => new
            {
                day = item.WorkDate, branch = item.BranchName, employee = item.EmployeeName, title = item.Title, template = names.GetValueOrDefault(item.TemplateId), priority = item.Priority, weight = item.Weight,
                status = item.Status, review = item.Review, late = IsLate(item, context.Day with { Date = item.WorkDate }, now), issue = item.Issue, away = Away(item),
                dueAt = item.DueAt, finishedAt = item.FinishedAt, doneBy = item.DoneByName, reason = item.Reason, reviewedBy = item.ReviewedByName, reviewNote = item.ReviewNote,
            }),
        };
    }
}
