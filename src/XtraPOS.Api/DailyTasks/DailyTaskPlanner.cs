using System.Globalization;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.DailyTasks;

/// <summary>الموظف كما يراه الجدول في يوم واحد.</summary>
/// <param name="Home">الفرع الذي سجّل فيه حضوره اليوم، أو آخر فرع عمل فيه.</param>
/// <param name="Start">حضوره الفعلي، وإلا بداية دوامه في الجدول. null: لا يُعرف بعد.</param>
/// <param name="Shift">morning أو evening أو null إن لم تُعرف ورديته بعد.</param>
/// <param name="Excluded">استثناه المدير من السجل كله: لا يصله إلا ما كُلّف به باسمه (طارئة أو منقولة).</param>
public sealed record TaskStaff(
    Guid Id, string Name, bool Manager, IReadOnlySet<Guid> Branches, Guid? Home, IReadOnlySet<Guid> Roles, IReadOnlySet<Guid> Groups,
    DateTime? Start = null, DateTime? End = null, string? Shift = null, bool Off = false, bool Excluded = false);

/// <param name="Start">بداية دوام الفرع ونهايته حسب «إعدادات الدوام» إن وُجد جدول.</param>
public sealed record TaskBranch(Guid Id, string Name, DateTime? Start = null, DateTime? End = null);

public sealed record TaskTemplate(Guid Id, string Name, Guid VersionId, TaskDefinition Definition, bool Urgent = false);

/// <param name="NewDay">ساعة بداية يوم العمل: ما قبلها من فجر اليوم التالي تابع لهذا اليوم.</param>
public sealed record TaskDay(DateOnly Date, int NewDay, TimeSpan EveningStart, TimeZoneInfo Zone)
{
    public DateTime Ends => At(Date.AddDays(1), new TimeOnly(NewDay, 0));

    /// <summary>ساعة محلية في يوم العمل هذا. الواحدة فجراً هي نهاية الليلة، لا بداية النهار.</summary>
    public DateTime Clock(TimeOnly time) => At(time.Hour < NewDay ? Date.AddDays(1) : Date, time);

    private DateTime At(DateOnly date, TimeOnly time) => AttendanceRules.ToUtc(date, time.ToString("HH:mm", CultureInfo.InvariantCulture), Zone)!.Value;

    public static DateOnly Of(DateTime now, int newDay, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(now, DateTimeKind.Utc), zone).AddHours(-newDay));
}

public sealed record PlannedTask(
    TaskTemplate Template, TaskLine Line, int Slot, Guid OwnerId, Guid? EmployeeId, string? EmployeeName, Guid BranchId, string BranchName, int Order, DateTime? OpensAt, DateTime? DueAt)
{
    public (Guid, Guid, int, Guid) Key => (Template.Id, Line.Key, Slot, OwnerId);
}

/// <param name="Hidden">مهمة لم تُنشأ لأن نموذجاً أخص فيه المهمة نفسها للموظف نفسه.</param>
/// <param name="Repeated">المهمة نفسها لموظف واحد من نموذجين بالدرجة نفسها: غالباً تكرار غير مقصود.</param>
public sealed record TaskPlan(List<PlannedTask> Tasks, List<(PlannedTask Hidden, PlannedTask Winner)> Overridden, List<(PlannedTask First, PlannedTask Second)> Repeated);

/// <summary>مهام يوم واحد من النماذج السارية فيه، بلا قاعدة بيانات: المدخلات نفسها تعطي المهام نفسها دائماً.</summary>
public static class DailyTaskPlanner
{
    public static bool FallsOn(TaskRepeat repeat, DateOnly date) => repeat.Kind switch
    {
        "week" => repeat.Days!.Contains((int)date.DayOfWeek),
        "days" => date >= repeat.From && (date.DayNumber - repeat.From!.Value.DayNumber) % repeat.Every!.Value == 0,
        // الأسبوع يبدأ السبت كما في التقارير.
        "weeks" => date >= repeat.From && repeat.Days!.Contains((int)date.DayOfWeek) && (WeekOf(date) - WeekOf(repeat.From!.Value)) % repeat.Every!.Value == 0,
        "date" => date == repeat.From,
        _ => true,
    };

