namespace XtraPOS.Api.Security;

public sealed record LoginEmployee(string Number, string Name);

public static class LoginEmployeeList
{
    /// <summary>يرتّب الموظفين برقمهم (الأرقام القصيرة أولاً كترتيب عددي) ويختار الاسم الظاهر.</summary>
    public static IReadOnlyList<LoginEmployee> Build(IEnumerable<(string Number, string? DisplayName, string? FullName)> rows)
    {
        return rows
            .Select(row => (Number: row.Number.Trim(), row.DisplayName, row.FullName))
            .Where(row => row.Number.Length > 0)
            .GroupBy(row => row.Number, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select(row => new LoginEmployee(row.Number, Name(row.DisplayName, row.FullName)))
            .OrderBy(item => item.Number.Length)
            .ThenBy(item => item.Number, StringComparer.Ordinal)
            .ToList();
    }

    private static string Name(string? displayName, string? fullName)
    {
        var display = (displayName ?? "").Trim();
        if (display.Length > 0)
        {
            return display;
        }

        return (fullName ?? "").Trim();
    }
}
