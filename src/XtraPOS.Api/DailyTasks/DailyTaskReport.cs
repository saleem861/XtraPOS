namespace XtraPOS.Api.DailyTasks;

/// <summary>
/// مؤشرات المهمات، كل واحد وحده: الإنجاز، والالتزام بالوقت، وجودة التنفيذ. بلا قاعدة بيانات.
/// المعفاة خارج المقام، والتعذر لا يُحسب إنجازاً، والتأخر لا يخفي أن المهمة سُلّمت. بلا مهام مستحقة أو مراجعة: null («لا ينطبق») لا صفر.
/// </summary>
public static class DailyTaskReport
{
    /// <param name="Key">الموظف، أو الفرع للمهام الجماعية.</param>
    /// <param name="Late">سُلّمت بعد موعدها، أو فات موعدها ولم تُسلّم.</param>
    public sealed record Row(DateOnly Day, string Key, string Name, string Branch, string Title, int Priority, decimal Weight, string Status, string? Review, bool Late, bool Issue);

    /// <param name="Due">المستحقة: كل المهام عدا المعفاة.</param>
    /// <param name="Done">المكتملة وفق سياسة الاعتماد: سُلّمت، ولا تنتظر اعتماداً ولم تُرفض.</param>
    /// <param name="OnTime">المكتملة في موعدها.</param>
    /// <param name="Missed">لم تُنجز: لم تُسلّم، أو تعذرت، أو رُفضت، أو أعيدت للتصحيح.</param>
    /// <param name="Reviewed">راجعها مسؤول: اعتمدها أو رفضها أو أعادها.</param>
    /// <param name="Coverage">نسبة ما رُوجع مما سُلّم، حتى لا تُعمَّم الجودة على ما لم يُراجع.</param>
    public sealed record Rates(
        int Due, int Done, int OnTime, int Late, int Missed, int Waiting, int Returned, int Unable, int Exempt, int Issues, int Delivered, int Reviewed,
        decimal? Completion, decimal? Commitment, decimal? Quality, decimal? Coverage);

    public sealed record Group(string Key, string Name, string? Branch, Rates Rates);

    private static bool Done(Row row) => row.Status == DailyTaskStore.Done && row.Review is null or DailyTaskStore.Approved;

    private static bool Reviewed(Row row) => row.Review is DailyTaskStore.Approved or DailyTaskStore.Rejected or DailyTaskStore.Returned;

    private static decimal? Percent(decimal part, decimal whole) => whole > 0 ? Math.Round(part / whole * 100, 1, MidpointRounding.AwayFromZero) : null;

    public static Rates Of(IEnumerable<Row> rows)
    {
        var all = rows.ToList();
        var due = all.Where(row => row.Status != DailyTaskStore.Exempt).ToList();
        var done = due.Where(Done).ToList();
        var onTime = done.Where(row => !row.Late).ToList();
        var waiting = due.Count(row => row.Review == DailyTaskStore.Waiting);
        var reviewed = due.Where(Reviewed).ToList();
        var delivered = due.Count(row => row.Status == DailyTaskStore.Done || row.Review == DailyTaskStore.Returned);
        var weight = due.Sum(row => row.Weight);
        return new(
            due.Count, done.Count, onTime.Count, due.Count(row => row.Late), due.Count - done.Count - waiting, waiting, due.Count(row => row.Review == DailyTaskStore.Returned),
            due.Count(row => row.Status == DailyTaskStore.Unable), all.Count - due.Count, due.Count(row => row.Issue || row.Review == DailyTaskStore.Rejected), delivered, reviewed.Count,
            Percent(done.Sum(row => row.Weight), weight), Percent(onTime.Sum(row => row.Weight), weight),
            Percent(reviewed.Where(row => row.Review == DailyTaskStore.Approved).Sum(row => row.Weight), reviewed.Sum(row => row.Weight)), Percent(reviewed.Count, delivered));
    }

    /// <summary>الأقل إنجازاً أولاً: ما يحتاج نظر المسؤول في رأس القائمة.</summary>
    public static List<Group> By(IEnumerable<Row> rows, Func<Row, (string Key, string Name, string? Branch)> group) =>
        rows.GroupBy(group).Select(entry => new Group(entry.Key.Key, entry.Key.Name, entry.Key.Branch, Of(entry)))
            .OrderBy(entry => entry.Rates.Completion ?? 101).ThenBy(entry => entry.Name, StringComparer.Ordinal).ToList();
}
