using XtraPOS.Api.Catalog;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Purchases;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«الدفعات» على قاعدة مركز حقيقية (يُتخطى بلا SQL Server).</summary>
[Collection("MigrationGate")]
public sealed class PaymentRegisterFlowTests
{
    [Fact]
    public async Task Register_reads_every_source_once_and_respects_access()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Payments");
        if (central is null) return;
        var business = FollowerCentralDatabase.Business;
        var branch = FollowerCentralDatabase.Branch;
        var other = FollowerCentralDatabase.OtherBranch;
        var station = FollowerCentralDatabase.Actor.StationId;
        var user = FollowerCentralDatabase.User;
        const string cancelledExpense = "a0000000-0000-4000-8000-000000000001";
        const string cheque = "b0000000-0000-4000-8000-000000000001";
        await central.ExecuteAsync(
            $"""
             DECLARE @bank uniqueidentifier = NEWID(), @now datetime2(0) = SYSUTCDATETIME(), @day date = CAST(SYSUTCDATETIME() AT TIME ZONE 'UTC' AT TIME ZONE 'Israel Standard Time' AS date);
             INSERT INTO dbo.Banks (BankID, BusinessID, BankName, BankKey) VALUES (@bank, '{business}', N'بنك فلسطين', N'بنك فلسطين');
             INSERT INTO dbo.SupplierPayments (PaymentID, BusinessID, BranchID, SupplierName, SupplierKey, Method, Amount, PaymentDate, DueDate, BankID, ChequeNumber, Status, CreatedByName, ClientRequestID, StationID) VALUES
                 ('{cheque}', '{business}', '{other}', N'مؤسسة الأمل', N'مؤسسة الامل', N'Cheque', 1000, @day, DATEADD(day, 40, @day), @bank, N'1045', N'Active', N'طارق', NEWID(), NULL),
                 (NEWID(), '{business}', '{branch}', N'مؤسسة الأمل', N'مؤسسة الامل', N'Cash', 200, @day, NULL, NULL, NULL, N'Active', N'طارق', NEWID(), '{station}'),
                 (NEWID(), '{business}', '{branch}', N'شركة النور', N'شركة النور', N'Cheque', 300, DATEADD(day, -200, @day), DATEADD(day, -170, @day), @bank, N'900', N'Reversed', N'طارق', NEWID(), NULL);
             INSERT INTO dbo.SupplierPaymentAllocations (AllocationID, PaymentID, InvoiceID, Amount) VALUES (NEWID(), '{cheque}', NEWID(), 600);
             INSERT INTO dbo.CashExpenses (ExpenseID, BusinessID, BranchID, POSStationID, DeviceID, DestinationID, DestinationName, Amount, UserID, UserName, SpentAt, ReversalOfExpenseID, Note) VALUES
                 (NEWID(), '{business}', '{branch}', '{station}', '{station}', '{CashExpenseService.SupplierPaymentDestinationId}', N'دفع تاجر', 200, '{user}', N'طارق', @now, NULL, NULL),
                 (NEWID(), '{business}', '{branch}', '{station}', '{station}', '{CashExpenseService.SalaryAdvanceDestinationId}', N'سلفة على الراتب الشهري', 70, '{user}', N'سليم', @now, NULL, NULL),
                 (NEWID(), '{business}', '{other}', '{station}', '{station}', NEWID(), N'منظفات', 25, '{user}', N'شادي', @now, NULL, NULL),
                 ('{cancelledExpense}', '{business}', '{branch}', '{station}', '{station}', NEWID(), N'ضيافة', 15, '{user}', N'شادي', @now, NULL, NULL),
                 (NEWID(), '{business}', '{branch}', '{station}', '{station}', NEWID(), N'ضيافة', -15, '{user}', N'المدير', @now, '{cancelledExpense}', N'عكس نفقة: خطأ');
             INSERT INTO dbo.CashBudgets (BudgetID, BusinessID, BranchID, POSStationID, DeviceID, DestinationID, DestinationName, Amount, UserID, UserName, PaidAt)
                 VALUES (NEWID(), '{business}', '{branch}', '{station}', '{station}', NEWID(), N'البنك', 500, '{user}', N'شادي', @now);
             INSERT INTO dbo.CashTransfers (TransferID, ReferenceNumber, BusinessID, Kind, Amount, FromBranchID, FromBranchName, FromStationID, FromStationNumber, FromStationName, FromDeviceID, FromCashSessionID,
                 SentByUserID, SentByName, SentAt, ToBranchID, ToBranchName, ToStationID, ToStationNumber, ToStationName, Status)
                 VALUES (NEWID(), N'TR-1', '{business}', N'Transfer', 80, '{branch}', N'Shop1', '{station}', 7, N'نقطة', '{station}', NEWID(), '{user}', N'شادي', @now, '{other}', N'Shop2', NEWID(), 1, N'الصندوق', N'Pending');
             ALTER TABLE dbo.Sales NOCHECK CONSTRAINT ALL;
             ALTER TABLE dbo.SalePayments NOCHECK CONSTRAINT ALL;
             DECLARE @sale uniqueidentifier = NEWID(), @plain uniqueidentifier = NEWID();
             INSERT INTO dbo.Sales (SaleID, BusinessID, BranchID, POSStationID, DeviceID, CartID, CashierUserID, SaleNumber, Status, Subtotal, Total, CompletedAt, CashSessionID) VALUES
                 (@sale, '{business}', '{branch}', '{station}', '{station}', NEWID(), '{user}', 31, N'Completed', -40, -40, @now, NEWID()),
                 (@plain, '{business}', '{branch}', '{station}', '{station}', NEWID(), '{user}', 32, N'Completed', 90, 90, @now, NEWID());
             INSERT INTO dbo.SalePayments (SalePaymentID, SaleID, CashSessionID, BranchID, ClientPaymentKey, PaymentMethodCode, Amount, TenderedAmount, CreatedByUserID) VALUES
                 (NEWID(), @sale, NEWID(), '{branch}', NEWID(), N'Cash', -40, -40, '{user}'),
                 (NEWID(), @plain, NEWID(), '{branch}', NEWID(), N'Cash', 90, 90, '{user}');
             """);

