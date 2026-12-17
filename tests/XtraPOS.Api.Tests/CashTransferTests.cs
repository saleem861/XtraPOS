using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Operations;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CashTransferRulesTests
{
    [Theory]
    [InlineData(null, null, "أدخل المبلغ مرتين.")]
    [InlineData("100", "90", "المبلغ الأول لا يطابق المبلغ الثاني. تحقق وأعد الإدخال.")]
    [InlineData("0", "0", "المبلغ يجب أن يكون أكبر من صفر.")]
    [InlineData("-5", "-5", "المبلغ يجب أن يكون أكبر من صفر.")]
    [InlineData("10.555", "10.555", "المبلغ بخانتين عشريتين على الأكثر.")]
    [InlineData("1000001", "1000001", "المبلغ أكبر من المسموح في تحويل واحد.")]
    [InlineData("250.50", "250.5", null)]
    public void Amount_must_be_entered_twice_and_match(string? amount, string? confirm, string? expected)
    {
        decimal? first = amount is null ? null : decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        decimal? second = confirm is null ? null : decimal.Parse(confirm, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, CashTransferRules.CheckAmount(first, second));
    }

    [Fact]
    public void Only_a_normal_transfer_can_be_rejected()
    {
        Assert.True(CashTransferRules.CanReject(CashTransferRules.KindTransfer));
        Assert.False(CashTransferRules.CanReject(CashTransferRules.KindReturn));
    }

    [Fact]
    public void Notes_are_trimmed_and_capped()
    {
        Assert.Null(CashTransferRules.CleanNote("   "));
        Assert.Equal("سلفة", CashTransferRules.CleanNote("  سلفة "));
        Assert.Equal(CashTransferRules.MaxNote, CashTransferRules.CleanNote(new string('x', 400))!.Length);
        Assert.StartsWith("إرجاع تحويل مرفوض: ", CashTransferRules.ReturnNote("المبلغ ناقص"));
        Assert.True(CashTransferRules.ReturnNote(new string('x', 400)).Length <= CashTransferRules.MaxNote);
    }

    [Fact]
    public void Sent_cash_leaves_the_drawer_and_accepted_cash_enters_it()
    {
        Assert.Equal(-100m, CashTransferRules.DrawerEffect(sent: 100m, accepted: 0m));
        Assert.Equal(40m, CashTransferRules.DrawerEffect(sent: 10m, accepted: 50m));
    }

    [Fact]
    public void Point_switch_blocks_only_when_explicitly_off()
    {
        Assert.False(CashTransferRules.SwitchOn(false));
        Assert.True(CashTransferRules.SwitchOn(true));
        // غير معروف (المركز قبل الترحيل 081): يبقى التحويل كما كان.
        Assert.True(CashTransferRules.SwitchOn(null));
    }

    [Fact]
    public void Money_points_migration_keeps_existing_points_on_and_new_points_off()
    {
        Assert.Equal("081_CentralCashTransferPoints", XtraPOS.Api.Data.Central.CentralMigrationRunner.CashTransferPointsMigrationId);
        using var stream = typeof(CashTransferRules).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.081_CentralCashTransferPoints.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("DF_CashTransferPoints_CanSend DEFAULT (0)", sql);
        Assert.Contains("DF_CashTransferPoints_CanReceive DEFAULT (0)", sql);
        Assert.Contains("SELECT DISTINCT station.BranchID, station.StationNumber, 1, 1", sql);
    }

    [Fact]
    public void Transfer_operations_do_not_hold_the_head_of_the_branch_queue()
    {
        Assert.Equal(["CashTransferSend", "CashTransferAccept", "CashTransferReject"], CashTransferRules.OperationTypes);
    }
}

/// <summary>
/// تجربة كاملة على SQL Server محلي (تُتخطى بلا خادم): فرع أ يرسل، المركز يستقبل، فرع ب يسحب ويستلم أو يرفض،
/// والمبلغ المرفوض يعود لجرار أ. تحتاج SqlServer__Server أو MSSQL_SA_PASSWORD كما في اختبارات الترحيل الأخرى.
/// </summary>
[Collection("MigrationGate")]
public sealed class CashTransferFlowTests
{
    private const string BranchA = "XtraPOS_Branch_Test_CashTransferA";
    private const string BranchB = "XtraPOS_Branch_Test_CashTransferB";
    private const string Central = "XtraPOS_Branch_Test_CashTransferCentral";

