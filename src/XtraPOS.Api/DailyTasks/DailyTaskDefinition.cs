using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace XtraPOS.Api.DailyTasks;

public sealed class DailyTaskException(string message, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>لمن النموذج. القوائم الفارغة = الكل. الموظفون والأدوار والمجموعات يكفي واحد منها، والفروع والوردية تضيّق ما سبق.</summary>
/// <param name="Mode">Each: لكل موظف مهمته. Shared: مهمة واحدة للفرع ينفذها أحد المشمولين وتُحتسب مرة.</param>
/// <param name="Shift">all أو morning أو evening.</param>
public sealed record TaskAudience(string? Mode, List<Guid>? Branches = null, List<Guid>? Employees = null, List<Guid>? Roles = null, List<Guid>? Groups = null, string? Shift = null)
{
    public bool Shared => Mode == "Shared";
    public bool Named => Employees is { Count: > 0 } || Roles is { Count: > 0 } || Groups is { Count: > 0 };

    /// <summary>الأخص يغلب عند تكرار المهمة نفسها: الموظف ثم الوردية أو الفرع ثم الدور أو المجموعة ثم العام.</summary>
    public int Rank => Employees is { Count: > 0 } ? 4 : Branches is { Count: > 0 } || Shift is "morning" or "evening" ? 3 : Named ? 2 : 1;
}

public sealed record TaskSection(string? Key, string? Name);

/// <param name="Kind">daily، week (أيام الأسبوع)، days (كل N يوماً من From)، weeks (كل N أسبوعاً من From في أيام Days)، date (تاريخ واحد في From).</param>
public sealed record TaskRepeat(string? Kind, List<int>? Days = null, int? Every = null, DateOnly? From = null);

/// <param name="Kind">day: خلال الدوام. times: ساعات محددة، كل ساعة مهمة مستقلة. start وend: مع بداية الوردية ونهايتها.</param>
/// <param name="Minutes">times: تُفتح قبل الموعد بكم دقيقة (null: في أي وقت). start: المهلة بعد البداية. end: كم دقيقة قبل النهاية.</param>
public sealed record TaskTiming(string? Kind, List<string>? Times = null, int? Minutes = null);

/// <param name="Kind">confirm، match، choice، multi، checklist، inspect، number، percent، text، long، list، date، time، photo، video.</param>
/// <param name="Min">الحد الأدنى للقيمة، أو أقل عدد من الصور في photo وvideo. وMax كذلك.</param>
/// <param name="Gallery">photo وvideo: يُسمح بالاختيار من المعرض. وإلا تصوير مباشر.</param>
/// <param name="OnlyIssue">photo وvideo: يُطلب فقط عند وجود خلل في إجابات المهمة.</param>
/// <param name="AskReason">confirm وmatch: السبب إلزامي عند «لا» أو «غير مطابق».</param>
public sealed record TaskField(string? Key, string? Kind, string? Label, bool Required = false, List<string>? Options = null, string? Unit = null, decimal? Min = null, decimal? Max = null, bool AskReason = false,
    bool Gallery = false, bool OnlyIssue = false)
{
    public bool IsFile => Kind is "photo" or "video";
}

/// <param name="Link">inventory: المهمة تُنفَّذ من شاشة «الجرد»، فيظهر للموظف زر يفتحها. null: لا ربط.</param>
/// <param name="Review">none: لا اعتماد. all: كل تسليم. issue: ما فيه خلل أو تأخير. sample: نسبة Sample% عشوائية مع كل ما فيه خلل.</param>
public sealed record TaskLine(
    Guid Key, string? Section, string? Title, string? Details, int Priority, decimal Weight, bool Hidden, TaskRepeat? Repeat, TaskTiming? Timing, int Grace, List<TaskField>? Fields,
    string? Review = null, int Sample = 0, string? Link = null);

/// <summary>ما يُحفظ في كل إصدار من النموذج. لا بند ثابت في البرنامج: كل شيء من هنا.</summary>
public sealed record TaskDefinition(TaskAudience? Audience, List<TaskSection>? Sections, List<TaskLine>? Tasks)
{
    public static readonly string[] FieldKinds = ["confirm", "match", "choice", "multi", "checklist", "inspect", "number", "percent", "text", "long", "list", "date", "time", "photo", "video"];
    private static readonly string[] WithOptions = ["choice", "multi", "checklist", "inspect"];

    // العربية تُحفظ كما هي، فيبقى السجل مقروءاً في قاعدة البيانات.
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static TaskDefinition Parse(string json) => JsonSerializer.Deserialize<TaskDefinition>(json, Json) ?? new(null, null, null);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>النص مشذّب والقيم ضمن حدودها، أو سبب الرفض باسم المهمة.</summary>
    public TaskDefinition Clean()
    {
        var audience = Audience ?? new("Each");
        if (audience.Mode is not ("Each" or "Shared")) throw new DailyTaskException("حدد: لكل موظف مهمته أم مهمة واحدة للفرع.");
        var shift = audience.Shift is null or "" ? "all" : audience.Shift;
        if (shift is not ("all" or "morning" or "evening")) throw new DailyTaskException("الوردية غير صالحة.");
        audience = new(audience.Mode, Ids(audience.Branches), Ids(audience.Employees), Ids(audience.Roles), Ids(audience.Groups), shift);

        var sections = (Sections ?? []).Select(section => new TaskSection(section.Key?.Trim(), Text(section.Name, 80))).Where(section => section.Key is { Length: > 0 and <= 40 }).ToList();
        if (sections.Any(section => section.Name is null)) throw new DailyTaskException("اكتب اسم كل قسم أو احذفه.");
        if (sections.Count > 30 || sections.DistinctBy(section => section.Key).Count() != sections.Count) throw new DailyTaskException("أقسام النموذج غير صالحة.");

        var tasks = (Tasks ?? []).Select(task => Clean(task, sections)).ToList();
        if (tasks.Count == 0) throw new DailyTaskException("أضف مهمة واحدة على الأقل.");
        if (tasks.Count > 100) throw new DailyTaskException("النموذج الواحد حتى 100 مهمة.");
        if (tasks.DistinctBy(task => task.Key).Count() != tasks.Count) throw new DailyTaskException("مهمة مكررة في النموذج.");
        return new(audience, sections, tasks);
    }

    private static TaskLine Clean(TaskLine task, List<TaskSection> sections)
    {
        var title = Text(task.Title, 150) ?? throw new DailyTaskException("اكتب اسم كل مهمة.");
        DailyTaskException Bad(string reason) => new($"«{title}»: {reason}");
        if (task.Key == Guid.Empty) throw Bad("بيانات المهمة غير مكتملة.");
        if (task.Priority is < 1 or > 3) throw Bad("الأهمية غير صالحة.");
        if (task.Weight is <= 0 or > 1000) throw Bad("الوزن رقم أكبر من صفر.");
        if (task.Grace is < 0 or > 720) throw Bad("مدة السماح من 0 إلى 720 دقيقة.");

        var repeat = task.Repeat ?? new("daily");
        var days = (repeat.Days ?? []).Where(day => day is >= 0 and <= 6).Distinct().Order().ToList();
        repeat = repeat.Kind switch
        {
            "daily" => new("daily"),
            "week" => days.Count > 0 ? new("week", days) : throw Bad("اختر يوماً واحداً على الأقل."),
            "days" => repeat is { Every: >= 1 and <= 365, From: not null } ? new("days", null, repeat.Every, repeat.From) : throw Bad("حدد كل كم يوم وتاريخ البداية."),
            "weeks" => repeat is { Every: >= 1 and <= 52, From: not null } && days.Count > 0 ? new("weeks", days, repeat.Every, repeat.From) : throw Bad("حدد كل كم أسبوع والأيام وتاريخ البداية."),
            "date" => repeat.From is not null ? new("date", null, null, repeat.From) : throw Bad("حدد التاريخ."),
            _ => throw Bad("التكرار غير صالح."),
        };

        var timing = task.Timing ?? new("day");
        if (timing.Minutes is < 0 or > 1440) throw Bad("المدة بالدقائق غير صالحة.");
        timing = timing.Kind switch
        {
            "day" => new("day"),
            "start" => new("start", null, timing.Minutes ?? 30),
            "end" => new("end", null, timing.Minutes ?? 30),
            "times" => new("times", Times(timing.Times) ?? throw Bad("حدد ساعة واحدة على الأقل."), timing.Minutes),
            _ => throw Bad("الموعد غير صالح."),
        };

        var fields = (task.Fields ?? []).Select(field => Clean(field, Bad)).ToList();
        if (fields.Count > 30 || fields.DistinctBy(field => field.Key).Count() != fields.Count) throw Bad("حقول المهمة غير صالحة.");
        if (task.Review is not (null or "none" or "all" or "issue" or "sample")) throw Bad("سياسة الاعتماد غير صالحة.");
        if (task.Review == "sample" && task.Sample is < 1 or > 100) throw Bad("نسبة العينة من 1 إلى 100.");
        var section = sections.Any(entry => entry.Key == task.Section) ? task.Section : null;
        return new(task.Key, section, title, Text(task.Details, 1000), task.Priority, decimal.Round(task.Weight, 2), task.Hidden, repeat, timing, task.Grace, fields,
            task.Review ?? "none", task.Review == "sample" ? task.Sample : 0, task.Link == "inventory" ? task.Link : null);
    }

    private static TaskField Clean(TaskField field, Func<string, DailyTaskException> bad)
    {
        var label = Text(field.Label, 150) ?? throw bad("اكتب اسم كل حقل.");
        if (field.Key is not { Length: > 0 and <= 40 } || !FieldKinds.Contains(field.Kind)) throw bad($"نوع الحقل «{label}» غير صالح.");
        List<string>? options = null;
        if (WithOptions.Contains(field.Kind))
        {
            options = (field.Options ?? []).Select(option => Text(option, 150)).OfType<string>().Distinct().ToList();
            if (options.Count == 0 || options.Count > 60) throw bad($"أضف بنود «{label}».");
        }

        if (field.IsFile)
        {
            var most = field.Kind == "photo" ? 10 : 2;
            var least = Math.Clamp((int)(field.Min ?? 1), 1, most);
            return new(field.Key, field.Kind, label, field.Required, null, null, least, Math.Clamp((int)(field.Max ?? least), least, most), Gallery: field.Gallery, OnlyIssue: field.OnlyIssue);
        }

        var numeric = field.Kind is "number" or "percent";
        if (numeric && field.Min > field.Max) throw bad($"حدود «{label}»: الأدنى أكبر من الأعلى.");
        return new(field.Key, field.Kind, label, field.Required, options, field.Kind == "number" ? Text(field.Unit, 30) : null, numeric ? field.Min : null, numeric ? field.Max : null,
            field.AskReason && field.Kind is "confirm" or "match");
    }

    private static List<string>? Times(List<string>? times)
    {
        var clean = (times ?? []).Select(time => TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value.ToString("HH:mm", CultureInfo.InvariantCulture) : null).ToList();
        return clean.Count is 0 or > 24 || clean.Contains(null) ? null : clean.OfType<string>().Distinct().Order().ToList();
    }

    private static List<Guid> Ids(List<Guid>? ids) => (ids ?? []).Where(id => id != Guid.Empty).Distinct().ToList();

    internal static string? Text(string? text, int max)
    {
        var value = text?.Trim();
        return string.IsNullOrEmpty(value) ? null : value.Length > max ? value[..max] : value;
    }
}

/// <summary>إجابة حقل واحد. List: المختار من البنود، أو نتيجة كل بند بالترتيب (ok أو bad) في inspect.</summary>
public sealed record TaskFieldValue(string? Text = null, List<string>? List = null, string? Reason = null);

public static class DailyTaskAnswers
{
    /// <summary>
    /// ينظف إجابات الموظف. finished: تسليم، فيلزم كل إلزامي وكل سبب. وإلا مسودة تُحفظ ناقصة.
    /// Issue: في الإجابات خلل يستحق نظر المسؤول.
    /// </summary>
    /// <param name="files">ما وصل إلى الخادم فعلاً من ملفات هذه المهمة: (الحقل، معرّف الملف).</param>
    public static (Dictionary<string, TaskFieldValue> Values, bool Issue) Check(
        IReadOnlyList<TaskField> fields, IReadOnlyDictionary<string, TaskFieldValue>? given, bool finished, IReadOnlySet<(string Field, Guid File)>? files = null)
    {
        var values = new Dictionary<string, TaskFieldValue>();
        var issue = false;
        // الملفات آخراً: بعضها لا يلزم إلا إن ظهر خلل في بقية الإجابات.
        foreach (var field in fields.OrderBy(field => field.IsFile))
        {
            var answer = given?.GetValueOrDefault(field.Key!);
            var text = TaskDefinition.Text(answer?.Text, field.Kind == "long" ? 2000 : 300);
            var list = answer?.List;
            var reason = TaskDefinition.Text(answer?.Reason, 500);
            var problem = false;
            var complete = text is not null;
            switch (field.Kind)
            {
                case "confirm": Only(text, "yes", "no"); problem = text == "no"; break;
                case "match": Only(text, "ok", "bad"); problem = text == "bad"; break;
                case "choice": if (text is not null && !field.Options!.Contains(text)) throw Bad("اختيار غير موجود"); break;
                case "multi" or "checklist":
                    list = field.Options!.Where(option => list?.Contains(option) == true).ToList();
                    text = null;
                    complete = field.Kind == "multi" ? list.Count > 0 : list.Count == field.Options!.Count;
                    break;
                case "inspect":
                    list = field.Options!.Select((_, index) => list?.ElementAtOrDefault(index) is "ok" or "bad" ? list[index] : "").ToList();
                    text = null;
                    problem = list.Contains("bad");
                    complete = !list.Contains("");
                    break;
                case "list":
                    list = (list ?? []).Select(line => TaskDefinition.Text(line, 200)).OfType<string>().Take(300).ToList();
                    text = null;
                    complete = list.Count > 0;
                    break;
                case "number" or "percent":
                    if (text is null) break;
                    if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) throw Bad("أدخل رقماً صحيحاً");
                    if (field.Kind == "percent" && number is < 0 or > 100) throw Bad("النسبة من 0 إلى 100");
                    // قراءة خارج الحدود تُسجَّل كما هي مع سببها: رفضها يدفع إلى كتابة رقم غير حقيقي.
                    problem = number < field.Min || number > field.Max;
                    break;
                case "photo" or "video":
                    var wanted = (list ?? []).Select(entry => Guid.TryParse(entry, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList();
                    var arrived = wanted.Where(id => files?.Contains((field.Key!, id)) == true).ToList();
                    if (finished && arrived.Count < wanted.Count) throw new DailyTaskException($"«{field.Label}»: لم تصل كل الملفات إلى الخادم بعد. انتظر اكتمال الرفع.", StatusCodes.Status409Conflict);
                    if (arrived.Count > field.Max) throw Bad($"الحد {field.Max:0}");
                    list = arrived.Select(id => id.ToString()).ToList();
                    text = null;
                    complete = arrived.Count >= field.Min;
                    break;
                case "date": if (text is not null && !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw Bad("التاريخ غير صالح"); break;
                case "time": if (text is not null && !TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw Bad("الوقت غير صالح"); break;
            }

            if (finished && field.Required && !complete && (!field.OnlyIssue || issue))
            {
                throw Bad(field.Kind is "checklist" or "inspect" ? "أكمل كل البنود" : field.IsFile ? field.Min > 1 ? $"المطلوب {field.Min:0} على الأقل" : field.Kind == "photo" ? "الصورة مطلوبة" : "الفيديو مطلوب" : "هذا الحقل مطلوب");
            }

            var needsReason = problem && (field.Kind is not ("confirm" or "match") || field.AskReason);
            if (finished && needsReason && reason is null) throw Bad("اكتب السبب");
            issue |= problem;
            if (text is not null || list is { Count: > 0 } && list.Any(entry => entry != "")) values[field.Key!] = new(text, text is null ? list : null, problem ? reason : null);

            DailyTaskException Bad(string message) => new($"«{field.Label}»: {message}.");
            void Only(string? value, string yes, string no)
            {
                if (value is not null && value != yes && value != no) throw Bad("إجابة غير صالحة");
            }
        }

        return (values, issue);
    }
}
