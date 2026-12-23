using System.Globalization;

namespace XtraPOS.Api.Attendance;

/// <summary>فترة دوام كما في dbo.StaffAttendance. الأوقات UTC، وWorkDate يوم الحضور بتوقيت المحل.</summary>
public sealed record AttendancePeriod
{
    public Guid Id { get; init; }
    public Guid EmployeeId { get; init; }
    public string EmployeeName { get; init; } = "";
    public Guid BranchId { get; init; }
    public string BranchName { get; init; } = "";
    public DateOnly WorkDate { get; init; }
    public DateTime InAt { get; init; }
    public DateTime? OutAt { get; init; }
    public string InSource { get; init; } = AttendanceRules.Punch;
    public string? OutSource { get; init; }
    public DateTime? OriginalIn { get; init; }
    public DateTime? OriginalOut { get; init; }
    public DateTime? ConfirmedOpenAt { get; init; }
    public bool NeedsReview { get; init; }
    /// <summary>دقائق الاستراحات المنتهية. المدة نفسها لا تُنقص منها.</summary>
    public int BreakMinutes { get; init; }
    /// <summary>بداية استراحة جارية.</summary>
    public DateTime? BreakSince { get; init; }
    /// <summary>Completed أو Working أو Incomplete أو Estimated أو Unapproved.</summary>
    public string State { get; init; } = "";
    /// <summary>دقائق الفترة المكتملة، أو الجارية حتى الآن. الناقصة بلا مدة (لا تُعد صفراً).</summary>
    public int? Minutes { get; init; }
}

public sealed record AttendanceSummary(
    Guid EmployeeId, string EmployeeName, int WorkDays, int CompletedMinutes, int? AverageMinutes, int RunningMinutes, int Incomplete, int Forgotten, int Corrected);

/// <summary>قواعد امتداد الفترة: بعد منتصف الليل، وأقصى مدة مفتوحة بالساعات.</summary>
public readonly record struct ShiftRules(bool Overnight, int MaxOpenHours = AttendanceRules.DefaultMaxOpenHours, (int Hour, TimeZoneInfo Zone)? NewDay = null)
{
    public static implicit operator ShiftRules(bool overnight) => new(overnight);
}

/// <summary>قواعد «الدوام» بلا قاعدة بيانات.</summary>
public static class AttendanceRules
{
    public const string Punch = "Punch";
    public const string Correction = "Correction";
    public const string Manual = "Manual";
    /// <summary>إغلاق تلقائي: وقته تقديري حتى يراجعه المسؤول.</summary>
    public const string Auto = "Auto";
    /// <summary>حضور فُتح بطلب «نسيت الحضور» ولم يُعتمد وقته بعد (InSource فقط).</summary>
    public const string Requested = "Requested";

    public const string Completed = "Completed";
    public const string Working = "Working";
    public const string Incomplete = "Incomplete";
    public const string Estimated = "Estimated";
    /// <summary>انتهى الدوام ووقت حضوره ينتظر الموافقة: لا يدخل في الساعات المكتملة قبلها.</summary>
    public const string Unapproved = "Unapproved";

    /// <summary>حضور أقدم من هذا بلا انصراف لا يُعد «على رأس العمل» ما لم يؤكد الموظف ذلك. لا يُفترض له وقت انصراف إلا عند تفعيل الإغلاق التلقائي.</summary>
    public const int DefaultMaxOpenHours = 16;
    private const int NightShiftHours = 12;

    public static string StateOf(AttendancePeriod period, DateTime now, DateOnly today, ShiftRules shifts)
    {
        if (period.OutAt is not null) return period.NeedsReview ? Estimated : period.InSource == Requested ? Unapproved : Completed;
        if (period.NeedsReview) return Incomplete;
        if (!shifts.Overnight && period.WorkDate < today) return Incomplete;
        return now < OpenUntil(period, shifts) ? Working : Incomplete;
    }

    /// <summary>
    /// آخر وقت تبقى فيه الفترة المفتوحة «على رأس العمل». من بقي حتى الثالثة أو الرابعة فجراً ما زال على رأس العمل حتى «بداية اليوم الجديد»،
    /// ومن حضر بعدها صباحاً يُسأل عن انصراف أمس. من بدأ ليلاً يبقى مفتوحاً نصف يوم على الأقل، ومن أكد أنه ما زال يعمل يُحسب من تأكيده.
    /// </summary>
    public static DateTime OpenUntil(AttendancePeriod period, ShiftRules shifts)
    {
        if (period.ConfirmedOpenAt is DateTime confirmed && confirmed > period.InAt) return confirmed.AddHours(shifts.MaxOpenHours);
        if (shifts.NewDay is not (int hour, TimeZoneInfo zone)) return period.InAt.AddHours(shifts.MaxOpenHours);
        var morning = ToUtc(period.WorkDate.AddDays(1), $"{hour:00}:00", zone)!.Value;
        var night = period.InAt.AddHours(NightShiftHours);
        return morning > night ? morning : night;
    }

