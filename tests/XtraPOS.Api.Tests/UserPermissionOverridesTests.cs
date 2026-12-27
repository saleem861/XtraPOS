using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// «صلاحيات» الموظف: «مشاهدة الأرباح» افتراضياً للمدير والمشرف، وتُفعّل أو تُلغى لكل موظف.
/// تحتاج SqlServer__Server أو MSSQL_SA_PASSWORD كما في اختبارات الترحيل الأخرى.
/// </summary>
public sealed class UserPermissionOverridesTests
{
    private const string Database = "XtraPOS_Branch_Test_UserPermissions";
    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly Guid Supervisor = Guid.NewGuid();
    private static readonly Guid Cashier = Guid.NewGuid();

    [Fact]
    public async Task ViewProfit_FollowsRole_AndPerEmployeeToggle()
    {
        if (!await ServerAvailableAsync())
        {
            return;
        }

        await RecreateAsync();
        try
        {
            var connections = Factory();
            await BranchMigrationCommand.ExecuteAsync(connections, new MigrationRunner(connections, NullLogger<MigrationRunner>.Instance), Database, TextWriter.Null, CancellationToken.None);
            await SeedAsync();
            var protection = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
            var endpoints = new SyncEndpointStore(connections, protection, new CentralConnectionFileStore(protection, Path.GetTempPath()), new TestHost());
            var users = new UserAdministrationService(connections, endpoints, new PasswordService(), NullLogger<UserAdministrationService>.Instance);
            await using var db = new BranchDbContext(new DbContextOptionsBuilder<BranchDbContext>().UseSqlServer(Login(Database).ConnectionString).Options);
            var permissions = new PermissionService(db);
            async Task<bool> SeesAsync(Guid user) => EffectivePermissions.CanSeeProfit(await permissions.GetPermissionCodesAsync(user, CancellationToken.None));

            Assert.False(await SeesAsync(Cashier));
            Assert.True(await SeesAsync(Supervisor));
            Assert.True(await SeesAsync(Admin));

            await users.SetPermissionAsync(Admin, Cashier, PermissionCodes.SalesViewProfit, true, CancellationToken.None);
            Assert.True(await SeesAsync(Cashier));
            var row = Assert.Single((await users.GetPermissionsAsync(Cashier, CancellationToken.None))!.Permissions, row => row.PermissionCode == PermissionCodes.SalesViewProfit);
            Assert.True(row.Granted);
            Assert.False(row.RoleDefault);

            await users.SetPermissionAsync(Admin, Cashier, PermissionCodes.SalesViewProfit, false, CancellationToken.None);
            Assert.False(await SeesAsync(Cashier));
            Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM dbo.UserPermissionOverrides WHERE UserID = '{Cashier}';"));

            await users.SetPermissionAsync(Admin, Supervisor, PermissionCodes.SalesViewProfit, false, CancellationToken.None);
            Assert.False(await SeesAsync(Supervisor));
            Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM dbo.UserPermissionOverrides WHERE UserID = '{Supervisor}' AND IsGranted = 0;"));
            Assert.Contains(PermissionCodes.ItemsView, await permissions.GetPermissionCodesAsync(Supervisor, CancellationToken.None));

            await Assert.ThrowsAsync<UserAdministrationException>(() => users.SetPermissionAsync(Admin, Admin, PermissionCodes.SalesViewProfit, false, CancellationToken.None));
            await Assert.ThrowsAsync<UserAdministrationException>(() => users.SetPermissionAsync(Admin, Cashier, PermissionCodes.SystemAdminister, true, CancellationToken.None));
            Assert.True((await users.GetPermissionsAsync(Admin, CancellationToken.None))!.Permissions.All(row => row.Locked));

            // «الرواتب»: للمدير، ولغيره بمنح صريح لكل صلاحية وحدها.
            await users.SetPermissionAsync(Admin, Supervisor, PermissionCodes.PayrollPay, true, CancellationToken.None);
            var codes = await permissions.GetPermissionCodesAsync(Supervisor, CancellationToken.None);
            Assert.Contains(PermissionCodes.PayrollPay, codes);
            Assert.DoesNotContain(PermissionCodes.PayrollApprove, codes);
        }
        finally
        {
            await DropAsync();
        }
    }

