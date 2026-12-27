namespace XtraPOS.Api.Attendance;

/// <summary>
/// نتيجة يوم واحد لموظف. المبالغ دقائق، وnull لما لا يُحتسب أو لا يُعرف بعد.
/// Open: في اليوم دوام غير مكتمل أو جارٍ أو طلب معلق، فلا نتيجة نهائية له.
/// </summary>
public sealed record AttendanceDay(
    Guid EmployeeId, string EmployeeName, Guid? BranchId, DateOnly Date, int? Required, int? Actual, int Late, int Early, int Overtime, int Shortage, bool Absent, bool Off, bool Open);

/// <summary>«أوقات العمل والانضباط» بلا قاعدة بيانات. لا أثر مالي لأي نتيجة.</summary>
public static class AttendanceDiscipline
{
    private static readonly string[] Uses = ["dailyHours", "weeklyHours", "schedule", "weekSchedule", "breakDeduct", "rounding"];

    /// <summary>هل لهذا الموظف في هذا اليوم ما يُحتسب؟ بلا إعداد مفعّل لا يُحسب شيء.</summary>
    public static bool Applies(AttendanceSettings settings) => Uses.Any(settings.On);

    /// <param name="pending">طلب معلق لهذا اليوم، أو دوام في فرع خارج نطاق من يشاهد: لا يُحكم على اليوم.</param>
    public static AttendanceDay Evaluate(
        Guid employee, string name, Guid? branch, DateOnly date, AttendanceSettings settings, IReadOnlyCollection<AttendancePeriod> periods, bool pending, DateTime now, TimeZoneInfo zone)
    {
        var today = AttendanceRules.LocalDay(now, zone);
        var off = settings.IsDayOff(date);
        var schedule = settings.ScheduleOn(date);
        // الاستراحة المسجلة فعلاً تُخصم بدل المدة الثابتة. المطلوب يبقى على المدة الثابتة.
        var rest = settings.Number("breakDeduct") ?? 0;
        var rested = settings.On("breakDeduct") && settings.On("breaks") ? periods.Sum(period => period.BreakMinutes) : rest;
        DateTime? start = null, end = null;
        if (!off && schedule is var (from, to))
        {
            start = AttendanceRules.ToUtc(date, from.ToString("HH:mm"), zone);
            end = AttendanceRules.ToUtc(to <= from ? date.AddDays(1) : date, to.ToString("HH:mm"), zone);
        }

        int? required = off ? (int?)0
            : settings.Minutes("dailyHours")
              ?? (start is DateTime begins && end is DateTime ends ? Math.Max(0, (int)(ends - begins).TotalMinutes - rest) : (int?)null)
              ?? (settings.Minutes("weeklyHours") is int weekly ? weekly / settings.WorkingWeekdays : (int?)null);

        var open = pending || periods.Any(period => period.State != AttendanceRules.Completed);
        var completed = periods.Where(period => period.State == AttendanceRules.Completed).ToList();
        int? actual = completed.Count == 0 ? (int?)null
            : Math.Max(0, completed.Sum(period => AttendanceRules.MinutesBetween(Rounded(period.InAt, settings), Rounded(period.OutAt!.Value, settings))) - rested);

        var bound = settings.On(AttendanceSettings.MustPunch);
        var late = 0;
        var early = 0;
        if (bound && periods.Count > 0 && start is DateTime opening && end is DateTime closing)
        {
            var arrived = Rounded(periods.Min(period => period.InAt), settings);
            // ضمن السماح: لا تأخير. بعده: التأخير من بداية الدوام كاملاً.
            if (settings.On("late")) late = AttendanceRules.MinutesBetween(opening, arrived) is var minutes && minutes > (settings.Number("lateGrace") ?? 0) ? minutes : 0;
            if (settings.On("earlyLeave") && !open) early = AttendanceRules.MinutesBetween(Rounded(periods.Max(period => period.OutAt!.Value), settings), closing);
        }

        // اليوم الحالي لا يُحكم عليه قبل أن ينتهي.
        var difference = !open && date < today && required is int needed && actual is int worked ? worked - needed : date == today && !open && actual is int soFar && required is int wanted ? Math.Max(0, soFar - wanted) : 0;
        return new(
            employee, name, branch, date, required, actual, late, early,
            settings.On("overtime") && difference > 0 ? difference : 0,
            bound && settings.On("shortage") && difference < 0 ? -difference : 0,
            bound && settings.On("absence") && !off && !open && periods.Count == 0 && date < today && required > 0,
            off, open);
    }

    private static DateTime Rounded(DateTime time, AttendanceSettings settings)
    {
        if (settings.Number("rounding") is not int step) return time;
        var ticks = TimeSpan.FromMinutes(step).Ticks;
        return new DateTime((time.Ticks + ticks / 2) / ticks * ticks, DateTimeKind.Utc);
    }
}
