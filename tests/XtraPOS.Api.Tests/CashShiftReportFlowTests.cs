using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// تقرير الشيفت على SQL Server محلي (يُتخطى بلا خادم): استلام شيفت، بيع نقدي وبطاقة وآجل، جرد دوري بزيادة،
/// نفقة، ثم إنهاء شيفت بنقص وتبرير يُحفظ بعد الحفظ.
/// </summary>
[Collection("MigrationGate")]
public sealed class CashShiftReportFlowTests
{
    private const string Branch = "XtraPOS_Branch_Test_ShiftReport";

    private static readonly Guid Business = Guid.Parse("10000000-0000-4000-8000-0000000000f1");
    private static readonly Guid BranchId = Guid.Parse("20000000-0000-4000-8000-0000000000f1");
    private static readonly Guid Station = Guid.Parse("30000000-0000-4000-8000-0000000000f1");
    private static readonly Guid Device = Guid.Parse("40000000-0000-4000-8000-0000000000f1");
    private static readonly Guid User = Guid.Parse("50000000-0000-4000-8000-0000000000f1");
    private static readonly Guid Other = Guid.Parse("50000000-0000-4000-8000-0000000000f2");
    private static readonly Guid Coin = Guid.Parse("60000000-0000-4000-8000-0000000000f1");

    private static readonly PosDeviceContext Actor = new(User, "سليم", Business, BranchId, Station, Device);
    private static readonly PosDeviceContext Next = new(Other, "شادي", Business, BranchId, Station, Device);