    private static readonly Guid Business = Guid.Parse("10000000-0000-4000-8000-000000000001");
    private static readonly Guid BranchAId = Guid.Parse("20000000-0000-4000-8000-00000000000a");
    private static readonly Guid BranchBId = Guid.Parse("20000000-0000-4000-8000-00000000000b");
    private static readonly Guid StationA = Guid.Parse("30000000-0000-4000-8000-00000000000a");
    private static readonly Guid StationB = Guid.Parse("30000000-0000-4000-8000-00000000000b");
    private static readonly Guid DeviceA = Guid.Parse("40000000-0000-4000-8000-00000000000a");
    private static readonly Guid DeviceB = Guid.Parse("40000000-0000-4000-8000-00000000000b");
    private static readonly Guid UserA = Guid.Parse("50000000-0000-4000-8000-00000000000a");
    private static readonly Guid UserB = Guid.Parse("50000000-0000-4000-8000-00000000000b");

    private static readonly PosDeviceContext ActorA = new(UserA, "كاشير أ", Business, BranchAId, StationA, DeviceA);
    private static readonly PosDeviceContext ActorB = new(UserB, "كاشير ب", Business, BranchBId, StationB, DeviceB);

    [Fact]
    public async Task Send_receive_reject_and_return_keep_both_drawers_right()
    {
        if (!await ServerAvailableAsync())
        {
            return;
        }

        foreach (var name in new[] { BranchA, BranchB, Central })
        {
            await RecreateAsync(name);
            await ApplyMigrationsAsync(name);
            await SeedAsync(name);
        }

        try
        {
            var serviceA = Service(BranchA, centralOnline: true);
            var serviceB = Service(BranchB, centralOnline: true);
            var sessionsA = new CashSessionService(Factory(BranchA));
            var sessionsB = new CashSessionService(Factory(BranchB));

            // 1) فرع أ يرسل 100: يُخصم فوراً ويصل المركز. نفس رقم الطلب لا يخصم مرتين.
            var request = Guid.NewGuid();
            await serviceA.SendAsync(ActorA, request, StationB, 100m, 100m, "تغذية صندوق", CancellationToken.None);
            await serviceA.SendAsync(ActorA, request, StationB, 100m, 100m, "تغذية صندوق", CancellationToken.None);
            Assert.Equal(-100m, await sessionsA.PreviewExpectedCashAsync(ActorA, CancellationToken.None));
            Assert.Equal(1, await ScalarAsync(Central, "SELECT COUNT(*) FROM dbo.CashTransfers WHERE Status = N'Pending';"));
            Assert.Equal(0, await ScalarAsync(BranchA, "SELECT COUNT(*) FROM dbo.BranchOperationLog WHERE Status <> N'Completed';"));

            // 2) فرع ب يسحب ويستلم: يضاف لجراره، ويصل القبول للمركز، وفرع أ يرى «مستلم».
            await serviceB.SummaryAsync(ActorB, CancellationToken.None);
            await serviceB.AcceptAsync(ActorB, request, CancellationToken.None);
            await serviceB.AcceptAsync(ActorB, request, CancellationToken.None);
            Assert.Equal(100m, await sessionsB.PreviewExpectedCashAsync(ActorB, CancellationToken.None));
            Assert.Equal(1, await ScalarAsync(Central, "SELECT COUNT(*) FROM dbo.CashTransfers WHERE Status = N'Accepted';"));
            await serviceA.ListAsync(ActorA, CancellationToken.None);
            Assert.Equal(1, await ScalarAsync(BranchA, "SELECT COUNT(*) FROM dbo.CashTransfers WHERE Status = N'Accepted';"));
            await Assert.ThrowsAsync<CashTransferException>(() => serviceB.RejectAsync(ActorB, request, "خطأ", CancellationToken.None));

            // 3) فرع أ يرسل 40 وفرع ب يرفضه: لا يتغير جرار ب، ويعود تحويل معاكس لأ لا يُرفض.
            var second = Guid.NewGuid();
            await serviceA.SendAsync(ActorA, second, StationB, 40m, 40m, null, CancellationToken.None);
            Assert.Equal(-140m, await sessionsA.PreviewExpectedCashAsync(ActorA, CancellationToken.None));
            await serviceB.SummaryAsync(ActorB, CancellationToken.None);
            await Assert.ThrowsAsync<CashTransferException>(() => serviceB.RejectAsync(ActorB, second, "  ", CancellationToken.None));
            await serviceB.RejectAsync(ActorB, second, "المبلغ ناقص", CancellationToken.None);
            Assert.Equal(100m, await sessionsB.PreviewExpectedCashAsync(ActorB, CancellationToken.None));
            Assert.Equal(1, await ScalarAsync(Central, "SELECT COUNT(*) FROM dbo.CashTransfers WHERE Kind = N'Return' AND Status = N'Pending';"));
            Assert.Equal(1, await ScalarAsync(Central, "SELECT COUNT(*) FROM dbo.CashTransfers WHERE TransferID = '" + second + "' AND Status = N'Rejected';"));

            await serviceA.SummaryAsync(ActorA, CancellationToken.None);
            var returnId = await GuidAsync(BranchA, "SELECT TransferID FROM dbo.CashTransfers WHERE Kind = N'Return';");
            await Assert.ThrowsAsync<CashTransferException>(() => serviceA.RejectAsync(ActorA, returnId, "لا", CancellationToken.None));
            await serviceA.AcceptAsync(ActorA, returnId, CancellationToken.None);
            Assert.Equal(-100m, await sessionsA.PreviewExpectedCashAsync(ActorA, CancellationToken.None));
            Assert.Equal(1, await ScalarAsync(Central, "SELECT COUNT(*) FROM dbo.CashTransfers WHERE Kind = N'Return' AND Status = N'Accepted';"));

            // سجل التدقيق في المركز: أُرسل، استُلم، أُرسل، رُفض، أُرجع، استُلم.
            Assert.Equal(6, await ScalarAsync(Central, "SELECT COUNT(*) FROM dbo.CashTransferEvents;"));

            // 4) المركز غير متاح: الإرسال يُحفظ ويُخصم، والسطر يبقى في السجل خارج رأس الطابور، ثم يُرحَّل.
            var offlineA = Service(BranchA, centralOnline: false);
            var third = Guid.NewGuid();
            await offlineA.SendAsync(ActorA, third, StationB, 5m, 5m, null, CancellationToken.None);
            Assert.Equal(-105m, await sessionsA.PreviewExpectedCashAsync(ActorA, CancellationToken.None));
            await using (var local = await OpenAsync(BranchA))
            {
                Assert.Null(await BranchOperationLog.HeadTypeAsync(local, CancellationToken.None));
                await using var central = await OpenAsync(Central);
                Assert.Equal(1, await CashTransferService.RelayAsync(local, central, CancellationToken.None));
            }

            Assert.Equal(1, await ScalarAsync(Central, "SELECT COUNT(*) FROM dbo.CashTransfers WHERE TransferID = '" + third + "';"));

            // 4ب) فرع جديد بلا أي بيعة: فتح شاشة الجرار ينشر نقطته في المركز فتظهر وجهةً.
            var newBranch = Guid.Parse("20000000-0000-4000-8000-0000000000d4");
            var newStation = Guid.Parse("30000000-0000-4000-8000-0000000000d4");
            var newDevice = Guid.Parse("40000000-0000-4000-8000-0000000000d4");
            await ExecuteAsync(BranchB,
                $"""
                 INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType) VALUES ('{newBranch}', '{Business}', N'04', N'Store', N'Retail');
                 INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName) VALUES ('{newStation}', '{newBranch}', 1, N'كاونتر 1');
                 INSERT INTO dbo.Devices (DeviceID, BranchID, StationID, DeviceName, DeviceType, RegisteredAt) VALUES ('{newDevice}', '{newBranch}', '{newStation}', N'Store PC', N'POS', SYSUTCDATETIME());
                 """);
            Assert.DoesNotContain(await serviceA.DestinationsAsync(ActorA, CancellationToken.None), item => item.ToString()!.Contains(newStation.ToString(), StringComparison.Ordinal));
            await serviceB.SummaryAsync(new PosDeviceContext(UserB, "كاشير ب", Business, newBranch, newStation, newDevice), CancellationToken.None);
            Assert.Contains(await serviceA.DestinationsAsync(ActorA, CancellationToken.None), item => item.ToString()!.Contains(newStation.ToString(), StringComparison.Ordinal));

            // 5) نقطة في فرع جديد لم تُرحّل منه أي عملية: ليست في POSStations المركز، لكنها في سجل نقاط المركز.
            var storeStation = Guid.Parse("30000000-0000-4000-8000-0000000000c3");
            var storeDevice = Guid.Parse("40000000-0000-4000-8000-0000000000c3");
            await ExecuteAsync(Central,
                """
                CREATE TABLE dbo.CentralPosRegistry (PosNumber int NOT NULL PRIMARY KEY, BranchID uniqueidentifier NOT NULL, DeviceID uniqueidentifier NULL, PosName nvarchar(200) NOT NULL, Status nvarchar(20) NOT NULL);
                INSERT INTO dbo.CentralPosRegistry (PosNumber, BranchID, PosName, Status) VALUES (3, '20000000-0000-4000-8000-00000000000b', N'Store', N'Active');
                """);
            await ExecuteAsync(BranchB,
                $"""
                 INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName) VALUES ('{storeStation}', '{BranchBId}', 3, N'Store');
                 INSERT INTO dbo.Devices (DeviceID, BranchID, StationID, DeviceName, DeviceType, RegisteredAt) VALUES ('{storeDevice}', '{BranchBId}', '{storeStation}', N'Store', N'POS', SYSUTCDATETIME());
                 """);
            var destinations = await serviceA.DestinationsAsync(ActorA, CancellationToken.None);
            var storeId = CashTransferRules.PointId(BranchBId, 3);
            Assert.Contains(destinations, item => item.ToString()!.Contains(storeId.ToString(), StringComparison.Ordinal));
            var toStore = Guid.NewGuid();
            await serviceA.SendAsync(ActorA, toStore, storeId, 7m, 7m, null, CancellationToken.None);
            var actorStore = new PosDeviceContext(UserB, "كاشير ب", Business, BranchBId, storeStation, storeDevice);
            var summary = await serviceB.SummaryAsync(actorStore, CancellationToken.None);
            Assert.Contains("incoming = 1", summary.ToString(), StringComparison.Ordinal);
            await serviceB.AcceptAsync(actorStore, toStore, CancellationToken.None);
            Assert.Equal(7m, await new CashSessionService(Factory(BranchB)).PreviewExpectedCashAsync(actorStore, CancellationToken.None));
            await Assert.ThrowsAsync<CashTransferException>(() => serviceB.AcceptAsync(ActorB, toStore, CancellationToken.None));
        }
        finally
        {
            foreach (var name in new[] { BranchA, BranchB, Central })
            {
                await DropAsync(name);
            }
        }
    }

