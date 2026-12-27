using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Payroll;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«الرواتب والمستحقات» كاملة من جهاز تابع على مركز حقيقي: اعتماد، دفع من الجرار، سلفة، نقص جرار، توقيع. تحتاج SQL Server وإلا تُتخطى.</summary>
[Collection("MigrationGate")]
public sealed class PayrollFlowTests
{
    private static readonly Guid Manager = Guid.Parse("50000000-0000-4000-8000-0000000000a1");
    private static readonly PosDeviceContext Employee = FollowerCentralDatabase.Actor;
    private static readonly PosDeviceContext ManagerActor = Employee with { UserId = Manager, DisplayName = "المدير" };
    private static DateOnly Today => AttendanceRules.LocalDay(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Hebron"));

    private sealed class Desk : IAsyncDisposable
    {
        public required FollowerCentralDatabase Central { get; init; }
        public required PayrollService Payroll { get; init; }
        public required CashExpenseService Expenses { get; init; }
        public required CashExpenseReviewService Review { get; init; }
        public required CashSessionService Sessions { get; init; }
        public required EmployeeCashErrorService Errors { get; init; }
        public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public byte[] Credential { get; } = RandomNumberGenerator.GetBytes(16);

        public Task<JsonElement> RunAsync(Func<Desk, Task<object>> action) => Central.AsFollowerAsync(async () =>
            JsonDocument.Parse(JsonSerializer.Serialize(await action(this), new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement.Clone());

        public async Task<int> FailsAsync(Func<Desk, Task<object>> action) => (await Assert.ThrowsAnyAsync<AttendanceException>(() => RunAsync(action))).StatusCode;

        public Task<JsonElement> AccountAsync() => RunAsync(desk => desk.Payroll.AccountAsync(ManagerActor, Employee.UserId, null, false, default));

        public Task<JsonElement> ApproveAsync(decimal net, Guid? key = null, DateOnly? through = null) =>
            RunAsync(desk => desk.Payroll.ApproveAsync(ManagerActor, new(key ?? Guid.NewGuid(), Employee.UserId, through, net, null), default));

        public Task<JsonElement> PayAsync(decimal amount, Guid? key = null, string method = "Cash", string kind = "Wage", bool transferred = false) =>
            RunAsync(desk => desk.Payroll.PayAsync(ManagerActor, new(key ?? Guid.NewGuid(), Employee.UserId, amount, method, kind, Transferred: transferred), default));

        public async Task<decimal> DrawerAsync() => await Central.AsFollowerAsync(() => Sessions.PreviewExpectedCashAsync(ManagerActor, default)) ?? 0m;

        public IReadOnlyList<PayrollService.SigningKey> Keys
        {
            get
            {
                var point = Key.ExportParameters(false).Q;
                return [new(Credential, point.X!, point.Y!)];
            }
        }

        public Task<JsonElement> ChallengeAsync(Guid document, PosDeviceContext? actor = null) =>
            RunAsync(desk => desk.Payroll.ChallengeAsync(actor ?? Employee, document, Keys, PasskeyCeremonyTests.RpId, default));

        public PayrollService.SignRequest Assertion(string challenge, ECDsa? key = null, byte flags = 0x05, string? origin = null)
        {
            var auth = PasskeyCeremonyTests.Authenticator(flags);
            var client = PasskeyCeremonyTests.Client("webauthn.get", PasskeyCeremony.Decode(challenge));
            if (origin is not null) client = client.Replace(PasskeyCeremonyTests.Origins.Single(), origin);
            return new(challenge, PasskeyCeremony.Encode(Credential), PasskeyCeremony.Encode(Encoding.UTF8.GetBytes(client)), PasskeyCeremony.Encode(auth), PasskeyCeremony.Encode(PasskeyCeremonyTests.Sign(key ?? Key, auth, client)));
        }

        public Func<Desk, Task<object>> Sign(Guid document, PayrollService.SignRequest request, PosDeviceContext? actor = null) =>
            desk => desk.Payroll.SignAsync(actor ?? Employee, document, request, Keys, PasskeyCeremonyTests.RpId, PasskeyCeremonyTests.Origins, default);

        public ValueTask DisposeAsync() => Central.DisposeAsync();
    }

    /// <param name="daily">أجر يومي وعدد أيام عمل مكتملة قبل اليوم.</param>
    private static async Task<Desk?> OpenAsync(string name, decimal daily = 150m, int days = 3)
    {
        var central = await FollowerCentralDatabase.CreateAsync(name);
        if (central is null) return null;
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
             VALUES ('{Manager}', N'mgr', N'MGR', N'المدير', N'x', 1, 0, SYSUTCDATETIME());
             INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES ('{Manager}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME());
             """);
        var endpoints = FollowerCentralFlowTests.Endpoints(central);
        var attendance = new AttendanceService(central.Connections, endpoints, NullLogger<AttendanceService>.Instance);
        var sessions = new CashSessionService(central.Connections);
        var expenses = new CashExpenseService(central.Connections, endpoints, sessions);
        var review = new CashExpenseReviewService(central.Connections, endpoints, expenses);
        var payroll = new PayrollService(attendance, expenses, review, sessions, NullLogger<PayrollService>.Instance);
        var desk = new Desk
        {
            Central = central, Payroll = payroll, Expenses = expenses, Review = review, Sessions = sessions,
            Errors = new EmployeeCashErrorService(central.Connections, endpoints, payroll, NullLogger<EmployeeCashErrorService>.Instance),
        };
        var start = Today.AddDays(-days);
        await desk.RunAsync(_ => attendance.SavePayAsync(ManagerActor, true, Employee.UserId, new("Daily", daily, start), default));
        for (var index = 0; index < days; index++)
        {
            await central.AsFollowerAsync(() => attendance.PunchAsync(Employee, new("in", Guid.NewGuid(), null, null, null), default));
            await central.AsFollowerAsync(() => attendance.PunchAsync(Employee, new("out", Guid.NewGuid(), null, null, null), default));
            await central.ExecuteAsync(
                $"""
                 UPDATE dbo.StaffAttendance SET WorkDate = '{start.AddDays(index):yyyy-MM-dd}', InAt = '{start.AddDays(index):yyyy-MM-dd} 08:00', OutAt = '{start.AddDays(index):yyyy-MM-dd} 16:00',
                     OriginalIn = '{start.AddDays(index):yyyy-MM-dd} 08:00', OriginalOut = '{start.AddDays(index):yyyy-MM-dd} 16:00' WHERE WorkDate = '{Today:yyyy-MM-dd}';
                 """);
        }

        await desk.RunAsync(target => target.Payroll.SaveSettingsAsync(ManagerActor, new() { StartDate = start }, default));
        return desk;
    }

    private static decimal Money(JsonElement element, string name) => element.GetProperty(name).GetDecimal();

    [Fact]
    public async Task Approving_and_paying_in_parts_touches_the_drawer_once_per_payment()
    {
        if (await OpenAsync("PayrollPay") is not { } desk) return;
        await using var _ = desk;
        var current = await desk.RunAsync(target => target.Payroll.CurrentAsync(ManagerActor, null, default));
        var person = Assert.Single(current.GetProperty("people").EnumerateArray());
        Assert.Equal(450m, Money(person.GetProperty("draft"), "net"));

        // قبل الاعتماد لا شيء يُدفع، ولا أحد يعتمد لنفسه، ومبلغ تغيّر منذ عرضه لا يُعتمد.
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.PayAsync(ManagerActor, new(Guid.NewGuid(), Employee.UserId, 10m, "Cash"), default)));
        Assert.Equal(403, await desk.FailsAsync(target => target.Payroll.ApproveAsync(Employee, new(Guid.NewGuid(), Employee.UserId, null, 450m, null), default)));
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.ApproveAsync(ManagerActor, new(Guid.NewGuid(), Employee.UserId, null, 400m, null), default)));

        var key = Guid.NewGuid();
        await desk.ApproveAsync(450m, key);
        Assert.True((await desk.ApproveAsync(450m, key)).GetProperty("replay").GetBoolean());
        // المدة نفسها من جديد: لا شيء.
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.ApproveAsync(ManagerActor, new(Guid.NewGuid(), Employee.UserId, null, 0m, null), default)));

        var before = await desk.DrawerAsync();
        var payment = Guid.NewGuid();
        await desk.PayAsync(150m, payment);
        var again = await desk.PayAsync(150m, payment);
        Assert.Equal("Confirmed", again.GetProperty("payment").GetProperty("status").GetString());
        Assert.Equal(before - 150m, await desk.DrawerAsync());
        Assert.Equal(300m, Money((await desk.AccountAsync()).GetProperty("person"), "unpaid"));
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.PayAsync(ManagerActor, new(Guid.NewGuid(), Employee.UserId, 300.01m, "Cash"), default)));

        // دفعتان معاً بكل المتبقي: واحدة فقط تنجح.
        var race = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try { await desk.PayAsync(300m); return true; }
            catch (PayrollException) { return false; }
        }));
        Assert.Single(race, ok => ok);
        Assert.Equal(before - 450m, await desk.DrawerAsync());
        var account = await desk.AccountAsync();
        Assert.Equal(0m, Money(account.GetProperty("person"), "unpaid"));

        // سند الدفعة بمبلغها هي.
        var receipt = account.GetProperty("payments").EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == payment).GetProperty("documentId").GetGuid();
        var document = await desk.RunAsync(target => target.Payroll.ReadDocumentAsync(Employee, receipt, true, default));
        Assert.Equal(150m, Money(document.GetProperty("content"), "amount"));
        Assert.Equal(300m, Money(document.GetProperty("content").GetProperty("covers")[0], "remaining"));
        Assert.Contains("150.00 ₪", document.GetProperty("content").GetProperty("ackText").GetString());

        // لا يظهر مبلغ الموظف في مراجعة النفقات، ولا يُعكس من هناك.
        Assert.Equal(409, (await Assert.ThrowsAsync<CashExpenseException>(() => desk.RunAsync(target => target.Review.ReverseAsync(ManagerActor, true, payment, "x", default)))).StatusCode);

        var reversed = await desk.RunAsync(target => target.Payroll.ReverseAsync(ManagerActor, payment, new("دُفعت بالخطأ"), default));
        Assert.Equal(JsonValueKind.Null, reversed.GetProperty("warning").ValueKind);
        await desk.RunAsync(target => target.Payroll.ReverseAsync(ManagerActor, payment, new("مرة ثانية"), default));
        Assert.Equal(before - 300m, await desk.DrawerAsync());
        Assert.Equal(150m, Money((await desk.AccountAsync()).GetProperty("person"), "unpaid"));
        Assert.Equal(1, await desk.Central.CountAsync($"SELECT COUNT(*) FROM dbo.PayrollPayments WHERE PaymentID = '{payment}' AND Status = N'Reversed';"));
        Assert.Equal(409, await desk.FailsAsync(desk.Sign(receipt, new("x", "x", "x", "x", "x"))));
    }

    [Fact]
    public async Task A_bank_transfer_is_paid_only_when_confirmed()
    {
        if (await OpenAsync("PayrollBank") is not { } desk) return;
        await using var _ = desk;
        await desk.ApproveAsync(450m);
        var before = await desk.DrawerAsync();
        var key = Guid.NewGuid();
        var pending = (await desk.PayAsync(450m, key, "Bank")).GetProperty("payment");
        Assert.Equal(("Pending", JsonValueKind.Null), (pending.GetProperty("status").GetString(), pending.GetProperty("documentId").ValueKind));
        // المبلغ محجوز، فلا يُدفع مرة أخرى نقداً.
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.PayAsync(ManagerActor, new(Guid.NewGuid(), Employee.UserId, 450m, "Cash"), default)));
        var done = (await desk.RunAsync(target => target.Payroll.ConfirmAsync(ManagerActor, key, "TR-77", default))).GetProperty("payment");
        Assert.Equal(("Confirmed", "TR-77", "Pending"), (done.GetProperty("status").GetString(), done.GetProperty("reference").GetString(), done.GetProperty("ack").GetString()));
        Assert.Equal(before, await desk.DrawerAsync());
    }

    [Fact]
    public async Task An_advance_is_repaid_from_the_slip_without_a_second_cash_move()
    {
        if (await OpenAsync("PayrollAdvance") is not { } desk) return;
        await using var _ = desk;
        var before = await desk.DrawerAsync();
        async Task<object> SpendAsync(Desk target, PosDeviceContext actor, Guid id, Guid destination, decimal amount, Guid? employee) =>
            await target.Expenses.AddExpenseAsync(actor, id, destination, amount, null, true, employee, default);
        // من شاشة «النفقات»: السلفة لموظف محدد، ولا أحد يصرفها لنفسه.
        await Assert.ThrowsAsync<CashExpenseException>(() => desk.RunAsync(target => SpendAsync(target, ManagerActor, Guid.NewGuid(), CashExpenseService.SalaryAdvanceDestinationId, 100m, null)));
        await Assert.ThrowsAsync<CashExpenseException>(() => desk.RunAsync(target => SpendAsync(target, Employee, Guid.NewGuid(), CashExpenseService.SalaryAdvanceDestinationId, 100m, Employee.UserId)));
        Guid advance = Guid.NewGuid(), bonus = Guid.NewGuid();
        await desk.RunAsync(target => SpendAsync(target, ManagerActor, advance, CashExpenseService.SalaryAdvanceDestinationId, 100m, Employee.UserId));
        await desk.RunAsync(target => SpendAsync(target, ManagerActor, bonus, CashExpenseService.BonusDestinationId, 40m, Employee.UserId));
        Assert.Equal(before - 140m, await desk.DrawerAsync());

        var account = await desk.AccountAsync();
        Assert.Equal((100m, 350m), (Money(account.GetProperty("person"), "advances"), Money(account.GetProperty("person").GetProperty("draft"), "net")));
        // قسط 60 ثم الباقي في القسيمة التالية.
        await desk.RunAsync(target => target.Payroll.PlanAdvanceAsync(ManagerActor, advance, new(60m, null, null), default));
        await desk.ApproveAsync(390m);
        account = await desk.AccountAsync();
        Assert.Equal((40m, 390m), (Money(account.GetProperty("person"), "advances"), Money(account.GetProperty("person"), "unpaid")));
        Assert.Equal(before - 140m, await desk.DrawerAsync());
        // المكافأة صُرفت مباشرة: لها سند ولا تُضاف للمستحق مرة ثانية.
        Assert.Equal(2, account.GetProperty("payments").GetArrayLength());
        Assert.All(account.GetProperty("payments").EnumerateArray(), row => Assert.Equal("Pending", row.GetProperty("ack").GetString()));

        // عكس المكافأة من «النفقات» يصل حساب الموظف.
        await desk.RunAsync(target => target.Review.ReverseAsync(ManagerActor, true, bonus, "خطأ", default));
        account = await desk.AccountAsync();
        Assert.Equal("Reversed", account.GetProperty("payments").EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == bonus).GetProperty("status").GetString());
        // سُدّد منها جزء: لا تُعكس من الرواتب.
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.ReverseAsync(ManagerActor, advance, new("خطأ"), default)));
    }

    [Fact]
    public async Task A_drawer_shortage_closes_only_when_a_slip_has_deducted_it()
    {
        if (await OpenAsync("PayrollShortage") is not { } desk) return;
        await using var _ = desk;
        var error = Guid.NewGuid();
        await desk.Central.ExecuteAsync(
            $"""
             ALTER TABLE dbo.EmployeeCashErrors NOCHECK CONSTRAINT ALL;
             INSERT INTO dbo.EmployeeCashErrors (ErrorID, BusinessID, BranchID, POSStationID, UserID, CountID, Amount, ErrorType, Justification)
             VALUES ('{error}', '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.Branch}', NEWID(), '{Employee.UserId}', NEWID(), 35, N'Shortage', N'x');
             """);
        CashErrorActionRequest request = new("Settle", Employee.UserId, [error], "Payroll", null, null);
        await desk.RunAsync(target => target.Errors.SaveActionAsync(ManagerActor, true, request, default));
        async Task<JsonElement> ErrorAsync() =>
            (await desk.RunAsync(target => target.Errors.ListAsync(ManagerActor, true, new(DateTime.MinValue, DateTime.MaxValue, null, null, null, null, null), default))).GetProperty("items").EnumerateArray().Single();
        var open = await ErrorAsync();
        Assert.Equal(("Open", true), (open.GetProperty("status").GetString(), open.GetProperty("payrollRequested").GetBoolean()));
        await Assert.ThrowsAsync<CashErrorException>(() => desk.RunAsync(target => target.Errors.SaveActionAsync(ManagerActor, true, request, default)));

        // مقترح حتى يُعتمد.
        var account = await desk.AccountAsync();
        Assert.Equal(450m, Money(account.GetProperty("person").GetProperty("draft"), "net"));
        var item = account.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
        await desk.RunAsync(target => target.Payroll.DecideItemAsync(ManagerActor, item, new(true, null), default));
        await desk.ApproveAsync(415m);
        Assert.Equal(("Settled", "Payroll"), await ErrorAsync() is var closed ? (closed.GetProperty("status").GetString(), closed.GetProperty("closedMethod").GetString()) : default);
        Assert.Equal(1, await desk.Central.CountAsync("SELECT COUNT(*) FROM dbo.EmployeeCashErrorActions;"));
    }

    [Fact]
    public async Task Correcting_attendance_after_approval_leaves_the_slip_as_it_was()
    {
        if (await OpenAsync("PayrollCorrect") is not { } desk) return;
        await using var _ = desk;
        await desk.ApproveAsync(450m);
        var cancelled = await desk.AccountAsync();
        var slip = cancelled.GetProperty("slips")[0];
        await desk.Central.ExecuteAsync($"DELETE FROM dbo.StaffAttendance WHERE WorkDate = '{Today.AddDays(-1):yyyy-MM-dd}';");
        var account = await desk.AccountAsync();
        Assert.Equal(-150m, Money(account.GetProperty("person").GetProperty("draft"), "gross"));
        Assert.Equal(450m, Money(account.GetProperty("slips")[0], "net"));
        var document = await desk.RunAsync(target => target.Payroll.ReadDocumentAsync(ManagerActor, slip.GetProperty("documentId").GetGuid(), false, default));
        Assert.True(document.GetProperty("intact").GetBoolean());

        // لم يُدفع منها شيء: تُلغى وتعود الأيام الصحيحة للمسودة.
        await desk.RunAsync(target => target.Payroll.CancelSlipAsync(ManagerActor, slip.GetProperty("id").GetGuid(), new("يوم زائد"), default));
        Assert.Equal(300m, Money((await desk.AccountAsync()).GetProperty("person").GetProperty("draft"), "net"));
    }

    [Fact]
    public async Task Lateness_excuses_leaves_and_settings_reach_the_slip()
    {
        if (await OpenAsync("PayrollRules") is not { } desk) return;
        await using var _ = desk;
        // دوامه من 08:00 بتوقيت UTC، وبداية الدوام 9:00 بتوقيت المحل: متأخر ساعة أو ساعتين حسب التوقيت الصيفي.
        await desk.Central.ExecuteAsync(
            $$$"""
            INSERT INTO dbo.StaffAttendanceSettingsLog (BusinessID, ScopeType, ScopeID, NewSettings, EffectiveFrom, ActorID, ActorName)
            SELECT BusinessID, N'General', BusinessID, N'{"schedule":{"on":true,"value":"09:00-17:00"}}', '2026-01-01', '{{{Manager}}}', N'x' FROM dbo.Businesses;
            """);
        var draft = (await desk.AccountAsync()).GetProperty("person").GetProperty("draft");
        Assert.Equal(450m, Money(draft, "gross"));
        var cuts = Money(draft, "deductions");
        Assert.True(cuts > 0);
        // إيقاف «التقيد بتسجيل الدوام» له وحده يُسقط الخصم.
        await desk.Central.ExecuteAsync(
            $$$"""
            INSERT INTO dbo.StaffAttendanceSettingsLog (BusinessID, ScopeType, ScopeID, NewSettings, EffectiveFrom, ActorID, ActorName)
            SELECT BusinessID, N'Employee', '{{{Employee.UserId}}}', N'{"mustPunch":{"on":false,"value":null}}', '2026-01-01', '{{{Manager}}}', N'x' FROM dbo.Businesses;
            """);
        Assert.Equal(0m, Money((await desk.AccountAsync()).GetProperty("person").GetProperty("draft"), "deductions"));
        await desk.Central.ExecuteAsync("DELETE FROM dbo.StaffAttendanceSettingsLog WHERE ScopeType = N'Employee';");
        var late = draft.GetProperty("lines").EnumerateArray().Where(line => line.GetProperty("kind").GetString() == "LateDay").ToList();
        Assert.Equal(3, late.Count);
        var date = DateOnly.Parse(late[0].GetProperty("date").GetString()!);
        Assert.Equal(403, await desk.FailsAsync(target => target.Payroll.ExcuseAsync(Employee, new(Employee.UserId, date, "x"), default)));
        await desk.RunAsync(target => target.Payroll.ExcuseAsync(ManagerActor, new(Employee.UserId, date, "عذر"), default));
        var net = 450m - cuts / 3 * 2;
        await desk.ApproveAsync(net);

        // إلغاء العذر بعد الاعتماد: خصمه يظهر في القسيمة التالية. وتعديل الإعدادات لا يمس ما اعتُمد.
        await desk.RunAsync(target => target.Payroll.ExcuseAsync(ManagerActor, new(Employee.UserId, date, null, true), default));
        Assert.Equal(-cuts / 3, Money((await desk.AccountAsync()).GetProperty("person").GetProperty("draft"), "net"));
        var saved = await desk.RunAsync(target => target.Payroll.SaveSettingsAsync(ManagerActor, new() { StartDate = Today.AddDays(-3), LateCut = false, Leaves = true, Allowances = true }, default));
        Assert.True(saved.GetProperty("scheduled").GetBoolean());
        Assert.Equal(-cuts / 3, Money((await desk.AccountAsync()).GetProperty("person").GetProperty("draft"), "net"));

        var from = new DateOnly(Today.Year, 3, 1);
        await desk.RunAsync(target => target.Payroll.AddLeaveAsync(ManagerActor, new(Employee.UserId, false, from, from.AddDays(9), null, null, "إجازة سنوية"), default));
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.AddLeaveAsync(ManagerActor, new(Employee.UserId, true, from.AddDays(20), from.AddDays(24), null, null, "إجازة سنوية"), default)));
        await desk.RunAsync(target => target.Payroll.SaveJobAsync(ManagerActor, Employee.UserId, new(new DateOnly(2024, 1, 1), null, null, null, null, null, 21), default));
        await desk.RunAsync(target => target.Payroll.AddLeaveAsync(ManagerActor, new(Employee.UserId, true, from.AddDays(20), from.AddDays(24), null, null, "إجازة سنوية"), default));
        await desk.RunAsync(target => target.Payroll.AddAllowanceAsync(ManagerActor, new(Employee.UserId, "علاوة سنوية", 170m, Today, null, "Yearly"), default));
        var account = await desk.AccountAsync();
        var balance = account.GetProperty("leaveBalances")[0];
        Assert.Equal((21, 15, 6), (balance.GetProperty("days").GetInt32(), balance.GetProperty("used").GetInt32(), balance.GetProperty("left").GetInt32()));
        Assert.Equal("Yearly", account.GetProperty("allowances")[0].GetProperty("unit").GetString());
        Assert.False(account.GetProperty("legacy").GetBoolean());
        Assert.Empty((await desk.RunAsync(target => target.Payroll.LegacyAsync(ManagerActor, Employee.UserId, default))).GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public async Task Approved_cost_reaches_the_profit_report_once()
    {
        if (await OpenAsync("PayrollCost") is not { } desk) return;
        await using var _ = desk;
        async Task<decimal> CostAsync()
        {
            await using var connection = new SqlConnection(desk.Central.ConnectionString);
            await connection.OpenAsync();
            var cost = await AttendanceService.WageCostAsync(connection, Employee.BusinessId, Today.AddDays(-3), Today, default);
            return Math.Round(cost!.Rows.Sum(row => row.Shares.Sum(share => share.Cost)), 2);
        }

        Assert.Equal(450m, await CostAsync());
        await desk.RunAsync(target => target.Payroll.AddItemAsync(ManagerActor, true, new(Guid.NewGuid(), Employee.UserId, "Bonus", 30m, Today.AddDays(-1), null), default));
        await desk.ApproveAsync(480m);
        Assert.Equal(480m, await CostAsync());
        await desk.PayAsync(480m);
        Assert.Equal(480m, await CostAsync());
    }

    [Fact]
    public async Task Only_the_employees_own_fresh_fingerprint_signs_the_exact_receipt()
    {
        if (await OpenAsync("PayrollSign") is not { } desk) return;
        await using var _ = desk;
        await desk.ApproveAsync(450m);
        async Task<Guid> ReceiptAsync(decimal amount) => (await desk.PayAsync(amount)).GetProperty("payment").GetProperty("documentId").GetGuid();
        Guid first = await ReceiptAsync(200m), second = await ReceiptAsync(100m);

        // غير صاحبه: المستند كأنه غير موجود.
        Assert.Equal(404, await desk.FailsAsync(target => target.Payroll.ReadDocumentAsync(ManagerActor, first, true, default)));
        Assert.Equal(404, await desk.FailsAsync(target => target.Payroll.ChallengeAsync(ManagerActor, first, desk.Keys, PasskeyCeremonyTests.RpId, default)));

        async Task<string> FreshAsync(Guid document) => (await desk.ChallengeAsync(document)).GetProperty("challenge").GetString()!;
        // بلا تحقق المستخدم، من موقع آخر، بمفتاح آخر، لسند آخر، من جهاز آخر.
        Assert.Equal(403, await desk.FailsAsync(desk.Sign(first, desk.Assertion(await FreshAsync(first), flags: 0x01))));
        Assert.Equal(403, await desk.FailsAsync(desk.Sign(first, desk.Assertion(await FreshAsync(first), origin: "https://evil.example"))));
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(403, await desk.FailsAsync(desk.Sign(first, desk.Assertion(await FreshAsync(first), stranger))));
        Assert.Equal(409, await desk.FailsAsync(desk.Sign(second, desk.Assertion(await FreshAsync(first)))));
        Assert.Equal(409, await desk.FailsAsync(desk.Sign(first, desk.Assertion(await FreshAsync(first)), Employee with { DeviceId = Guid.NewGuid() })));
        // منتهٍ.
        var expired = await FreshAsync(first);
        await desk.Central.ExecuteAsync("UPDATE dbo.PayrollChallenges SET ExpiresAt = DATEADD(MINUTE, -1, SYSUTCDATETIME());");
        Assert.Equal(409, await desk.FailsAsync(desk.Sign(first, desk.Assertion(expired))));
        Assert.Equal(0, await desk.Central.CountAsync("SELECT COUNT(*) FROM dbo.PayrollSignatures;"));

        // رفض سابق يستهلك تحديه.
        var used = await FreshAsync(first);
        await desk.FailsAsync(desk.Sign(first, desk.Assertion(used, stranger)));
        Assert.Equal(409, await desk.FailsAsync(desk.Sign(first, desk.Assertion(used))));

        var signed = await desk.RunAsync(desk.Sign(first, desk.Assertion(await FreshAsync(first))));
        Assert.Equal("Signed", signed.GetProperty("ack").GetString());
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.ChallengeAsync(Employee, first, desk.Keys, PasskeyCeremonyTests.RpId, default)));

        // التحقق من المحفوظ وحده، بلا حاجة لبصمة الهاتف بعد ذلك.
        var verified = await desk.RunAsync(target => target.Payroll.VerifyAsync(ManagerActor, first, default));
        Assert.True(verified.GetProperty("intact").GetBoolean() && verified.GetProperty("valid").GetBoolean());
        await desk.Central.ExecuteAsync($"UPDATE dbo.PayrollDocuments SET Content = REPLACE(Content, N'\"amount\":200', N'\"amount\":900') WHERE DocumentID = '{first}';");
        var tampered = await desk.RunAsync(target => target.Payroll.VerifyAsync(ManagerActor, first, default));
        Assert.False(tampered.GetProperty("intact").GetBoolean() || tampered.GetProperty("valid").GetBoolean());

        // الرمز: لصاحب السند وحده، والجديد يبطل القديم.
        var old = (await desk.RunAsync(target => target.Payroll.LinkAsync(ManagerActor, second, "https://pos.example/?payslip=", default))).GetProperty("url").GetString()!.Split('=')[1];
        var token = (await desk.RunAsync(target => target.Payroll.LinkAsync(ManagerActor, second, "https://pos.example/?payslip=", default))).GetProperty("url").GetString()!.Split('=')[1];
        Assert.Equal(404, await desk.FailsAsync(target => target.Payroll.OpenLinkAsync(Employee, old, default)));
        Assert.Equal(404, await desk.FailsAsync(target => target.Payroll.OpenLinkAsync(ManagerActor, token, default)));
        Assert.Equal(second, (await desk.RunAsync(target => target.Payroll.OpenLinkAsync(Employee, token, default))).GetProperty("documentId").GetGuid());

        // اعتراض ثم إثبات ورقي: لا يصير «موقعاً».
        await desk.RunAsync(target => target.Payroll.RespondAsync(Employee, second, new("objection", "المبلغ ناقص"), default));
        var waiting = await desk.RunAsync(target => target.Payroll.WaitingAsync(ManagerActor, default));
        var objection = Assert.Single(waiting.GetProperty("objections").EnumerateArray()).GetProperty("id").GetGuid();
        await desk.RunAsync(target => target.Payroll.ReplyAsync(ManagerActor, objection, new("راجعناه"), default));
        Assert.Equal("Paper", (await desk.RunAsync(target => target.Payroll.PaperAsync(ManagerActor, second, new("ورقة في الملف"), default))).GetProperty("ack").GetString());
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.ChallengeAsync(Employee, second, desk.Keys, PasskeyCeremonyTests.RpId, default)));

        var archive = await desk.RunAsync(target => target.Payroll.ArchiveAsync(ManagerActor, new(null, null, null, "Receipt", "Paper", null), default));
        Assert.Equal(second, Assert.Single(archive.GetProperty("rows").EnumerateArray()).GetProperty("id").GetGuid());
        var mine = await desk.RunAsync(target => target.Payroll.MineSummaryAsync(Employee, default));
        Assert.Equal((true, 150m), (mine.GetProperty("shown").GetBoolean(), Money(mine, "unpaid")));
        Assert.True((await desk.RunAsync(target => target.Payroll.LogViewAsync(ManagerActor, null, null, default))).GetProperty("rows").GetArrayLength() > 5);
    }

    [Fact]
    public async Task Nothing_is_approved_before_the_start_date()
    {
        if (await OpenAsync("PayrollStart") is not { } desk) return;
        await using var _ = desk;
        await desk.RunAsync(target => target.Payroll.SaveSettingsAsync(ManagerActor, new() { StartDate = Today.AddDays(5) }, default));
        Assert.Equal(409, await desk.FailsAsync(target => target.Payroll.ApproveAsync(ManagerActor, new(Guid.NewGuid(), Employee.UserId, null, 450m, null), default)));
        var current = await desk.RunAsync(target => target.Payroll.CurrentAsync(ManagerActor, null, default));
        Assert.False(current.GetProperty("started").GetBoolean());
        Assert.Equal(0m, Money(current.GetProperty("totals"), "unapproved"));
    }
}