    [Fact]
    public async Task Shift_end_report_sums_the_shift_from_its_receive_count()
    {
        if (!await ServerAvailableAsync())
        {
            return;
        }

        await RecreateAsync(Branch);
        await ApplyMigrationsAsync(Branch);
        await ExecuteAsync(Branch,
            $"""
             INSERT INTO dbo.Businesses (BusinessID, BusinessName) VALUES ('{Business}', N'شركة');
             INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType) VALUES ('{BranchId}', '{Business}', N'01', N'الفرع', N'Retail');
             INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName) VALUES ('{Station}', '{BranchId}', 1, N'كاونتر');
             INSERT INTO dbo.Devices (DeviceID, BranchID, StationID, DeviceName, DeviceType, RegisteredAt) VALUES ('{Device}', '{BranchId}', '{Station}', N'جهاز', N'POS', SYSUTCDATETIME());
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, FailedLoginCount, CreatedAt) VALUES
                 ('{User}', N'a', N'A', N'سليم', N'x', 1, 0, 0, SYSUTCDATETIME()),
                 ('{Other}', N'b', N'B', N'شادي', N'x', 1, 0, 0, SYSUTCDATETIME());
             DELETE FROM dbo.CashDenominations;
             INSERT INTO dbo.CashDenominations (DenominationID, UnitValue, DisplayName, SortOrder, IsActive) VALUES ('{Coin}', 1, N'شيكل', 1, 1);
             """);

        try
        {
            var factory = Factory(Branch);
            var sessions = new CashSessionService(factory);
            var drawer = new CashDrawerService(factory, null!, sessions);
            var reports = new CashShiftReportService(factory, null!);

            // 1) استلام شيفت: الجرار فارغ (0) والمستلم 0 = مطابق.
            var receive = await SubmitAsync(drawer, Actor, 0, CashDrawerRules.ShiftReceive);
            await Task.Delay(1100);

            // 2) بيع نقدي 100، بطاقة 30، آجل 50 (بلا دفعات).
            var session = await GuidAsync(Branch, "SELECT TOP (1) CashSessionID FROM dbo.POSCashSessions;");
            await ExecuteAsync(Branch,
                $"""
                 ALTER TABLE dbo.Sales NOCHECK CONSTRAINT ALL;
                 DECLARE @cash uniqueidentifier = NEWID(), @card uniqueidentifier = NEWID(), @credit uniqueidentifier = NEWID();
                 INSERT INTO dbo.Sales (SaleID, BusinessID, BranchID, POSStationID, DeviceID, CartID, CashierUserID, SaleNumber, Status, Subtotal, Total, CompletedAt, CashSessionID) VALUES
                     (@cash, '{Business}', '{BranchId}', '{Station}', '{Device}', NEWID(), '{User}', 1, N'Completed', 100, 100, SYSUTCDATETIME(), '{session}'),
                     (@card, '{Business}', '{BranchId}', '{Station}', '{Device}', NEWID(), '{User}', 2, N'Completed', 30, 30, SYSUTCDATETIME(), '{session}'),
                     (@credit, '{Business}', '{BranchId}', '{Station}', '{Device}', NEWID(), '{User}', 3, N'Completed', 50, 50, SYSUTCDATETIME(), '{session}');
                 INSERT INTO dbo.SalePayments (SalePaymentID, SaleID, CashSessionID, BranchID, ClientPaymentKey, PaymentMethodCode, Amount, TenderedAmount, CreatedByUserID) VALUES
                     (NEWID(), @cash, '{session}', '{BranchId}', NEWID(), N'Cash', 100, 100, '{User}'),
                     (NEWID(), @card, '{session}', '{BranchId}', NEWID(), N'Card', 30, NULL, '{User}');
                 """);
            await Task.Delay(1100);

            // 3) جرد دوري: المفترض 100 والمعدود 105 = زيادة 5 (تصبح قيمة الجرار 105).
            var periodic = await SubmitAsync(drawer, Actor, 105, CashDrawerRules.Periodic);
            Assert.Equal("Retry", Read(periodic, "outcome"));
            periodic = await SubmitAsync(drawer, Actor, 105, null, Guid.Parse(Read(periodic, "countId")));
            Assert.Equal("Surplus", Read(periodic, "status"));
            await Task.Delay(1100);

            // 4) نفقة 20 من الجرار.
            await ExecuteAsync(Branch,
                $"""
                 DECLARE @destination uniqueidentifier = (SELECT TOP (1) DestinationID FROM dbo.CashExpenseDestinations);
                 INSERT INTO dbo.CashExpenses (ExpenseID, BusinessID, BranchID, POSStationID, DeviceID, UserID, UserName, CashSessionID, DestinationID, DestinationName, Amount, SpentAt)
                 VALUES (NEWID(), '{Business}', '{BranchId}', '{Station}', '{Device}', '{User}', N'سليم', '{session}', @destination, N'منظفات', 20, SYSUTCDATETIME());
                 """);
            await Task.Delay(1100);

            // 5) إنهاء شيفت: المفترض 85، المعدود 80 مرتين = نقص 5. العد الثاني يحفظ مباشرة.
            var end = await SubmitAsync(drawer, Next, 80, CashDrawerRules.ShiftEnd);
            Assert.Equal("Retry", Read(end, "outcome"));
            var firstEnd = Guid.Parse(Read(end, "countId"));
            end = await SubmitAsync(drawer, Next, 80, CashDrawerRules.Periodic, firstEnd);
            Assert.Equal("Saved", Read(end, "outcome"));
            Assert.Equal("ShiftEnd", Read(end, "countType"));
            var endId = Guid.Parse(Read(end, "countId"));

            // التبرير يُحفظ لاحقاً بزره، للجرد والخطأ معاً، وللموظف نفسه فقط.
            await Assert.ThrowsAsync<CashDrawerException>(() => drawer.JustifyAsync(Actor, endId, "ليس جردي", CancellationToken.None));
            await drawer.JustifyAsync(Next, endId, "أعطيت باقي زائد", CancellationToken.None);
            Assert.Equal(1, await ScalarAsync(Branch, $"SELECT COUNT(*) FROM dbo.EmployeeCashErrors WHERE CountID = '{endId}' AND Justification = N'أعطيت باقي زائد';"));

            // التقرير من العد الأول أو الثاني هو نفسه.
            var report = await reports.ReportAsync(firstEnd, null, CancellationToken.None);
            Assert.Equal(endId, report.CountId);
            Assert.Equal("ShiftReceive", report.StartType);
            Assert.Equal("سليم", report.StartCashier);
            Assert.Equal(0m, report.OpeningAmount);
            Assert.Equal(3, report.SalesCount);
            Assert.Equal(100m, report.CashSales);
            Assert.Equal(30m, report.CardSales);
            Assert.Equal(50m, report.CreditSales);
            Assert.Equal(180m, report.TotalSales);
            Assert.Equal(20m, report.Expenses);
            Assert.Equal(0m, report.Budgets);
            Assert.Single(report.PeriodicCounts);
            Assert.Equal(5m, report.PeriodicSurplus);
            Assert.Equal(85m, report.Expected);
            Assert.Equal(80m, report.Counted);
            Assert.Equal(-5m, report.Difference);
            Assert.Equal("أعطيت باقي زائد", report.Justification);
            // الأوقات مخزّنة UTC وتُرسل بعلامة Z ليعرضها المتصفح بتوقيت فلسطين.
            Assert.Equal(DateTimeKind.Utc, report.CountedAt.Kind);
            Assert.Equal(DateTimeKind.Utc, report.StartAt!.Value.Kind);

            // الموظف لا يرى تقرير غيره؛ الجرد الدوري بلا تقرير.
            await Assert.ThrowsAsync<CashDrawerException>(() => reports.ReportAsync(endId, User, CancellationToken.None));
            await Assert.ThrowsAsync<CashDrawerException>(() => reports.ReportAsync(Guid.Parse(Read(periodic, "countId")), null, CancellationToken.None));

            var handover = await reports.ReportAsync(Guid.Parse(Read(receive, "countId")), User, CancellationToken.None);
            Assert.Equal("ShiftReceive", handover.CountType);
            Assert.Equal(0, handover.SalesCount);

            // المراجعة تفلتر بالنوع.
            var listed = await drawer.ReviewAsync(null, null, null, null, null, null, null, 0, 50, CancellationToken.None, CashDrawerRules.ShiftEnd);
            Assert.Contains("total = 2", listed.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await DropAsync(Branch);
        }
    }

    [Fact]
    public async Task Immediate_cash_of_a_credit_sale_waiting_for_central_is_in_the_drawer()
    {
        if (!await ServerAvailableAsync())
        {
            return;
        }

        const string database = Branch + "_Pending";
        await RecreateAsync(database);
        await ApplyMigrationsAsync(database);
        await ExecuteAsync(database,
            $"""
             INSERT INTO dbo.Businesses (BusinessID, BusinessName) VALUES ('{Business}', N'شركة');
             INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType) VALUES ('{BranchId}', '{Business}', N'01', N'الفرع', N'Retail');
             INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName) VALUES ('{Station}', '{BranchId}', 1, N'كاونتر');
             INSERT INTO dbo.Devices (DeviceID, BranchID, StationID, DeviceName, DeviceType, RegisteredAt) VALUES ('{Device}', '{BranchId}', '{Station}', N'جهاز', N'POS', SYSUTCDATETIME());
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, FailedLoginCount, CreatedAt) VALUES
                 ('{User}', N'a', N'A', N'سليم', N'x', 1, 0, 0, SYSUTCDATETIME());
             """);

        try
        {
            var sessions = new CashSessionService(Factory(database));
            var session = (await sessions.EnsureOpenAsync(Actor, CancellationToken.None)).CashSessionId;

            // بيع آجل 50 بدفعة فورية 10 لم يعتمده المركز بعد (CreditPending)، وبيع نقدي 100 ملغى.
            await ExecuteAsync(database,
                $"""
                 ALTER TABLE dbo.Sales NOCHECK CONSTRAINT ALL;
                 DECLARE @pending uniqueidentifier = NEWID(), @cancelled uniqueidentifier = NEWID();
                 INSERT INTO dbo.Sales (SaleID, BusinessID, BranchID, POSStationID, DeviceID, CartID, CashierUserID, SaleNumber, Status, Subtotal, Total, CashSessionID) VALUES
                     (@pending, '{Business}', '{BranchId}', '{Station}', '{Device}', NEWID(), '{User}', 1, N'CreditPending', 50, 50, '{session}'),
                     (@cancelled, '{Business}', '{BranchId}', '{Station}', '{Device}', NEWID(), '{User}', 2, N'Cancelled', 100, 100, '{session}');
                 INSERT INTO dbo.SalePayments (SalePaymentID, SaleID, CashSessionID, BranchID, ClientPaymentKey, PaymentMethodCode, Amount, TenderedAmount, CreatedByUserID) VALUES
                     (NEWID(), @pending, '{session}', '{BranchId}', NEWID(), N'Cash', 10, 10, '{User}'),
                     (NEWID(), @cancelled, '{session}', '{BranchId}', NEWID(), N'Cash', 100, 100, '{User}');
                 """);

            Assert.Equal(10m, await sessions.PreviewExpectedCashAsync(Actor, CancellationToken.None));
        }
        finally
        {
            await DropAsync(database);
        }
    }

    private static async Task<object> SubmitAsync(CashDrawerService drawer, PosDeviceContext actor, int coins, string? type, Guid? parent = null) =>
        await drawer.SubmitAsync(actor, parent, [(Coin, coins)], null, CancellationToken.None, countType: type);

    private static string Read(object result, string name) =>
        result.GetType().GetProperty(name)!.GetValue(result)!.ToString()!;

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