    private static int WeekOf(DateOnly date) => (date.DayNumber - ((int)date.DayOfWeek + 1) % 7) / 7;

    /// <summary>هل يشمله النموذج، دون النظر إلى الفرع. المدير لا تصله المهام العامة، بل ما خُصص باسمه أو دوره أو مجموعته.</summary>
    private static bool Includes(TaskAudience audience, TaskStaff person) =>
        (audience.Named
            ? audience.Employees!.Contains(person.Id) || audience.Roles!.Any(person.Roles.Contains) || audience.Groups!.Any(person.Groups.Contains)
            : !person.Manager)
        && (audience.Shift is null or "all" || audience.Shift == person.Shift);

    /// <summary>هل يرى هذا الموظف المهمة الجماعية لهذا الفرع وينفذها.</summary>
    public static bool Shares(TaskAudience audience, TaskStaff person, Guid branch) =>
        !person.Excluded && person.Branches.Contains(branch) && Includes(audience with { Shift = "all" }, person) && (audience.Shift is null or "all" || person.Shift is null || person.Shift == audience.Shift);

    /// <summary>هل يشمله النموذج في أحد فروعه، بغض النظر عن الاستثناء والوردية والإجازة.</summary>
    public static bool Covers(TaskAudience audience, TaskStaff person) =>
        Includes(audience with { Shift = "all" }, person) && (audience.Branches is not { Count: > 0 } || (person.Home is Guid home && !audience.Shared ? audience.Branches.Contains(home) : audience.Branches.Any(person.Branches.Contains)));

    /// <summary>موضع المهمة في نموذجها كما رتبه المدير. ما لم يعد في النموذج يأتي آخراً.</summary>
    public static int Position(TaskDefinition definition, Guid key)
    {
        var index = definition.Tasks?.FindIndex(line => line.Key == key) ?? -1;
        return index < 0 ? int.MaxValue : index;
    }

    public static TaskPlan Plan(TaskDay day, IReadOnlyList<TaskTemplate> templates, IReadOnlyList<TaskStaff> staff, IReadOnlyList<TaskBranch> branches, IReadOnlyDictionary<Guid, Guid>? substitutes = null)
    {
        var plan = new List<PlannedTask>();
        foreach (var template in templates)
        {
            var audience = template.Definition.Audience!;
            var places = branches.Where(branch => audience.Branches is not { Count: > 0 } || audience.Branches.Contains(branch.Id)).ToList();
            var sections = template.Definition.Sections!.Select(section => section.Key).ToList();
            var lines = template.Definition.Tasks!
                .Where(line => !line.Hidden && FallsOn(line.Repeat!, day.Date))
                .Select(line => (Line: line, Order: (sections.IndexOf(line.Section) + 1) * 1000 + template.Definition.Tasks!.IndexOf(line)))
                .ToList();
            if (lines.Count == 0) continue;
            if (audience.Shared)
            {
                foreach (var place in places)
                {
                    var (start, end) = ShiftSpan(day, audience.Shift, place.Start, place.End);
                    plan.AddRange(lines.SelectMany(line => Expand(day, template, line.Line, line.Order, place, null, start, end)));
                }

                continue;
            }

            foreach (var owner in staff)
            {
                if (owner.Excluded && !template.Urgent) continue;
                var person = owner;
                if (owner.Off && !template.Urgent)
                {
                    // إجازة: ينوب عنه بديله إن كان على رأس عمله. ومن له النموذج نفسه أصلاً ينفذ مهامه مرة واحدة.
                    if (substitutes is null || !substitutes.TryGetValue(owner.Id, out var id) || staff.FirstOrDefault(entry => entry.Id == id && entry is { Off: false, Excluded: false }) is not { } substitute || Includes(audience, substitute)) continue;
                    person = substitute;
                }

                if (!Includes(audience, owner with { Shift = person.Shift })) continue;
                // فرعه اليوم إن شمله النموذج. ومن لم يُعرف فرعه بعد يأخذ أول فرع مصرح له في النموذج.
                var place = owner.Home is Guid home ? places.FirstOrDefault(branch => branch.Id == home) : places.FirstOrDefault(branch => owner.Branches.Contains(branch.Id));
                if (place is null) continue;
                plan.AddRange(lines.SelectMany(line => Expand(day, template, line.Line, line.Order, place, person, person.Start, person.End, owner.Id)));
            }
        }

        return Resolve(plan);
    }

