using System.Globalization;
using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;

namespace XtraPOS.Api.Ai;

/// <summary>
/// «staff_hours»: ساعات دوام الموظفين محسوبة بقواعد «إدارة الدوام» نفسها، لمن يقرأ كل البيانات.
/// المجموع يُحسب هنا لا في النموذج، ويُكتب بالساعات والدقائق وبالكسر العشري: الخلط بينهما سبب معتاد لاختلاف الحساب اليدوي.
/// </summary>
public static class JaafarHours
{
    public const string Name = "staff_hours";

    public static readonly Tool Tool = new()
    {
        Name = Name,
        Description = "ساعات دوام الموظفين في كل الفروع لفترة، كما تحسبها شاشة الدوام. بلا employee: مجموع كل موظف. مع employee: كل يوم بدخوله وخروجه وساعاته، ثم المجموع. استعملها لكل سؤال عن ساعات أو دخول أو خروج، ولا تجمع الساعات بنفسك.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["from"] = JsonSerializer.SerializeToElement(new { type = "string", description = "yyyy-MM-dd" }),
                ["to"] = JsonSerializer.SerializeToElement(new { type = "string", description = "yyyy-MM-dd" }),
                ["employee"] = JsonSerializer.SerializeToElement(new { type = "string", description = "اسم الموظف أو جزء متصل منه (اختياري)" }),
            },
            Required = ["from", "to"],
        },
    };

    /// <summary>يوم موظف: Minutes المكتمل وحده، و null إن لم يكتمل فيه شيء.</summary>
    public sealed record WorkDay(Guid EmployeeId, string Employee, DateOnly Date, int? Minutes, IReadOnlyList<AttendancePeriod> Periods);

    public static async Task<string> RunAsync(SqlConnection central, AiCaller caller, IReadOnlyDictionary<string, JsonElement> input, CancellationToken cancellationToken)
    {
        var (from, to) = JaafarStaffTools.Period(input);
        var employee = AiAssistantService.Arg(input, "employee").Trim();
        if (employee.Length > 100) throw new AiAssistantException("الاسم طويل.");
        try
        {
            var now = await AttendanceStore.NowAsync(central, null, cancellationToken);
            var shifts = (await AttendanceStore.LoadSettingsAsync(central, null, caller.BusinessId, cancellationToken)).Shifts;
            var policy = await AttendanceStore.LoadPolicyAsync(central, null, caller.BusinessId, cancellationToken);
            var periods = await AttendanceStore.PeriodsAsync(central, null,
                $"period.BusinessID = @business AND period.WorkDate BETWEEN @from AND @to AND (@employee = N'' OR {JaafarOrders.Plain("period.EmployeeName")} LIKE N'%' + {JaafarOrders.Plain("@employee")} + N'%')",
                now, shifts, cancellationToken, ("@business", caller.BusinessId), ("@from", from), ("@to", to), ("@employee", employee));
            return Text(from, to, employee.Length > 0, Days(periods, policy, now), AttendanceStore.Zone);
        }
        catch (SqlException)
        {
            throw new AiAssistantException("تعذرت القراءة من المركز.");
        }
    }

    public static List<WorkDay> Days(IEnumerable<AttendancePeriod> periods, AttendancePolicy policy, DateTime now) =>
        periods.GroupBy(period => (period.EmployeeId, period.WorkDate)).Select(group =>
        {
            var own = group.OrderBy(period => period.InAt).ToList();
            var first = own[0];
            var result = AttendanceDiscipline.Evaluate(first.EmployeeId, first.EmployeeName, first.BranchId, first.WorkDate,
                policy.On(first.WorkDate, first.EmployeeId, first.BranchId), own, false, now, AttendanceStore.Zone);
            return new WorkDay(first.EmployeeId, first.EmployeeName, first.WorkDate, result.Actual, own);
        }).OrderBy(day => day.Employee, StringComparer.Ordinal).ThenBy(day => day.Date).ToList();

    public static string Text(DateOnly from, DateOnly to, bool daily, IReadOnlyCollection<WorkDay> days, TimeZoneInfo zone)
    {
        var lines = new List<string>
        {
            $"الفترة {Date(from)} إلى {Date(to)}. المجموع للدوام المكتمل فقط (بدقائق كاملة لكل دوام)؛ 8:30 = ثماني ساعات ونصف = 8.50 بالكسر العشري.",
        };
        if (days.Count == 0) return lines[0] + "\nلا دوام مسجل بهذه الفترة والاسم.";
        if (!daily) lines.Add("Employee|DaysCounted|Hours|Decimal|DaysNotCounted");
        foreach (var person in days.GroupBy(day => day.EmployeeId))
        {
            var name = AiAssistantService.Cell(person.First().Employee);
            var total = person.Sum(day => day.Minutes ?? 0);
            var counted = person.Count(day => day.Minutes is not null);
            var open = person.Count(day => day.Periods.Any(period => period.State != AttendanceRules.Completed));
            if (!daily)
            {
                lines.Add($"{name}|{counted}|{Hours(total)}|{Decimal(total)}|{open}");
                continue;
            }

            lines.Add(name);
            lines.Add("Day|InOut|Hours|Decimal|Note");
            lines.AddRange(person.Select(day => string.Join('|',
                Date(day.Date),
                string.Join("، ", day.Periods.Select(period => $"{Time(period.InAt, day.Date, zone)} إلى {(period.OutAt is { } left ? Time(left, day.Date, zone) : "؟")} {AiAssistantService.Cell(period.BranchName)}")),
                day.Minutes is { } minutes ? Hours(minutes) : "",
                day.Minutes is { } known ? Decimal(known) : "",
                string.Join("، ", day.Periods.Select(Note).Where(note => note.Length > 0).Distinct()))));
            lines.Add($"المجموع ({counted} يوم)||{Hours(total)}|{Decimal(total)}|{(open > 0 ? $"أيام فيها دوام غير محسوب: {open}" : "")}");
        }

        return string.Join('\n', lines);
    }

    private static string Note(AttendancePeriod period) => period.State switch
    {
        AttendanceRules.Working => "على رأس العمل، غير محسوب بعد",
        AttendanceRules.Incomplete => "بلا خروج، غير محسوب",
        AttendanceRules.Estimated => "خروج تقديري ينتظر المراجعة، غير محسوب",
        AttendanceRules.Unapproved => "حضور ينتظر الموافقة، غير محسوب",
        _ => period.BreakMinutes > 0 ? $"استراحة مسجلة {period.BreakMinutes} دقيقة" : "",
    };

    public static string Hours(int minutes) => $"{minutes / 60}:{minutes % 60:00}";

    private static string Decimal(int minutes) => (minutes / 60m).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Time(DateTime utc, DateOnly day, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        return local.ToString("HH:mm", CultureInfo.InvariantCulture) + (DateOnly.FromDateTime(local) > day ? " (اليوم التالي)" : "");
    }
}
