using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Tests;

/// <summary>
/// قاعدة مركز حقيقية لاختبار «الجهاز التابع بلا قاعدة» (يعمل على المركز مباشرة).
/// تحتاج SQL Server محلياً (MSSQL_SA_PASSWORD أو SqlServer__Server) وإلا تُتخطى الاختبارات.
/// </summary>
internal sealed class FollowerCentralDatabase : IAsyncDisposable
{
    public static readonly Guid Business = Guid.Parse("10000000-0000-4000-8000-0000000000f1");
    public static readonly Guid Branch = Guid.Parse("20000000-0000-4000-8000-0000000000f1");
    public static readonly Guid OtherBranch = Guid.Parse("20000000-0000-4000-8000-0000000000f2");
    public static readonly Guid Device = Guid.Parse("40000000-0000-4000-8000-0000000000f1");
    public static readonly Guid User = Guid.Parse("50000000-0000-4000-8000-0000000000f1");
    public const int PosNumber = 7;

    public string Name { get; }

    private FollowerCentralDatabase(string name) => Name = name;

    public static readonly PosDeviceContext Actor = new(User, "كاشير تابع", Business, Branch, Device, Device);

    public static async Task<FollowerCentralDatabase?> CreateAsync(string suffix)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SqlServer__Server")))
        {
            return null;
        }

        var database = new FollowerCentralDatabase("XtraPOS_Central_Test_Follower" + suffix);
        try
        {
            await using var master = new SqlConnection(Login("master").ConnectionString);
            await master.OpenAsync();
        }
        catch (SqlException)
        {
            return null;
        }

        await database.DropAsync();
        await MasterAsync($"CREATE DATABASE [{database.Name}] COLLATE Arabic_CI_AS;");
        await new CentralMigrationRunner().ApplyAsync(database.ConnectionString, CancellationToken.None);
        await database.ExecuteAsync(
            $"""
             IF NOT EXISTS (SELECT 1 FROM dbo.SystemSettings WHERE SettingKey = N'DatabaseRole')
                 INSERT INTO dbo.SystemSettings (SettingKey, SettingValue) VALUES (N'DatabaseRole', N'Central');
             INSERT INTO dbo.Businesses (BusinessID, BusinessName, IsActive, CreatedAt) VALUES ('{Business}', N'Follower test', 1, SYSUTCDATETIME());
             INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType, IsActive, CreatedAt)
             VALUES ('{Branch}', '{Business}', N'01', N'Shop1', N'Retail', 1, SYSUTCDATETIME()),
                    ('{OtherBranch}', '{Business}', N'02', N'Shop2', N'Retail', 1, SYSUTCDATETIME());
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
             VALUES ('{User}', N'follower', N'FOLLOWER', N'كاشير تابع', N'x', 1, 0, SYSUTCDATETIME());
             -- الأدوار تصل المركز من قاعدة الفرع عند إعداده (SharedDataSync)؛ قاعدة الاختبار تبدأ بلا أدوار.
             IF NOT EXISTS (SELECT 1 FROM dbo.Roles WHERE RoleCode = N'Admin')
                 INSERT INTO dbo.Roles (RoleID, RoleCode, RoleName, IsSystemRole, IsActive, CreatedAt) VALUES (NEWID(), N'Admin', N'مدير', 1, 1, SYSUTCDATETIME());
             INSERT INTO dbo.UserRoles (UserID, RoleID, AssignedAt) SELECT '{User}', RoleID, SYSUTCDATETIME() FROM dbo.Roles WHERE RoleCode = N'Admin';
             INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES ('{User}', '{Branch}', 1, SYSUTCDATETIME()), ('{User}', '{OtherBranch}', 1, SYSUTCDATETIME());
             """);
        await using (var connection = await database.OpenAsync())
        {
            await CentralFollowerRoute.EnsureStationAsync(connection, HostDevice, CancellationToken.None);
        }

