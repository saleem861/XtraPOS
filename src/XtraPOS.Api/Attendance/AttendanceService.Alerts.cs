using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Attendance;

/// <summary>«الإشعارات والتنبيهات» للمسؤول: داخل التطبيق فقط، على بطاقة «إدارة الدوام» وأعلى شاشتها. تُحسب وقت الفتح ولا تُخزن.</summary>
public sealed partial class AttendanceService
{
    private static readonly string[] AlertKeys = ["requestAlert", "outsideAlert", "longAlert", "lateAlert", "earlyAlert", "absentAlert", "forgetAlert", "dailySummary"];

    public sealed record Alert(string Key, string Label, int Count, IReadOnlyList<string> Names);

    public sealed record DaySummary(int Present, int Working, int Finished, int Pending);

    public async Task<object> AlertsAsync(PosDeviceContext actor, bool all, CancellationToken cancellationToken, bool onlyRequests = false)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var now = await NowAsync(central, null, cancellationToken);
        var today = AttendanceRules.LocalDay(now, Zone);
        var policy = await LoadPolicyAsync(central, null, actor.BusinessId, cancellationToken);
        var general = policy.GeneralOn(today);
        var alerts = new List<Alert>();
        if (!general.On("enabled") || !AlertKeys.Any(general.On)) return new { alerts, summary = (DaySummary?)null };

        var scope = ScopeValues(actor, all);
        var requests = await RequestsAsync(central, null, $"request.BusinessID = @business AND request.Status = N'Pending' AND {string.Format(Scope, "request")}", cancellationToken, scope);
        void Add(string key, string label, IEnumerable<string> names)
        {
            var list = names.ToList();
            if (list.Count > 0) alerts.Add(new(key, label, list.Count, list.Distinct().ToList()));
        }

        // طلب المسؤول نفسه يبت فيه غيره، وما وافق عليه المشرف صار عند المدير.
        if (general.On("requestAlert"))
        {
            Add("requestAlert", "طلبات تصحيح تنتظر", requests.Where(request => request.EmployeeId != actor.UserId && (all || request.FirstApprovedById is null)).Select(request => request.EmployeeName));
        }

        if (onlyRequests) return new { alerts, summary = (DaySummary?)null };
        var shifts = general.Shifts;
        var periods = await PeriodsAsync(central, null, $"period.BusinessID = @business AND (period.WorkDate = @today OR period.OutAt IS NULL) AND {string.Format(Scope, "period")}", now, shifts, cancellationToken, [.. scope, ("@today", today)]);
        var todays = periods.Where(period => period.WorkDate == today).ToList();
        if (general.On("outsideAlert"))
        {
            var mine = periods.ToDictionary(period => period.Id, period => period.EmployeeName);
            var checks = await ChecksAsync(central, actor.BusinessId, AttendanceRules.ToUtc(today, "00:00", Zone)!.Value, now.AddMinutes(1), cancellationToken);
            Add("outsideAlert", "سجّلوا خارج الفرع اليوم", checks.Where(check => check.Outside && check.AttendanceId is Guid id && mine.ContainsKey(id)).Select(check => mine[check.AttendanceId!.Value]));
        }

        if (general.Number("longAlert") is int hours)
        {
            Add("longAlert", $"دوام مفتوح أكثر من {hours} ساعة", periods.Where(period => period.OutAt is null && !period.NeedsReview && now - period.InAt > TimeSpan.FromHours(hours)).Select(period => period.EmployeeName));
        }

        if (new[] { "lateAlert", "earlyAlert", "absentAlert" }.Any(general.On))
        {
            var employees = await EmployeesAsync(central, scope, cancellationToken);
            var elsewhere = await ElsewhereAsync(central, scope, today, today, cancellationToken);
            var days = Days(policy, employees, todays, requests, elsewhere, today, today, now);
            if (general.On("lateAlert")) Add("lateAlert", "تأخروا اليوم", days.Where(day => day.Late > 0).Select(day => day.EmployeeName));
            if (general.On("earlyAlert")) Add("earlyAlert", "انصرفوا مبكراً اليوم", days.Where(day => day.Early > 0).Select(day => day.EmployeeName));
            if (general.On("absentAlert"))
            {
                var seen = todays.Select(period => period.EmployeeId).Concat(elsewhere.Select(entry => entry.Employee)).Concat(requests.Where(request => request.WorkDate == today).Select(request => request.EmployeeId)).ToHashSet();
                Add("absentAlert", "لم يسجلوا حضورهم بعد", employees.Where(employee => !seen.Contains(employee.Id) && Expected(policy.On(today, employee.Id, employee.BranchId), today, now)).Select(employee => employee.Name));
            }
        }

        if (general.Number("forgetAlert") is int times)
        {
            var often = (await ForgottenAsync(central, scope, today, cancellationToken)).Where(entry => entry.Count >= times).Select(entry => entry.Employee).ToHashSet();
            if (often.Count > 0)
            {
                Add("forgetAlert", $"نسوا التسجيل {times} مرات أو أكثر هذا الشهر", (await EmployeesAsync(central, scope, cancellationToken)).Where(employee => often.Contains(employee.Id) && policy.On(today, employee.Id, employee.BranchId).On(AttendanceSettings.MustPunch)).Select(employee => employee.Name));
            }
        }

        var working = periods.Where(period => period.State == AttendanceRules.Working).Select(period => period.EmployeeId).ToHashSet();
        return new
        {
            alerts,
            summary = general.On("dailySummary")
                ? new DaySummary(todays.Select(period => period.EmployeeId).Distinct().Count(), working.Count, todays.Select(period => period.EmployeeId).Distinct().Count(id => !working.Contains(id)), requests.Count)
                : null,
        };
    }

    /// <summary>بدأ دوامه حسب جدوله ومضت فترة السماح.</summary>
    private static bool Expected(AttendanceSettings settings, DateOnly today, DateTime now) =>
        settings.On("enabled") && settings.On(AttendanceSettings.MustPunch) && !settings.IsDayOff(today) && settings.ScheduleOn(today) is var (from, _)
        && now > AttendanceRules.ToUtc(today, from.ToString("HH:mm"), Zone)!.Value.AddMinutes(settings.Number("lateGrace") ?? 15);
}