    [Fact]
    public void OverrideChanges_ListsOnlyKnownUsersWhoseGrantsDiffer()
    {
        var same = Guid.NewGuid();
        var changed = Guid.NewGuid();
        var removed = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        var central = new[]
        {
            new MirrorOverride(same, PermissionCodes.SalesViewProfit, true),
            new MirrorOverride(changed, PermissionCodes.SalesViewProfit, false),
            new MirrorOverride(unknown, PermissionCodes.SalesViewProfit, true),
        };
        var branch = new[]
        {
            new MirrorOverride(same, PermissionCodes.SalesViewProfit, true),
            new MirrorOverride(changed, PermissionCodes.SalesViewProfit, true),
            new MirrorOverride(removed, PermissionCodes.SalesViewProfit, true),
        };
        var result = BranchUserMirror.OverrideChanges(central, branch, new HashSet<Guid> { same, changed, removed });
        Assert.Equal(new[] { changed, removed }.OrderBy(id => id), result.OrderBy(id => id));
    }

    private static async Task SeedAsync()
    {
        await using var connection = new SqlConnection(Login(Database).ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, FailedLoginCount, CreatedAt) VALUES
                (@admin, N'admin', N'ADMIN', N'مدير', N'x', 1, 0, 0, SYSUTCDATETIME()),
                (@super, N'super', N'SUPER', N'مشرف', N'x', 1, 0, 0, SYSUTCDATETIME()),
                (@cashier, N'cashier', N'CASHIER', N'كاشير', N'x', 1, 0, 0, SYSUTCDATETIME());
            INSERT INTO dbo.UserRoles (UserID, RoleID, AssignedAt)
            SELECT u.UserID, r.RoleID, SYSUTCDATETIME()
            FROM (VALUES (@admin, N'Admin'), (@super, N'Supervisor'), (@cashier, N'User')) AS u (UserID, RoleCode)
            JOIN dbo.Roles AS r ON r.RoleCode = u.RoleCode;
            """,
            connection);
        command.Parameters.AddWithValue("@admin", Admin);
        command.Parameters.AddWithValue("@super", Supervisor);
        command.Parameters.AddWithValue("@cashier", Cashier);
        await command.ExecuteNonQueryAsync();
    }

    private static SqlConnectionFactory Factory() => new(Options.Create(new SqlServerOptions
    {
        Server = Server(),
        Database = TestDatabase.Require(Database),
        User = LoginUser(),
        Password = LoginPassword(),
        ConnectTimeoutSeconds = 30,
    }));

    private static async Task<int> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(Login(Database).ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<bool> ServerAvailableAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SqlServer__Server")))
        {
            return false;
        }

        try
        {
            await using var connection = new SqlConnection(Login("master").ConnectionString);
            await connection.OpenAsync();
            return true;
        }
        catch (SqlException)
        {
            return false;
        }
    }

    private static async Task RecreateAsync()
    {
        await DropAsync();
        await using var connection = new SqlConnection(Login("master").ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"CREATE DATABASE [{TestDatabase.Require(Database)}] COLLATE Arabic_CI_AS;", connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropAsync()
    {
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(Login("master").ConnectionString);
        await connection.OpenAsync();
        var safe = TestDatabase.Require(Database);
        await using var command = new SqlCommand(
            $"""
             IF DB_ID(N'{safe}') IS NOT NULL
             BEGIN
                 ALTER DATABASE [{safe}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                 DROP DATABASE [{safe}];
             END
             """,
            connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
        SqlConnection.ClearAllPools();
    }

    private static SqlConnectionStringBuilder Login(string catalog)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = Server(),
            InitialCatalog = catalog,
            Encrypt = true,
            TrustServerCertificate = true,
            ConnectTimeout = 30,
            ApplicationName = "XtraPOS.Tests",
        };
        if (LoginUser() is { } user)
        {
            builder.UserID = user;
            builder.Password = LoginPassword();
        }
        else
        {
            builder.IntegratedSecurity = true;
        }

        return builder;
    }

    private static string Server() => Environment.GetEnvironmentVariable("SqlServer__Server")?.Trim() is { Length: > 0 } server ? server : "localhost";

    private static string? LoginUser() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD")) ? "sa" : Environment.GetEnvironmentVariable("SqlServer__User");

    private static string? LoginPassword() =>
        Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD") ?? Environment.GetEnvironmentVariable("SqlServer__Password");

    private sealed class TestHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "XtraPOS.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
