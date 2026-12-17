using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Sync;

public sealed record MirrorUser(
    Guid UserId,
    string Username,
    string NormalizedUsername,
    string DisplayName,
    string? FullName,
    string? EmployeeNumber,
    string PasswordHash,
    bool IsActive,
    bool MustChangePassword,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    string? RoleCode);

public sealed record MirrorAccess(Guid UserId, Guid BranchId, bool IsActive);

/// <summary>صلاحية فُعّلت أو أُلغيت لموظف وحده (زر «صلاحيات»).</summary>
public sealed record MirrorOverride(Guid UserId, string PermissionCode, bool IsGranted);

public sealed record UserMirrorPlan(
    IReadOnlyList<MirrorUser> Insert,
    IReadOnlyList<MirrorUser> Update,
    IReadOnlyList<(Guid UserId, string RoleCode)> Roles,
    IReadOnlyList<MirrorAccess> AccessInsert,
    IReadOnlyList<MirrorAccess> AccessUpdate,
    IReadOnlyList<Guid> Conflicts)
{
    public bool IsEmpty => Insert.Count == 0 && Update.Count == 0 && Roles.Count == 0 && AccessInsert.Count == 0 && AccessUpdate.Count == 0;
}

/// <summary>
/// الموظفون في المركز هم المرجع: كل فرع ينسخ منه الموظفين وأدوارهم وصلاحيات الفروع في كل سحب.
/// قبل هذا كان الموظف يصل إلى الفرع فقط عند تجهيز الفرع أو عند تعديله من جهاز ذلك الفرع،
/// فمن أُضيف في المركز لاحقاً لا يجده الفرع عند الدخول.
/// لا يلمس عدّاد المحاولات الفاشلة ولا القفل ولا آخر دخول، فهذه خاصة بالفرع.
/// </summary>
public static class BranchUserMirror
{
    private static readonly string[] StandardRoles = [RoleCodes.Admin, RoleCodes.Supervisor, RoleCodes.User];

    public static UserMirrorPlan Plan(
        IReadOnlyList<MirrorUser> central,
        IReadOnlyList<MirrorUser> branch,
        IReadOnlyList<MirrorAccess> centralAccess,
        IReadOnlyList<MirrorAccess> branchAccess,
        IReadOnlyCollection<Guid> branchIds)
    {
        var local = branch.ToDictionary(user => user.UserId);
        var insert = new List<MirrorUser>();
        var update = new List<MirrorUser>();
        var roles = new List<(Guid, string)>();
        var conflicts = new List<Guid>();
        var mirrored = new HashSet<Guid>();
        foreach (var user in central)
        {
            var clash = branch.Any(other =>
                other.UserId != user.UserId
                && (string.Equals(other.NormalizedUsername, user.NormalizedUsername, StringComparison.Ordinal)
                    || (!string.IsNullOrEmpty(user.EmployeeNumber)
                        && string.Equals(other.EmployeeNumber, user.EmployeeNumber, StringComparison.Ordinal))));
            local.TryGetValue(user.UserId, out var existing);
            if (clash)
            {
                conflicts.Add(user.UserId);
                if (existing is null)
                {
                    continue;
                }
            }
            else if (existing is null)
            {
                insert.Add(user);
            }
            else if (!SameIdentity(existing, user))
            {
                update.Add(user);
            }

            mirrored.Add(user.UserId);
            if (user.RoleCode is { } role
                && StandardRoles.Contains(role, StringComparer.Ordinal)
                && !string.Equals(existing?.RoleCode, role, StringComparison.Ordinal))
            {
                roles.Add((user.UserId, role));
            }
        }

        var localAccess = branchAccess.ToDictionary(item => (item.UserId, item.BranchId));
        var accessInsert = new List<MirrorAccess>();
        var accessUpdate = new List<MirrorAccess>();
        var knownUsers = new HashSet<Guid>(branch.Select(user => user.UserId).Concat(mirrored));
        foreach (var access in centralAccess)
        {
            if (!knownUsers.Contains(access.UserId) || !branchIds.Contains(access.BranchId))
            {
                continue;
            }

            if (!localAccess.TryGetValue((access.UserId, access.BranchId), out var current))
            {
                accessInsert.Add(access);
            }
            else if (current.IsActive != access.IsActive)
            {
                accessUpdate.Add(access);
            }
        }

        return new UserMirrorPlan(insert, update, roles, accessInsert, accessUpdate, conflicts);
    }