        return database;
    }

    public static HostDevice HostDevice => new(
        Device, Business, Branch, PosNumber, "نقطة تابعة 7", "Windows", DateTime.UtcNow, "Shop1", "Retail", "Follower test", null);

    public string ConnectionString => Login(Name).ConnectionString;

    public SqlEndpointSettings Endpoint
    {
        get
        {
            var builder = Login(Name);
            return new SqlEndpointSettings(
                DatabaseRole.Central,
                SqlEndpointSettings.Remote,
                builder.DataSource,
                null,
                null,
                Name,
                string.IsNullOrEmpty(builder.UserID) ? SqlEndpointSettings.Integrated : SqlEndpointSettings.SqlLogin,
                string.IsNullOrEmpty(builder.UserID) ? null : builder.UserID,
                string.IsNullOrEmpty(builder.Password) ? null : builder.Password,
                true,
                true);
        }
    }

    /// <summary>يشغّل الكود كطلب من الجهاز التابع: «قاعدة الفرع» لهذا الطلب هي المركز.</summary>
    public Task<T> AsFollowerAsync<T>(Func<Task<T>> action) => AsFollowerAsync(Branch, PosNumber, action);

    /// <summary>كطلب من جهاز تابع لفرع ونقطة أخرى (مثلاً نقطة الاستلام في الفرع المستلِم).</summary>
    public Task AsPointAsync(Guid branch, int posNumber, Func<Task> action) => AsFollowerAsync<object?>(branch, posNumber, async () =>
    {
        await action();
        return null;
    });

    private async Task<T> AsFollowerAsync<T>(Guid branch, int posNumber, Func<Task<T>> action)
    {
        CentralFollowerRoute.Set(new CentralFollowerRoute(Endpoint, Device, Business, branch, posNumber));
        try
        {
            return await action();
        }
        finally
        {
            CentralFollowerRoute.Set(null);
        }
    }

    public Task AsFollowerAsync(Func<Task> action) => AsFollowerAsync<object?>(async () =>
    {
        await action();
        return null;
    });

    /// <summary>مصنع اتصالات عادي: داخل طلب الجهاز التابع يعيد اتصال المركز.</summary>
    public SqlConnectionFactory Connections => new(Options.Create(new SqlServerOptions
    {
        Server = Login("master").DataSource,
        Database = "XtraPOS_Branch_Test_FollowerUnused",
        User = string.IsNullOrEmpty(Login("master").UserID) ? null : Login("master").UserID,
        Password = string.IsNullOrEmpty(Login("master").Password) ? null : Login("master").Password,
        ConnectTimeoutSeconds = 15,
    }));

    public async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public async Task<int> CountAsync(string sql) => Convert.ToInt32(await ScalarAsync(sql));

    public async ValueTask DisposeAsync() => await DropAsync();

    private async Task DropAsync()
    {
        if (!Name.Contains("_Test_Follower", StringComparison.Ordinal)) throw new InvalidOperationException("Refusing to drop a non-test database.");
        SqlConnection.ClearAllPools();
        await MasterAsync($"IF DB_ID(N'{Name}') IS NOT NULL BEGIN ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]; END");
    }

    private static async Task MasterAsync(string sql)
    {
        await using var connection = new SqlConnection(Login("master").ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    private static SqlConnectionStringBuilder Login(string database)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = Environment.GetEnvironmentVariable("SqlServer__Server")?.Trim() is { Length: > 0 } server ? server : "localhost",
            InitialCatalog = database,
            Encrypt = true,
            TrustServerCertificate = true,
            ConnectTimeout = 15,
            ApplicationName = "XtraPOS.Tests",
        };
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD")))
        {
            builder.UserID = "sa";
            builder.Password = Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD");
        }
        else if (Environment.GetEnvironmentVariable("SqlServer__User")?.Trim() is { Length: > 0 } user)
        {
            builder.UserID = user;
            builder.Password = Environment.GetEnvironmentVariable("SqlServer__Password");
        }
        else
        {
            builder.IntegratedSecurity = true;
        }

        return builder;
    }
}
