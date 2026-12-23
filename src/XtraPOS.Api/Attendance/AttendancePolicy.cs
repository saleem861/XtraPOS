namespace XtraPOS.Api.Attendance;

/// <summary>
/// إعدادات كل موظف في كل يوم: الموظف ثم المجموعة (الأصغر أولوية أولاً) ثم الفرع ثم العامة.
/// نتيجة يوم سابق تُحسب بإعدادات ذلك اليوم، فلا يغيّرها تعديل لاحق إلا إذا اختار المدير تاريخ سريان أقدم.
/// </summary>
public sealed class AttendancePolicy(IReadOnlyList<AttendancePolicy.Version> versions, IReadOnlyList<AttendancePolicy.Member> members)
{
    public const string General = "General";
    public const string Branch = "Branch";
    public const string Group = "Group";
    public const string Employee = "Employee";

    /// <param name="Order">ترتيب الحفظ: الأحدث يغلب بين ما سرى حتى ذلك اليوم.</param>
    public sealed record Version(string Scope, Guid ScopeId, DateOnly From, long Order, AttendanceSettings Settings);

    /// <param name="To">غير مشمول.</param>
    public sealed record Member(Guid GroupId, Guid EmployeeId, int Priority, DateOnly From, DateOnly? To);

    private readonly Dictionary<(string, Guid), List<Version>> scopes = versions
        .GroupBy(version => (version.Scope, version.Scope == General ? Guid.Empty : version.ScopeId))
        .ToDictionary(group => group.Key, group => group.OrderByDescending(version => version.Order).ToList());

    private readonly Dictionary<(DateOnly, Guid, Guid?), AttendanceSettings> known = [];

    public AttendanceSettings GeneralOn(DateOnly day) => Layer(General, Guid.Empty, day);

    public AttendanceSettings On(DateOnly day, Guid employee, Guid? branch, bool withEmployee = true)
    {
        if (withEmployee && known.TryGetValue((day, employee, branch), out var ready)) return ready;
        var settings = GeneralOn(day);
        if (branch is Guid id) settings = settings.With(Layer(Branch, id, day));
        foreach (var member in members
            .Where(member => member.EmployeeId == employee && member.From <= day && (member.To is null || member.To > day))
            .OrderByDescending(member => member.Priority).ThenByDescending(member => member.GroupId))
        {
            settings = settings.With(Layer(Group, member.GroupId, day));
        }

        if (!withEmployee) return settings;
        return known[(day, employee, branch)] = settings.With(Layer(Employee, employee, day));
    }

    /// <summary>هل فُعّل في أي نطاق أو تاريخ؟ لتجنب عمل لا يحتاجه أحد.</summary>
    public bool Uses(string key) => versions.Any(version => version.Settings.On(key));

    public AttendanceSettings Layer(string scope, Guid id, DateOnly day) =>
        scopes.TryGetValue((scope, id), out var saved) ? saved.FirstOrDefault(version => version.From <= day)?.Settings ?? new() : new();
}