    private static bool SameIdentity(MirrorUser left, MirrorUser right) =>
        string.Equals(left.Username, right.Username, StringComparison.Ordinal)
        && string.Equals(left.NormalizedUsername, right.NormalizedUsername, StringComparison.Ordinal)
        && string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal)
        && string.Equals(left.FullName, right.FullName, StringComparison.Ordinal)
        && string.Equals(left.EmployeeNumber, right.EmployeeNumber, StringComparison.Ordinal)
        && string.Equals(left.PasswordHash, right.PasswordHash, StringComparison.Ordinal)
        && left.IsActive == right.IsActive
        && left.MustChangePassword == right.MustChangePassword;

    public static string UsersSql(string prefix) =>
        $"""
        SELECT u.UserID, u.Username, u.NormalizedUsername, u.DisplayName, u.FullName, u.EmployeeNumber, u.PasswordHash,
               u.IsActive, u.MustChangePassword, u.CreatedAt, u.UpdatedAt, role.RoleCode
        FROM {prefix}Users AS u
        OUTER APPLY (
            SELECT TOP (1) r.RoleCode
            FROM {prefix}UserRoles AS ur
            INNER JOIN {prefix}Roles AS r ON r.RoleID = ur.RoleID
            WHERE ur.UserID = u.UserID AND r.RoleCode IN (N'Admin', N'Supervisor', N'User')
            ORDER BY CASE r.RoleCode WHEN N'Admin' THEN 0 WHEN N'Supervisor' THEN 1 ELSE 2 END, ur.AssignedAt
        ) AS role;
        """;

    public static string AccessSql(string prefix) =>
        $"SELECT UserID, BranchID, IsActive FROM {prefix}UserBranchAccess;";

    /// <summary>
    /// <paramref name="centralPrefix"/> هو "[XtraPOS_Central].dbo." حين يقرأ الفرع المركز على نفس الخادم،
    /// أو "dbo." مع <paramref name="central"/> اتصالاً مستقلاً بالمركز.
    /// </summary>
    public static async Task<UserMirrorPlan> MirrorAsync(
        SqlConnection central,
        string centralPrefix,
        SqlConnection branch,
        CancellationToken cancellationToken)
    {
        var centralUsers = await ReadUsersAsync(central, UsersSql(centralPrefix), cancellationToken);
        var centralAccess = await ReadAccessAsync(central, AccessSql(centralPrefix), cancellationToken);
        var branchUsers = await ReadUsersAsync(branch, UsersSql("dbo."), cancellationToken);
        var branchAccess = await ReadAccessAsync(branch, AccessSql("dbo."), cancellationToken);
        var branchIds = new HashSet<Guid>();
        await using (var command = new SqlCommand("SELECT BranchID FROM dbo.Branches;", branch))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                branchIds.Add(reader.GetGuid(0));
            }
        }

        var plan = Plan(centralUsers, branchUsers, centralAccess, branchAccess, branchIds);
        var centralOverrides = await ReadOverridesAsync(central, centralPrefix, null, cancellationToken);
        var branchOverrides = centralOverrides is null ? null : await ReadOverridesAsync(branch, "dbo.", null, cancellationToken);
        var known = new HashSet<Guid>(branchUsers.Select(user => user.UserId).Concat(plan.Insert.Select(user => user.UserId)));
        var overrideUsers = centralOverrides is null || branchOverrides is null
            ? []
            : OverrideChanges(centralOverrides, branchOverrides, known);
        if (plan.IsEmpty && overrideUsers.Count == 0)
        {
            return plan;
        }

        await using var transaction = (SqlTransaction)await branch.BeginTransactionAsync(cancellationToken);
        foreach (var user in plan.Insert)
        {
            await WriteUserAsync(branch, transaction, user, insert: true, cancellationToken);
        }

        foreach (var user in plan.Update)
        {
            await WriteUserAsync(branch, transaction, user, insert: false, cancellationToken);
        }

        foreach (var (userId, roleCode) in plan.Roles)
        {
            await using var command = new SqlCommand(
                """
                IF EXISTS (SELECT 1 FROM dbo.Roles WHERE RoleCode = @role)
                BEGIN
                    DELETE ur
                    FROM dbo.UserRoles AS ur
                    INNER JOIN dbo.Roles AS r ON r.RoleID = ur.RoleID
                    WHERE ur.UserID = @id AND r.RoleCode IN (N'Admin', N'Supervisor', N'User') AND r.RoleCode <> @role;

                    INSERT INTO dbo.UserRoles (UserID, RoleID, AssignedAt)
                    SELECT @id, r.RoleID, SYSUTCDATETIME()
                    FROM dbo.Roles AS r
                    WHERE r.RoleCode = @role
                      AND NOT EXISTS (SELECT 1 FROM dbo.UserRoles AS existing WHERE existing.UserID = @id AND existing.RoleID = r.RoleID);
                END
                """,
                branch,
                transaction);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = userId;
            command.Parameters.Add("@role", SqlDbType.NVarChar, 50).Value = roleCode;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var access in plan.AccessInsert.Concat(plan.AccessUpdate))
        {
            await using var command = new SqlCommand(
                """
                IF EXISTS (SELECT 1 FROM dbo.UserBranchAccess WHERE UserID = @user AND BranchID = @branch)
                    UPDATE dbo.UserBranchAccess SET IsActive = @active WHERE UserID = @user AND BranchID = @branch;
                ELSE
                    INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt)
                    VALUES (@user, @branch, @active, SYSUTCDATETIME());
                """,
                branch,
                transaction);
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = access.UserId;
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = access.BranchId;
            command.Parameters.Add("@active", SqlDbType.Bit).Value = access.IsActive;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (overrideUsers.Count > 0)
        {
            await ReplaceOverridesAsync(branch, transaction, overrideUsers, centralOverrides!, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return plan;
    }

    /// <summary>الموظفون الذين تختلف صلاحياتهم الخاصة بين المركز والفرع (من يعرفهم الفرع فقط).</summary>
    public static IReadOnlyList<Guid> OverrideChanges(
        IReadOnlyList<MirrorOverride> central,
        IReadOnlyList<MirrorOverride> branch,
        IReadOnlySet<Guid> knownUsers)
    {
        static Dictionary<Guid, HashSet<(string, bool)>> Group(IEnumerable<MirrorOverride> rows) =>
            rows.GroupBy(row => row.UserId).ToDictionary(group => group.Key, group => group.Select(row => (row.PermissionCode, row.IsGranted)).ToHashSet());

        var left = Group(central);
        var right = Group(branch);
        return left.Keys.Concat(right.Keys)
            .Distinct()
            .Where(knownUsers.Contains)
            .Where(user =>
            {
                var a = left.GetValueOrDefault(user) ?? [];
                var b = right.GetValueOrDefault(user) ?? [];
                return !a.SetEquals(b);
            })
            .ToArray();
    }

    /// <summary>null حين لا يوجد الجدول بعد (قاعدة لم تُرحَّل).</summary>
    public static async Task<List<MirrorOverride>?> ReadOverridesAsync(SqlConnection connection, string prefix, Guid? userId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            IF OBJECT_ID(N'{prefix}UserPermissionOverrides', N'U') IS NULL
                SELECT CAST(0 AS bit);
            ELSE
            BEGIN
                SELECT CAST(1 AS bit);
                SELECT UserID, PermissionCode, IsGranted FROM {prefix}UserPermissionOverrides WHERE @user IS NULL OR UserID = @user;
            END
            """,
            connection);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = (object?)userId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || !reader.GetBoolean(0))
        {
            return null;
        }

        var rows = new List<MirrorOverride>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new MirrorOverride(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2)));
        }

        return rows;
    }

    /// <summary>يستبدل صلاحيات هؤلاء الموظفين الخاصة على الفرع بنسخة المركز. لا شيء إن لم يُرحَّل الفرع بعد.</summary>
    public static async Task ReplaceOverridesAsync(
        SqlConnection branch,
        SqlTransaction transaction,
        IReadOnlyCollection<Guid> userIds,
        IReadOnlyList<MirrorOverride> central,
        CancellationToken cancellationToken)
    {
        foreach (var userId in userIds)
        {
            await using (var delete = new SqlCommand(
                """
                IF OBJECT_ID(N'dbo.UserPermissionOverrides', N'U') IS NOT NULL
                    DELETE FROM dbo.UserPermissionOverrides WHERE UserID = @user;
                """,
                branch,
                transaction))
            {
                delete.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var row in central.Where(row => row.UserId == userId))
            {
                await using var insert = new SqlCommand(
                    """
                    IF OBJECT_ID(N'dbo.UserPermissionOverrides', N'U') IS NOT NULL
                       AND EXISTS (SELECT 1 FROM dbo.Users WHERE UserID = @user)
                        INSERT INTO dbo.UserPermissionOverrides (UserID, PermissionCode, IsGranted, UpdatedAt)
                        VALUES (@user, @code, @granted, SYSUTCDATETIME());
                    """,
                    branch,
                    transaction);
                insert.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = row.UserId;
                insert.Parameters.Add("@code", SqlDbType.NVarChar, 100).Value = row.PermissionCode;
                insert.Parameters.Add("@granted", SqlDbType.Bit).Value = row.IsGranted;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static async Task WriteUserAsync(
        SqlConnection branch,
        SqlTransaction transaction,
        MirrorUser user,
        bool insert,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            insert
                ? """
                  INSERT INTO dbo.Users
                      (UserID, Username, NormalizedUsername, DisplayName, FullName, EmployeeNumber, PasswordHash, IsActive, MustChangePassword, FailedLoginCount, CreatedAt, UpdatedAt)
                  VALUES
                      (@id, @username, @normalized, @display, @fullName, @employeeNumber, @hash, @active, @mustChange, 0, @created, @updated);
                  """
                : """
                  UPDATE dbo.Users
                  SET Username = @username,
                      NormalizedUsername = @normalized,
                      DisplayName = @display,
                      FullName = @fullName,
                      EmployeeNumber = @employeeNumber,
                      PasswordHash = @hash,
                      IsActive = @active,
                      MustChangePassword = @mustChange,
                      UpdatedAt = @updated
                  WHERE UserID = @id;
                  """,
            branch,
            transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = user.UserId;
        command.Parameters.Add("@username", SqlDbType.NVarChar, 100).Value = user.Username;
        command.Parameters.Add("@normalized", SqlDbType.NVarChar, 100).Value = user.NormalizedUsername;
        command.Parameters.Add("@display", SqlDbType.NVarChar, 150).Value = user.DisplayName;
        command.Parameters.Add("@fullName", SqlDbType.NVarChar, 300).Value = (object?)user.FullName ?? DBNull.Value;
        command.Parameters.Add("@employeeNumber", SqlDbType.NVarChar, 50).Value = (object?)user.EmployeeNumber ?? DBNull.Value;
        command.Parameters.Add("@hash", SqlDbType.NVarChar, -1).Value = user.PasswordHash;
        command.Parameters.Add("@active", SqlDbType.Bit).Value = user.IsActive;
        command.Parameters.Add("@mustChange", SqlDbType.Bit).Value = user.MustChangePassword;
        command.Parameters.Add("@created", SqlDbType.DateTime2).Value = user.CreatedAt;
        command.Parameters.Add("@updated", SqlDbType.DateTime2).Value = (object?)user.UpdatedAt ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<MirrorUser>> ReadUsersAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var users = new List<MirrorUser>();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(new MirrorUser(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.GetBoolean(7),
                reader.GetBoolean(8),
                reader.GetDateTime(9),
                reader.IsDBNull(10) ? null : reader.GetDateTime(10),
                reader.IsDBNull(11) ? null : reader.GetString(11)));
        }

        return users;
    }

    private static async Task<List<MirrorAccess>> ReadAccessAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var rows = new List<MirrorAccess>();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new MirrorAccess(reader.GetGuid(0), reader.GetGuid(1), reader.GetBoolean(2)));
        }

        return rows;
    }
}