        var connections = central.Connections;
        var endpoints = FollowerCentralFlowTests.Endpoints(central);
        var sessions = new CashSessionService(connections);
        var service = new PaymentRegisterService(
            new InventoryCountService(connections, endpoints, new StockPostingService(connections), new InventoryFinalizeSignal(), NullLogger<InventoryCountService>.Instance),
            new CashExpenseService(connections, endpoints, sessions),
            new CashBudgetService(connections, endpoints, sessions));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Hebron")));
        var filter = new PaymentRegisterFilter(today, today);
        Task<PaymentRegisterService.Register> Read(PaymentRegisterAccess access, PaymentRegisterFilter chosen) =>
            central.AsFollowerAsync(() => service.ReadAsync(FollowerCentralDatabase.Actor, access, chosen, CancellationToken.None));

        var manager = await Read(new(true, true, true), filter);
        Assert.Equal(8, manager.Items.Count);
        // تاجر 1000 + 200، سلفة 70، منظفات 25، مرتجع 40. الدفعة النقدية مرة واحدة، والمعكوس والداخلي خارج الإجمالي.
        Assert.Equal(1335m, manager.Summary.Total);
        Assert.Equal(1000m, manager.Summary.Cheques);
        Assert.Equal(1000m, manager.Summary.Upcoming);
        Assert.Equal(580m, manager.Summary.Internal);
        Assert.Equal(15m, manager.Summary.Cancelled);
        var undone = Assert.Single(manager.Items, item => item.Cancelled);
        Assert.Equal("المدير", undone.CancelledBy);
        Assert.Equal("بيع 31", Assert.Single(manager.Items, item => item.Kind == PaymentRegisterRules.Refund).Reference);
        Assert.Equal(600m, Assert.Single(manager.Items, item => item.Method == "Cheque").Invoices[0].Amount);
        Assert.Contains("بنك فلسطين", manager.Banks);

        var branchOnly = await Read(new(false, true, false), filter);
        Assert.DoesNotContain(branchOnly.Items, item => item.Party is "منظفات" or "سلفة على الراتب الشهري");
        Assert.Contains(branchOnly.Items, item => item.Party == "ضيافة");

        var suppliersOnly = await Read(new(false, false, false), filter);
        Assert.All(suppliersOnly.Items, item => Assert.Equal(PaymentRegisterRules.Supplier, item.Kind));
        Assert.Equal(2, suppliersOnly.Items.Count);

        // رقم الشيك يبحث في كل الفترات.
        var old = Assert.Single((await Read(new(true, true, true), filter with { Cheque = "٩٠٠" })).Items);
        Assert.True(old.Cancelled);

        // «حسب الاستحقاق»: الشيك المسجل اليوم يظهر في شهر استحقاقه.
        var due = await Read(new(true, true, true), new PaymentRegisterFilter(today.AddDays(35), today.AddDays(45)) { DateBy = "Due" });
        Assert.Equal("1045", Assert.Single(due.Items).ChequeNumber);
        Assert.Empty((await Read(new(true, true, true), new PaymentRegisterFilter(today.AddDays(35), today.AddDays(45)))).Items);
    }
}
