using XtraPOS.Api.CentralHost;
using XtraPOS.Api.DailyTasks;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class DailyTaskRulesTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Hebron");
    private static readonly Guid Shop1 = Guid.NewGuid(), Shop2 = Guid.NewGuid(), Cashiers = Guid.NewGuid();
    private static readonly DateOnly Saturday = new(2026, 12, 26);
    private static readonly TaskBranch[] Branches = [new(Shop1, "الأول"), new(Shop2, "الثاني")];

    private static TaskDay Day(DateOnly? date = null) => new(date ?? Saturday, 6, TimeSpan.FromHours(16), Zone);

    private static TaskStaff Person(string name, Guid home, bool manager = false, string? shift = null, DateTime? start = null, bool off = false) =>
        new(Guid.NewGuid(), name, manager, new HashSet<Guid> { home }, home, new HashSet<Guid> { Cashiers }, new HashSet<Guid>(), start, null, shift, off);

    private static TaskLine Line(string title, TaskTiming? timing = null, TaskRepeat? repeat = null, List<TaskField>? fields = null, bool hidden = false) =>
        new(Guid.NewGuid(), null, title, null, 2, 1, hidden, repeat ?? new("daily"), timing ?? new("day"), 0, fields);

    private static TaskTemplate Template(string name, TaskAudience audience, params TaskLine[] lines) => new(Guid.NewGuid(), name, Guid.NewGuid(), new TaskDefinition(audience, [], [.. lines]).Clean());

    [Fact]
    public void Repeats_fall_on_their_days()
    {
        Assert.True(DailyTaskPlanner.FallsOn(new("week", [1, 5]), new(2026, 12, 28)));
        Assert.False(DailyTaskPlanner.FallsOn(new("week", [1, 5]), Saturday));
        TaskRepeat third = new("days", null, 3, Saturday);
        Assert.Equal([true, false, false, true], Enumerable.Range(0, 4).Select(step => DailyTaskPlanner.FallsOn(third, Saturday.AddDays(step))));
        Assert.False(DailyTaskPlanner.FallsOn(third, Saturday.AddDays(-3)));
        // كل أسبوعين يوم الجمعة: الجمعة في أسبوع البداية (السبت أوله)، ثم بعد 14 يوماً.
        TaskRepeat fortnight = new("weeks", [5], 2, Saturday);
        Assert.Equal([true, false, true], new[] { 6, 13, 20 }.Select(step => DailyTaskPlanner.FallsOn(fortnight, Saturday.AddDays(step))));
        Assert.True(DailyTaskPlanner.FallsOn(new("date", null, null, Saturday), Saturday));
        Assert.False(DailyTaskPlanner.FallsOn(new("date", null, null, Saturday), Saturday.AddDays(1)));
    }

    [Fact]
    public void Each_time_of_a_repeated_task_is_its_own_task_and_the_hour_after_midnight_ends_the_night()
    {
        var plan = DailyTaskPlanner.Plan(Day(), [Template("فحص", new("Each"), Line("تفقد الزجاج", new("times", ["09:00", "17:30", "01:00"], 60)))], [Person("سامي", Shop1)], Branches);
        Assert.Equal(3, plan.Tasks.Select(task => task.Key).Distinct().Count());
        var due = plan.Tasks.ToDictionary(task => task.Slot, task => task);
        Assert.Equal(new DateTime(2026, 12, 26, 7, 0, 0, DateTimeKind.Utc), due[540].DueAt);
        Assert.Equal(new DateTime(2026, 12, 26, 6, 0, 0, DateTimeKind.Utc), due[540].OpensAt);
        Assert.Equal(new DateTime(2026, 12, 26, 23, 0, 0, DateTimeKind.Utc), due[60].DueAt);
        // الثالثة فجراً ما زالت من يوم العمل السابق، والسابعة صباحاً يوم جديد.
        Assert.Equal(Saturday, TaskDay.Of(new(2026, 12, 27, 1, 0, 0), 6, Zone));
        Assert.Equal(Saturday.AddDays(1), TaskDay.Of(new(2026, 12, 27, 5, 0, 0), 6, Zone));
    }

    [Fact]
    public void The_audience_follows_branch_role_shift_and_day_off()
    {
        var (one, two) = (Person("الأول", Shop1, shift: "morning"), Person("الثاني", Shop2, shift: "evening"));
        TaskStaff[] staff = [one, two, Person("المدير", Shop1, manager: true), Person("عطلة", Shop1, off: true), Person("لم يحضر بعد", Shop1)];
        string[] Names(TaskAudience audience) => [.. DailyTaskPlanner.Plan(Day(), [Template("ن", audience, Line("تنظيف"))], staff, Branches).Tasks.Select(task => task.EmployeeName!)];
        Assert.Equal(["الأول", "الثاني", "لم يحضر بعد"], Names(new("Each")));
        Assert.Equal(["الثاني"], Names(new("Each", [Shop2])));
        Assert.Equal(["الأول"], Names(new("Each", Shift: "morning")));
        Assert.Equal(["المدير"], Names(new("Each", Employees: [staff[2].Id])));
        Assert.Contains("المدير", Names(new("Each", Roles: [Cashiers])));
        Assert.Empty(Names(new("Each", [Shop2], [one.Id])));
    }

    [Fact]
    public void A_shared_task_is_one_per_branch_and_seen_only_by_its_people()
    {
        TaskAudience audience = new("Shared", Shift: "evening");
        var template = Template("إغلاق", audience, Line("تنظيف الرصيف"));
        var plan = DailyTaskPlanner.Plan(Day(), [template], [Person("أ", Shop1), Person("ب", Shop1)], Branches);
        Assert.Equal([Shop1, Shop2], plan.Tasks.Select(task => task.OwnerId));
        Assert.All(plan.Tasks, task => Assert.Null(task.EmployeeId));
        var rules = template.Definition.Audience!;
        Assert.True(DailyTaskPlanner.Shares(rules, Person("مسائي", Shop1, shift: "evening"), Shop1));
        Assert.False(DailyTaskPlanner.Shares(rules, Person("مسائي", Shop1, shift: "evening"), Shop2));
        Assert.False(DailyTaskPlanner.Shares(rules, Person("صباحي", Shop1, shift: "morning"), Shop1));
    }

    [Fact]
    public void The_more_specific_template_wins_and_equal_ones_are_reported()
    {
        var sami = Person("سامي", Shop1);
        var other = Person("ليث", Shop1);
        var general = Template("عام", new("Each"), Line("تنظيف الأرضية"), Line("ترتيب الرفوف"));
        var own = Template("سامي", new("Each", Employees: [sami.Id]), Line("تنظيف الارضية", new("times", ["10:00", "20:00"])));
        var plan = DailyTaskPlanner.Plan(Day(), [general, own], [sami, other], Branches);
        Assert.Equal(3, plan.Tasks.Count(task => task.OwnerId == sami.Id));
        Assert.Equal(2, plan.Tasks.Count(task => task.OwnerId == other.Id));
        Assert.Equal("سامي", Assert.Single(plan.Overridden).Winner.Template.Name);
        Assert.Empty(plan.Repeated);

        var twin = Template("عام 2", new("Each"), Line("ترتيب الرفوف"));
        Assert.Equal(2, DailyTaskPlanner.Plan(Day(), [general, twin], [sami, other], Branches).Repeated.Count);
    }

    [Fact]
    public void Shift_tasks_follow_the_real_arrival()
    {
        DateTime arrived = new(2026, 12, 26, 7, 10, 0, DateTimeKind.Utc);
        var template = Template("وردية", new("Each"), Line("فتح", new("start", null, 20)), Line("إغلاق", new("end", null, 30)), Line("مخفية", hidden: true));
        var known = DailyTaskPlanner.Plan(Day(), [template], [Person("أ", Shop1, start: arrived) with { End = arrived.AddHours(8) }], Branches).Tasks;
        Assert.Equal([arrived.AddMinutes(20), arrived.AddHours(8)], known.Select(task => task.DueAt!.Value));
        Assert.Equal(arrived.AddHours(8).AddMinutes(-30), known[1].OpensAt);
        var unknown = DailyTaskPlanner.Plan(Day(), [template], [Person("أ", Shop1)], Branches).Tasks;
        Assert.Null(unknown[0].DueAt);
        Assert.Equal(Day().Ends, unknown[1].DueAt);
        Assert.Null(unknown[1].OpensAt);
    }

    [Fact]
    public void Answers_need_what_the_template_asks_for_and_flag_problems()
    {
        List<TaskField> fields =
        [
            new("glass", "match", "الزجاج", true, AskReason: true),
            new("fuel", "number", "الوقود", true, Unit: "لتر", Min: 20, Max: 100),
            new("parts", "inspect", "المولد", true, ["الزيت", "الماء"]),
            new("steps", "checklist", "المراحل", true, ["الأول", "الثاني"]),
            new("missing", "list", "النواقص"),
        ];
        fields = new TaskDefinition(new("Each"), [], [Line("فحص", fields: fields)]).Clean().Tasks![0].Fields!;
        Assert.True(fields[0].AskReason);
        Dictionary<string, TaskFieldValue> answers = new() { ["glass"] = new("bad"), ["fuel"] = new("12"), ["parts"] = new(List: ["ok", "bad"]), ["steps"] = new(List: ["الأول", "الثاني", "غريب"]) };
        var (draft, _) = DailyTaskAnswers.Check(fields, answers, finished: false);
        Assert.Equal(["الأول", "الثاني"], draft["steps"].List!);
        Assert.Contains("السبب", Assert.Throws<DailyTaskException>(() => DailyTaskAnswers.Check(fields, answers, true)).Message);
        foreach (var key in new[] { "glass", "fuel", "parts" }) answers[key] = answers[key] with { Reason = "بحاجة صيانة" };
        var (done, issue) = DailyTaskAnswers.Check(fields, answers, true);
        Assert.True(issue);
        Assert.Equal("بحاجة صيانة", done["fuel"].Reason);

        answers["steps"] = new(List: ["الأول"]);
        Assert.Contains("المراحل", Assert.Throws<DailyTaskException>(() => DailyTaskAnswers.Check(fields, answers, true)).Message);
        Assert.Throws<DailyTaskException>(() => DailyTaskAnswers.Check(fields, new Dictionary<string, TaskFieldValue> { ["fuel"] = new("كثير") }, false));
        Assert.False(DailyTaskAnswers.Check([new("n", "text", "ملاحظة")], null, true).Issue);
    }

    [Fact]
    public void Bad_templates_are_refused_with_the_task_name()
    {
        TaskDefinition Of(params TaskLine[] lines) => new(new("Each"), [], [.. lines]);
        Assert.Throws<DailyTaskException>(() => Of().Clean());
        Assert.Contains("«تنظيف»", Assert.Throws<DailyTaskException>(() => Of(Line("تنظيف", new("times", []))).Clean()).Message);
        Assert.Throws<DailyTaskException>(() => Of(Line("تنظيف", repeat: new("week", []))).Clean());
        Assert.Throws<DailyTaskException>(() => Of(Line("تنظيف") with { Weight = 0 }).Clean());
        Assert.Throws<DailyTaskException>(() => Of(Line("تنظيف", fields: [new("a", "checklist", "بنود")])).Clean());
        var saved = Of(Line(" تنظيف ")).Clean();
        Assert.Equal("تنظيف", TaskDefinition.Parse(saved.ToJson()).Tasks![0].Title);
        Assert.Contains("تنظيف", saved.ToJson());
    }

    [Fact]
    public void A_follower_device_reaches_the_central_tasks() => Assert.True(CentralFollowerRoute.IsSalePath("/api/daily-tasks/mine"));

    [Fact]
    public void A_photo_asked_only_for_a_problem_is_not_needed_without_one()
    {
        TaskField[] fields = [new("photo", "photo", "صورة الخلل", true, Min: 1, Max: 2, OnlyIssue: true), new("m", "match", "المولد")];
        Assert.False(DailyTaskAnswers.Check(fields, new Dictionary<string, TaskFieldValue> { ["m"] = new("ok") }, true).Issue);
        Dictionary<string, TaskFieldValue> bad = new() { ["m"] = new("bad") };
        Assert.Contains("الصورة مطلوبة", Assert.Throws<DailyTaskException>(() => DailyTaskAnswers.Check(fields, bad, true)).Message);
        var file = Guid.NewGuid();
        bad["photo"] = new(List: [file.ToString()]);
        Assert.Equal(file.ToString(), Assert.Single(DailyTaskAnswers.Check(fields, bad, true, new HashSet<(string, Guid)> { ("photo", file) }).Values["photo"].List!));
    }

    [Fact]
    public void Files_are_judged_by_content_not_by_name()
    {
        static string Text(params byte[] head) => Convert.ToBase64String([.. head, .. new byte[30]]);
        Assert.Equal("image/jpeg", DailyTaskFileRules.Read(Text(0xFF, 0xD8, 0xFF), false)?.Type);
        Assert.Equal("video/mp4", DailyTaskFileRules.Read(Text([0, 0, 0, 24, .. "ftypmp42"u8]), true)?.Type);
        Assert.Null(DailyTaskFileRules.Read(Text(0xFF, 0xD8, 0xFF), true));
        Assert.Null(DailyTaskFileRules.Read(Text([.. "MZ"u8]), false));
        Assert.Null(DailyTaskFileRules.Read(Convert.ToBase64String([0xFF, 0xD8, 0xFF, .. new byte[DailyTaskFileRules.MaxPhotoBytes]]), false));
    }

    [Fact]
    public void A_file_part_must_be_in_range_plain_base64_and_small_enough_for_the_web_server()
    {
        Assert.True(DailyTaskFileRules.ValidPart(0, 3, "AAAA"));
        Assert.True(DailyTaskFileRules.ValidPart(2, 3, "AAA="));
        Assert.True(DailyTaskFileRules.ValidPart(0, 1, new string('A', DailyTaskFileRules.MaxPartChars)));
        Assert.False(DailyTaskFileRules.ValidPart(null, 3, "AAAA"));
        Assert.False(DailyTaskFileRules.ValidPart(3, 3, "AAAA"));
        Assert.False(DailyTaskFileRules.ValidPart(-1, 3, "AAAA"));
        Assert.False(DailyTaskFileRules.ValidPart(0, DailyTaskFileRules.MaxParts + 1, "AAAA"));
        Assert.False(DailyTaskFileRules.ValidPart(0, 3, ""));
        // جزء في الوسط ليس من مضاعفات 4 يفسد الجمع.
        Assert.False(DailyTaskFileRules.ValidPart(0, 3, "AAA"));
        Assert.False(DailyTaskFileRules.ValidPart(0, 3, "AA<>"));
        Assert.False(DailyTaskFileRules.ValidPart(0, 1, new string('A', DailyTaskFileRules.MaxPartChars + 4)));
        // أكبر فيديو مسموح يدخل ضمن عدد الأجزاء.
        Assert.True((long)DailyTaskFileRules.MaxParts * DailyTaskFileRules.MaxPartChars >= DailyTaskFileRules.MaxVideoBytes * 4L / 3 + 8);
    }

    [Fact]
    public void An_urgent_task_does_not_replace_the_daily_one_of_the_same_name_and_reaches_someone_on_leave()
    {
        var person = Person("سامي", Shop1, off: true);
        var urgent = Template("طارئة", new("Each", Employees: [person.Id]), Line("تنظيف")) with { Urgent = true };
        Assert.Single(DailyTaskPlanner.Plan(Day(), [urgent], [person], Branches).Tasks);
        Assert.Equal(2, DailyTaskPlanner.Plan(Day(), [urgent, Template("عام", new("Each"), Line("تنظيف"))], [person with { Off = false }], Branches).Tasks.Count);
    }

    [Fact]
    public void A_substitute_takes_the_named_tasks_of_someone_on_leave_and_not_what_he_already_has()
    {
        var away = Person("سامي", Shop1, off: true);
        var other = Person("ليث", Shop1);
        var templates = new[] { Template("عام", new("Each"), Line("تنظيف")), Template("خاص", new("Each", Employees: [away.Id]), Line("عد الصندوق")) };
        var substitutes = new Dictionary<Guid, Guid> { [away.Id] = other.Id };
        var plan = DailyTaskPlanner.Plan(Day(), templates, [away, other], Branches, substitutes).Tasks;
        Assert.Equal(2, plan.Count);
        var moved = Assert.Single(plan, task => task.Line.Title == "عد الصندوق");
        Assert.Equal((away.Id, other.Id), (moved.OwnerId, moved.EmployeeId));
        // عاد من إجازته، أو البديل نفسه في إجازة: لا نقل.
        Assert.All(DailyTaskPlanner.Plan(Day(), templates, [away with { Off = false }, other], Branches, substitutes).Tasks, task => Assert.Equal(task.OwnerId, task.EmployeeId));
        Assert.Empty(DailyTaskPlanner.Plan(Day(), templates, [away, other with { Off = true }], Branches, substitutes).Tasks);
    }

    [Fact]
    public void An_excluded_employee_gets_no_template_tasks_by_any_route_except_what_is_given_to_him_by_name()
    {
        var out_ = Person("يزن", Shop1) with { Excluded = true };
        var other = Person("سامي", Shop1);
        var away = Person("ليث", Shop1, off: true);
        TaskTemplate[] templates = [Template("عام", new("Each"), Line("تنظيف")), Template("خاص", new("Each", Employees: [out_.Id, away.Id]), Line("عد الصندوق"))];
        // لا من العام، ولا المسمى باسمه، ولا بديلاً عن غيره.
        var plan = DailyTaskPlanner.Plan(Day(), templates, [out_, other, away], Branches, new Dictionary<Guid, Guid> { [away.Id] = out_.Id }).Tasks;
        Assert.Equal(other.Id, Assert.Single(plan).EmployeeId);
        Assert.False(DailyTaskPlanner.Shares(new("Shared"), out_, Shop1));
        Assert.True(DailyTaskPlanner.Shares(new("Shared"), other, Shop1));
        Assert.Single(DailyTaskPlanner.Plan(Day(), [Template("طارئة", new("Each", Employees: [out_.Id]), Line("تنظيف")) with { Urgent = true }], [out_], Branches).Tasks);
        Assert.True(DailyTaskPlanner.Covers(new("Each", Employees: [out_.Id]), out_));
        Assert.False(DailyTaskPlanner.Covers(new("Each", [Shop2]), out_));
    }

    private static DailyTaskReport.Row Row(string status, string? review = null, bool late = false, decimal weight = 1, string key = "a") => new(Saturday, key, key, "الأول", "تنظيف", 2, weight, status, review, late, false);

    [Fact]
    public void The_three_rates_stay_apart_and_say_not_applicable_instead_of_zero()
    {
        // مثال المواصفات: عشر مهام متساوية، أُتمت ثمان، سبع منها في وقتها.
        var ten = Enumerable.Repeat(Row("Done"), 7).Append(Row("Done", late: true)).Append(Row("Pending", late: true)).Append(Row("Unable")).ToList();
        var rates = DailyTaskReport.Of(ten);
        Assert.Equal((80m, 70m, null, 0m), (rates.Completion, rates.Commitment, rates.Quality, rates.Coverage));
        Assert.Equal((10, 8, 2, 2, 1), (rates.Due, rates.Done, rates.Missed, rates.Late, rates.Unable));

        // المعفاة خارج المقام. بانتظار الاعتماد والمرفوضة والمعادة ليست إنجازاً. والجودة مما رُوجع وحده، مع نسبة التغطية.
        var mixed = DailyTaskReport.Of([Row("Done", "Approved", weight: 3), Row("Done", "Rejected"), Row("Pending", "Returned"), Row("Done", "Waiting"), Row("Done"), Row("Exempt")]);
        Assert.Equal((5, 2, 1, 1, 1, 2), (mixed.Due, mixed.Done, mixed.Waiting, mixed.Returned, mixed.Exempt, mixed.Missed));
        Assert.Equal((57.1m, 60m, 60m), (mixed.Completion, mixed.Quality, mixed.Coverage));

        var none = DailyTaskReport.Of([Row("Exempt")]);
        Assert.Equal((null, null, null, null), (none.Completion, none.Commitment, none.Quality, none.Coverage));
        // الأقل إنجازاً أولاً.
        Assert.Equal(["b", "a"], DailyTaskReport.By([Row("Done"), Row("Pending", key: "b")], row => (row.Key, row.Name, null)).Select(group => group.Key));
    }
}
