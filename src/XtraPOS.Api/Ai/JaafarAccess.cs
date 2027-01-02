using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Ai;

/// <summary>ما ضبطه مدير النظام لموظف. EndsOn آخر يوم يعمل فيه، وفارغ = مفتوحة. FullData: يُجاب عن كل بيانات المحلات كالمدير، لا عن فرعه وحده.</summary>
public sealed record JaafarGrant(bool Enabled, decimal LimitUsd, DateOnly StartsOn, DateOnly? EndsOn, bool CanCommand, bool FullData = false);

/// <summary>موظف في شاشة الإعدادات. State: off أو waiting (لم تبدأ المدة) أو expired أو spent أو active.</summary>
public sealed record JaafarStaffMember(Guid UserId, string Name, string Branches, bool Enabled, decimal? LimitUsd, decimal SpentUsd, DateOnly? StartsOn, DateOnly? EndsOn, bool CanCommand, bool FullData, string State);

/// <summary>
/// «الموظفين المسموح لهم» (قرار المالك 27 ديسمبر 2026): مطفي لكل موظف حتى يفتحه مدير النظام، برصيد شهري ومدة. الترحيل 107.
/// </summary>
public static class JaafarAccess
{
    public static DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SalesInquiryEndpoints.BusinessZone()));

    public static string State(JaafarGrant? grant, decimal spent, DateOnly today) =>
        grant is not { Enabled: true } ? "off"
        : today < grant.StartsOn ? "waiting"
        : today > grant.EndsOn ? "expired"
        : spent >= grant.LimitUsd ? "spent"
        : "active";

    /// <summary>لمن فُتح له جعفر ولا يستطيع أن يسأل الآن؛ null = يستطيع.</summary>
    public static string? Blocked(string state, JaafarGrant? grant) => state switch
    {
        "active" => null,
        "spent" => "خلص رصيدك من جعفر هذا الشهر. يرجع أول الشهر، أو راجع المدير.",
        "expired" => "انتهت مدة جعفر عندك. راجع المدير.",
        "waiting" => $"يبدأ جعفر عندك يوم {grant!.StartsOn:dd/MM/yyyy}.",
        _ => "جعفر غير مفعّل لك. راجع المدير.",
    };

    public static string? Check(JaafarGrant grant, decimal capUsd) =>
        grant.LimitUsd < 0.5m || decimal.Round(grant.LimitUsd, 2) != grant.LimitUsd ? "الرصيد نصف دولار على الأقل، وبخانتين عشريتين على الأكثر."
        : grant.LimitUsd > capUsd ? $"رصيد الموظف أكبر من السقف الشهري ({capUsd:0.##} دولار)."
        : grant.EndsOn < grant.StartsOn ? "آخر يوم قبل أول يوم."
        : null;

    public static async Task<JaafarGrant?> ReadAsync(SqlConnection central, AiCaller caller, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT Enabled, MonthlyLimitUsd, StartsOn, EndsOn, CanCommand, FullData FROM dbo.AiStaffAccess WHERE BusinessID = @business AND UserID = @user;", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.BusinessId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.UserId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetBoolean(0), reader.GetDecimal(1), DateOnly.FromDateTime(reader.GetDateTime(2)), reader.IsDBNull(3) ? null : DateOnly.FromDateTime(reader.GetDateTime(3)), reader.GetBoolean(4), reader.GetBoolean(5))
            : null;
    }

    /// <summary>ما صرفه الموظف على جعفر هذا الشهر.</summary>
    public static async Task<decimal> SpentAsync(SqlConnection central, AiCaller caller, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT ISNULL(SUM(CostUsd), 0) FROM dbo.AiActivityLog WHERE CreatedAt >= @from AND BusinessID = @business AND UserID = @user AND Kind = N'Jaafar';", central);
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = MonthStart();
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.BusinessId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.UserId;
        return Convert.ToDecimal(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>الموظفون النشطون عدا مدير النظام (جعفر له أصلاً)، والمسموح لهم أولاً.</summary>
    public static async Task<List<JaafarStaffMember>> ListAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
             SELECT staff.UserID, staff.DisplayName,
                    ISNULL(STUFF((SELECT N'، ' + branch.BranchName FROM dbo.UserBranchAccess AS theirs JOIN dbo.Branches AS branch ON branch.BranchID = theirs.BranchID
                                  WHERE theirs.UserID = staff.UserID AND theirs.IsActive = 1 AND branch.BusinessID = @business AND branch.IsActive = 1
                                  ORDER BY branch.BranchCode FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), N''),
                    access.Enabled, access.MonthlyLimitUsd, access.StartsOn, access.EndsOn, access.CanCommand, ISNULL(spent.Usd, 0), access.FullData
             FROM dbo.Users AS staff
             LEFT JOIN dbo.AiStaffAccess AS access ON access.UserID = staff.UserID AND access.BusinessID = @business
             LEFT JOIN (SELECT UserID, SUM(CostUsd) AS Usd FROM dbo.AiActivityLog WHERE CreatedAt >= @from AND BusinessID = @business AND Kind = N'Jaafar' GROUP BY UserID) AS spent ON spent.UserID = staff.UserID
             WHERE {Eligible}
             ORDER BY CASE WHEN access.Enabled = 1 THEN 0 ELSE 1 END, staff.DisplayName;
             """,
            central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = MonthStart();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var today = Today();
        var list = new List<JaafarStaffMember>();
        while (await reader.ReadAsync(cancellationToken))
        {
            JaafarGrant? grant = reader.IsDBNull(3) ? null
                : new(reader.GetBoolean(3), reader.GetDecimal(4), DateOnly.FromDateTime(reader.GetDateTime(5)), reader.IsDBNull(6) ? null : DateOnly.FromDateTime(reader.GetDateTime(6)), reader.GetBoolean(7), reader.GetBoolean(9));
            var spent = reader.GetDecimal(8);
            list.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), grant?.Enabled ?? false, grant?.LimitUsd, spent, grant?.StartsOn, grant?.EndsOn, grant?.CanCommand ?? false, grant?.FullData ?? false, State(grant, spent, today)));
        }

        return list;
    }

    /// <summary>false: لا يوجد موظف نشط بهذا المعرّف في المنشأة، أو هو مدير نظام.</summary>
    public static async Task<bool> SaveAsync(SqlConnection central, AiCaller manager, Guid userId, JaafarGrant grant, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
             MERGE dbo.AiStaffAccess WITH (HOLDLOCK) AS target
             USING (SELECT staff.UserID FROM dbo.Users AS staff WHERE staff.UserID = @staff AND {Eligible}) AS source ON target.BusinessID = @business AND target.UserID = source.UserID
             WHEN MATCHED THEN UPDATE SET Enabled = @enabled, MonthlyLimitUsd = @limit, StartsOn = @starts, EndsOn = @ends, CanCommand = @command, FullData = @full, UpdatedAt = SYSUTCDATETIME(), UpdatedByUserID = @manager
             WHEN NOT MATCHED THEN INSERT (BusinessID, UserID, Enabled, MonthlyLimitUsd, StartsOn, EndsOn, CanCommand, FullData, UpdatedByUserID)
                 VALUES (@business, source.UserID, @enabled, @limit, @starts, @ends, @command, @full, @manager);
             """,
            central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = manager.BusinessId;
        command.Parameters.Add("@manager", SqlDbType.UniqueIdentifier).Value = manager.UserId;
        command.Parameters.Add("@staff", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@enabled", SqlDbType.Bit).Value = grant.Enabled;
        command.Parameters.Add("@limit", SqlDbType.Money).Value = grant.LimitUsd;
        command.Parameters.Add("@starts", SqlDbType.Date).Value = grant.StartsOn.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@ends", SqlDbType.Date).Value = grant.EndsOn is { } ends ? ends.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        command.Parameters.Add("@command", SqlDbType.Bit).Value = grant.CanCommand;
        command.Parameters.Add("@full", SqlDbType.Bit).Value = grant.FullData;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public static async Task<string> BranchNameAsync(SqlConnection central, AiCaller caller, Guid branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch AND BusinessID = @business;", central);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.BusinessId;
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? throw new AiAssistantException("الفرع غير موجود على المركز.");
    }

    private const string Eligible =
        $"""
         staff.IsActive = 1
         AND EXISTS (SELECT 1 FROM dbo.UserBranchAccess AS theirs JOIN dbo.Branches AS branch ON branch.BranchID = theirs.BranchID
                     WHERE theirs.UserID = staff.UserID AND theirs.IsActive = 1 AND branch.BusinessID = @business)
         AND NOT EXISTS (SELECT 1 FROM dbo.UserRoles AS held JOIN dbo.Roles AS role ON role.RoleID = held.RoleID WHERE held.UserID = staff.UserID AND role.RoleCode = N'{RoleCodes.Admin}')
         """;

    private static DateTime MonthStart() => AiPricing.MonthStartUtc(DateTime.UtcNow, SalesInquiryEndpoints.BusinessZone());
}
