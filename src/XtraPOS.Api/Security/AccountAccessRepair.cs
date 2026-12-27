using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Security;

/// <summary>
/// Clears login lockouts, keeps branch access on, and keeps the owner account active.
/// It never writes a password: the password is whatever its owner last saved in the center.
/// Runs on every start, so it must never reactivate an employee whom a manager deactivated.
/// </summary>
public static class AccountAccessRepair
{
    public const string Username = "905017083";

    public const string ClearLockoutsSql =
        """
        IF OBJECT_ID(N'dbo.Users', N'U') IS NOT NULL
            UPDATE dbo.Users
            SET FailedLoginCount = 0,
                LockoutEndAt = NULL
            WHERE FailedLoginCount <> 0 OR LockoutEndAt IS NOT NULL;
        """;

    public const string KeepOwnerActiveSql =
        """
        IF OBJECT_ID(N'dbo.Users', N'U') IS NOT NULL
            UPDATE dbo.Users
            SET IsActive = 1,
                UpdatedAt = SYSUTCDATETIME()
            WHERE IsActive = 0
              AND (NormalizedUsername = @name
                   OR Username = @name
                   OR EmployeeNumber = @name);
        """;

    public const string ActivateAccessSql =
        """
        IF OBJECT_ID(N'dbo.UserBranchAccess', N'U') IS NOT NULL
            UPDATE dbo.UserBranchAccess SET IsActive = 1 WHERE IsActive = 0;
        """;

    public static async Task ApplyAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using (var clearLockouts = new SqlCommand(ClearLockoutsSql, connection, transaction))
        {
            await clearLockouts.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var keepActive = new SqlCommand(KeepOwnerActiveSql, connection, transaction))
        {
            keepActive.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 100).Value = AccountIdentity.NormalizeUsername(Username);
            await keepActive.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var access = new SqlCommand(ActivateAccessSql, connection, transaction))
        {
            await access.ExecuteNonQueryAsync(cancellationToken);
        }

        await BranchAccessGrant.ApplyAsync(connection, transaction, cancellationToken);
    }
}