    public static AttendancePeriod Evaluate(AttendancePeriod period, DateTime now, DateOnly today, ShiftRules shifts)
    {
        var state = StateOf(period, now, today, shifts);
        return period with { State = state, Minutes = state == Incomplete ? null : MinutesBetween(period.InAt, period.OutAt ?? now) };
    }

    public static int MinutesBetween(DateTime from, DateTime to) => Math.Max(0, (int)Math.Floor((to - from).TotalMinutes));

    /// <summary>
    /// التداخل: فترة كاملة [دخول، خروج) أو دخول بلا خروج (نقطة واحدة). الجارية تمتد حتى الآن، والناقصة نقطة عند حضورها.
    /// </summary>
    public static AttendancePeriod? Overlap(DateTime inAt, DateTime? outAt, Guid? self, IEnumerable<AttendancePeriod> others, DateTime now) =>
        others.FirstOrDefault(other =>
        {
            if (other.Id == self) return false;
            var otherEnd = other.OutAt ?? (other.State == Working ? now : other.InAt);
            var end = outAt ?? inAt;
            return inAt == other.InAt || (inAt < otherEnd && end > other.InAt) || (outAt is null && inAt >= other.InAt && inAt < otherEnd);
        });

    /// <summary>
    /// ملخص موظف: المكتمل منفصل عن الجاري والناقص. المتوسط على الأيام التي اكتمل فيها دوام فقط.
    /// </summary>
    public static AttendanceSummary Summarize(Guid employeeId, string name, IReadOnlyCollection<AttendancePeriod> periods, int forgotten)
    {
        var completed = periods.Where(period => period.State == Completed).ToList();
        var minutes = completed.Sum(period => period.Minutes ?? 0);
        var completedDays = completed.Select(period => period.WorkDate).Distinct().Count();
        return new(
            employeeId,
            name,
            periods.Select(period => period.WorkDate).Distinct().Count(),
            minutes,
            completedDays == 0 ? null : (int)Math.Round(minutes / (double)completedDays, MidpointRounding.AwayFromZero),
            periods.Where(period => period.State == Working).Sum(period => period.Minutes ?? 0),
            periods.Count(period => period.State is Incomplete or Estimated),
            forgotten,
            periods.Count(period => period.InSource is not Punch and not Requested || period.OutSource is not null and not Punch));
    }

    /// <summary>«08:15» في يوم المحل ← UTC. null إن كان الوقت غير صالح.</summary>
    public static DateTime? ToUtc(DateOnly date, string? time, TimeZoneInfo zone)
    {
        if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return null;
        var local = DateTime.SpecifyKind(date.ToDateTime(parsed), DateTimeKind.Unspecified);
        // ساعة لا وجود لها عند بدء التوقيت الصيفي: تُحسب بعدها بساعة.
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, zone), DateTimeKind.Utc);
    }

    public static DateOnly LocalDay(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));

    /// <summary>
    /// أوقات طلب أو حركة يدوية بتوقيت المحل ← UTC مع التحقق. انصراف قبل الحضور = اليوم التالي إن سُمح بالدوام بعد منتصف الليل.
    /// </summary>
    public static (DateTime? In, DateTime? Out, string? Error) Times(DateOnly date, string? inTime, string? outTime, DateTime? knownIn, ShiftRules shifts, DateTime now, TimeZoneInfo zone)
    {
        DateTime? inAt = null;
        DateTime? outAt = null;
        if (!string.IsNullOrWhiteSpace(inTime) && (inAt = ToUtc(date, inTime, zone)) is null) return (null, null, "وقت الحضور غير صالح.");
        if (!string.IsNullOrWhiteSpace(outTime) && (outAt = ToUtc(date, outTime, zone)) is null) return (null, null, "وقت الانصراف غير صالح.");
        var start = inAt ?? knownIn;
        if (outAt is DateTime end && start is DateTime from && end <= from)
        {
            if (!shifts.Overnight) return (null, null, "وقت الانصراف يجب أن يكون بعد وقت الحضور.");
            outAt = ToUtc(date.AddDays(1), outTime, zone);
        }

        // دقيقة سماح: الموظف يختار الدقيقة الحالية من هاتفه.
        if (inAt > now.AddMinutes(1) || outAt > now.AddMinutes(1)) return (null, null, "لا يمكن تسجيل وقت لم يأتِ بعد.");
        return (inAt, outAt, null);
    }
}