    /// <summary>الجماعية لوردية واحدة: الصباحية حتى بداية المساء، والمسائية بعدها.</summary>
    private static (DateTime? Start, DateTime? End) ShiftSpan(TaskDay day, string? shift, DateTime? start, DateTime? end)
    {
        var evening = day.Clock(TimeOnly.FromTimeSpan(day.EveningStart));
        return shift switch { "morning" => (start, evening), "evening" => (evening, end), _ => (start, end) };
    }

    private static IEnumerable<PlannedTask> Expand(TaskDay day, TaskTemplate template, TaskLine line, int order, TaskBranch branch, TaskStaff? person, DateTime? start, DateTime? end, Guid? owner = null)
    {
        PlannedTask Make(int slot, DateTime? opens, DateTime? due) => new(template, line, slot, owner ?? branch.Id, person?.Id, person?.Name, branch.Id, branch.Name, order, opens, due);
        var timing = line.Timing!;
        switch (timing.Kind)
        {
            case "times":
                foreach (var time in timing.Times!.Select(time => TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture)))
                {
                    var due = day.Clock(time);
                    yield return Make(time.Hour * 60 + time.Minute, timing.Minutes is int early ? due.AddMinutes(-early) : null, due);
                }

                break;
            case "start": yield return Make(0, null, start?.AddMinutes(timing.Minutes ?? 0)); break;
            case "end": yield return Make(0, end?.AddMinutes(-(timing.Minutes ?? 0)), end ?? day.Ends); break;
            default: yield return Make(0, null, end ?? day.Ends); break;
        }
    }

    /// <summary>المهمة نفسها (بالاسم) للموظف نفسه من نموذجين: يبقى الأخص. بالدرجة نفسها تبقى الاثنتان ويُنبَّه المدير.</summary>
    private static TaskPlan Resolve(List<PlannedTask> plan)
    {
        var overridden = new List<(PlannedTask, PlannedTask)>();
        var repeated = new List<(PlannedTask, PlannedTask)>();
        var dropped = new HashSet<PlannedTask>(ReferenceEqualityComparer.Instance);
        // الطارئة طلبها المشرف بنفسه: لا تلغي مهمة من نموذج ولا يلغيها نموذج.
        foreach (var group in plan.Where(task => task.EmployeeId is not null && !task.Template.Urgent).GroupBy(task => (task.OwnerId, ArabicSearchNormalizer.NormalizeStrict(task.Line.Title))))
        {
            var best = group.OrderByDescending(task => task.Template.Definition.Audience!.Rank).First();
            foreach (var task in group.DistinctBy(task => (task.Template.Id, task.Line.Key)).Where(task => task.Template.Id != best.Template.Id))
            {
                (task.Template.Definition.Audience!.Rank < best.Template.Definition.Audience!.Rank ? overridden : repeated).Add((task, best));
            }

            foreach (var task in group.Where(task => task.Template.Definition.Audience!.Rank < best.Template.Definition.Audience!.Rank)) dropped.Add(task);
        }

        return new(plan.Where(task => !dropped.Contains(task)).ToList(), overridden, repeated);
    }
}