    private static CashTransferService Service(string database, bool centralOnline)
    {
        var factory = Factory(database);
        return new CashTransferService(factory, null!, new CashSessionService(factory))
        {
            CentralOpenerForTests = async cancellationToken =>
            {
                if (!centralOnline) return null;
                var connection = new SqlConnection(Login(Central).ConnectionString);
                await connection.OpenAsync(cancellationToken);
                return connection;
            },
        };
    }

    private static SqlConnectionFactory Factory(string database) => new(Options.Create(new SqlServerOptions
    {
        Server = Server(),
        Database = TestDatabase.Require(database),
        User = LoginUser(),
        Password = LoginPassword(),
        ConnectTimeoutSeconds = 30,
    }));

    private static async Task ApplyMigrationsAsync(string database)
    {
        var connections = Factory(database);
        var migrations = new MigrationRunner(connections, NullLogger<MigrationRunner>.Instance);
        await BranchMigrationCommand.ExecuteAsync(connections, migrations, database, TextWriter.Null, CancellationToken.None);
    }

    private static async Task SeedAsync(string database)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.Businesses (BusinessID, BusinessName) VALUES (@business, N'شركة تجربة');
            INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType) VALUES
                (@branchA, @business, N'01', N'الفرع أ', N'Retail'),
                (@branchB, @business, N'02', N'الفرع ب', N'Retail');
            INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName) VALUES
                (@stationA, @branchA, 1, N'صندوق أ'),
                (@stationB, @branchB, 1, N'صندوق ب');
            INSERT INTO dbo.Devices (DeviceID, BranchID, StationID, DeviceName, DeviceType, RegisteredAt) VALUES
                (@deviceA, @branchA, @stationA, N'جهاز أ', N'POS', SYSUTCDATETIME()),
                (@deviceB, @branchB, @stationB, N'جهاز ب', N'POS', SYSUTCDATETIME());
            INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, FailedLoginCount, CreatedAt) VALUES
                (@userA, N'a', N'A', N'كاشير أ', N'x', 1, 0, 0, SYSUTCDATETIME()),
                (@userB, N'b', N'B', N'كاشير ب', N'x', 1, 0, 0, SYSUTCDATETIME());
            """,
            connection);
        command.Parameters.AddWithValue("@business", Business);
        command.Parameters.AddWithValue("@branchA", BranchAId);
        command.Parameters.AddWithValue("@branchB", BranchBId);
        command.Parameters.AddWithValue("@stationA", StationA);
        command.Parameters.AddWithValue("@stationB", StationB);
        command.Parameters.AddWithValue("@deviceA", DeviceA);
        command.Parameters.AddWithValue("@deviceB", DeviceB);
        command.Parameters.AddWithValue("@userA", UserA);
        command.Parameters.AddWithValue("@userB", UserB);
        await command.ExecuteNonQueryAsync();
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

    private static async Task RecreateAsync(string name)
    {
        await DropAsync(name);
        await using var connection = new SqlConnection(Login("master").ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"CREATE DATABASE [{TestDatabase.Require(name)}] COLLATE Arabic_CI_AS;", connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropAsync(string name)
    {
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(Login("master").ConnectionString);
        await connection.OpenAsync();
        var safe = TestDatabase.Require(name);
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

    private static async Task<SqlConnection> OpenAsync(string database)
    {
        var connection = new SqlConnection(Login(database).ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(string database, string sql)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<Guid> GuidAsync(string database, string sql)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new SqlCommand(sql, connection);
        return (Guid)(await command.ExecuteScalarAsync())!;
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
}
