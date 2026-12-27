using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// الجهاز التابع بلا قاعدة يعمل على المركز مباشرة: كل عملية تُكتب على المركز بالشكل الذي تصل به عمليات الفروع،
/// فلا شيء يُرحَّل مرة ثانية. تحتاج SQL Server محلياً وإلا تُتخطى.
/// </summary>
[Collection("MigrationGate")]
public sealed class FollowerCentralFlowTests
{
    [Fact]
    public async Task Initial_values_are_read_and_saved_on_central()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Settings");
        if (central is null) return;
        var service = new PosDeviceSettingsService(central.Connections, Endpoints(central), NullLogger<PosDeviceSettingsService>.Instance);
        var actor = FollowerCentralDatabase.Actor;

        var before = await central.AsFollowerAsync(() => service.GetCurrentAsync(actor, CancellationToken.None));
        Assert.Equal(FollowerCentralDatabase.PosNumber, before.PosNumber);

        var values = new Dictionary<string, JsonElement> { [PosDeviceSettingsCatalog.GrowthEnabled] = JsonDocument.Parse("false").RootElement };
        await central.AsFollowerAsync(() => service.SaveAsync(actor, new DeviceSettingsSaveRequest("Device", null, null, values), true, CancellationToken.None));

        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.CentralPosDeviceSettings WHERE DeviceID = '{FollowerCentralDatabase.Device}';"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.PosDeviceSettingsReceipts;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.SyncChangeLog WHERE EntityType = N'PosDeviceSettings';"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));

        var after = await central.AsFollowerAsync(() => service.GetCurrentAsync(actor, CancellationToken.None));
        Assert.Contains(after.Settings, setting => setting.Key == PosDeviceSettingsCatalog.GrowthEnabled && setting.Value.ToJsonString() == "false");
        var list = await central.AsFollowerAsync(() => service.ListPointsAsync(actor, true, CancellationToken.None));
        Assert.Contains(list.Points, point => point.IsCurrent && point.DeviceId == FollowerCentralDatabase.Device);
    }

    [Fact]
    public async Task Star_thresholds_are_written_on_central_as_relayed_without_a_queue()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Stars");
        if (central is null) return;
        var service = new XtraPOS.Api.Customers.CustomerPurchasesService(central.Connections, Endpoints(central), NullLogger<XtraPOS.Api.Customers.CustomerPurchasesService>.Instance);
        await central.AsFollowerAsync(() => service.SaveThresholdsAsync(FollowerCentralDatabase.Actor, XtraPOS.Api.Customers.CustomerStarRules.Default, CancellationToken.None));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CustomerStarThresholds WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));
    }

    private static readonly System.Text.Json.JsonSerializerOptions PlainArabic = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public async Task Drawer_expense_budget_transfer_and_count_land_on_central_once()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Drawer");
        if (central is null) return;
        var actor = FollowerCentralDatabase.Actor;
        var endpoints = Endpoints(central);
        var sessions = new XtraPOS.Api.Sales.CashSessionService(central.Connections);
        var drawer = new XtraPOS.Api.Sales.CashDrawerService(central.Connections, endpoints, sessions);
        var expenses = new XtraPOS.Api.Sales.CashExpenseService(central.Connections, endpoints, sessions);
        var budgets = new XtraPOS.Api.Sales.CashBudgetService(central.Connections, endpoints, sessions);
        var transfers = new XtraPOS.Api.Sales.CashTransferService(central.Connections, endpoints, sessions);

        // نقطة في فرع آخر على المركز (وصلت مع ترحيل بيعاته).
        var otherStation = Guid.Parse("30000000-0000-4000-8000-0000000000f2");
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.POSStations (StationID, BranchID, StationNumber, StationName, IsActive, CreatedAt)
             VALUES ('{otherStation}', '{FollowerCentralDatabase.OtherBranch}', 1, N'كاونتر 1', 1, SYSUTCDATETIME());
             """);

        await central.AsFollowerAsync(async () =>
        {
            await drawer.ContextAsync(actor, CancellationToken.None, showExpected: true);
            var expenseDestination = await central.ScalarAsync("SELECT TOP (1) DestinationID FROM dbo.CashExpenseDestinations WHERE IsActive = 1;");
            if (expenseDestination is not Guid destination)
            {
                destination = Guid.Parse(((dynamic)await expenses.AddDestinationAsync("كهرباء", CancellationToken.None)).destinationId.ToString());
            }

            var expense = Guid.NewGuid();
            await expenses.AddExpenseAsync(actor, expense, destination, 10m, null, true, null, CancellationToken.None);
            await expenses.AddExpenseAsync(actor, expense, destination, 10m, null, true, null, CancellationToken.None);

            // «سلفة على الراتب الشهري»: ثابتة من الترحيل، وللمدير والمشرف فقط.
            var advance = XtraPOS.Api.Sales.CashExpenseService.SalaryAdvanceDestinationName;
            var forManager = System.Text.Json.JsonSerializer.Serialize(await expenses.ScreenAsync(actor, true, true, CancellationToken.None), PlainArabic);
            var forEmployee = System.Text.Json.JsonSerializer.Serialize(await expenses.ScreenAsync(actor, false, false, CancellationToken.None), PlainArabic);
            Assert.Contains(advance, forManager);
            Assert.DoesNotContain(advance, forEmployee);
            // اسم السلفة بأي كتابة يعود للوجهة الثابتة نفسها.
            var readded = System.Text.Json.JsonSerializer.Serialize(await expenses.AddDestinationAsync("سلفه", CancellationToken.None), PlainArabic);
            Assert.Contains(XtraPOS.Api.Sales.CashExpenseService.SalaryAdvanceDestinationId.ToString(), readded);
            await Assert.ThrowsAsync<XtraPOS.Api.Sales.CashExpenseException>(() => expenses.AddExpenseAsync(
                actor, Guid.NewGuid(), XtraPOS.Api.Sales.CashExpenseService.SalaryAdvanceDestinationId, 5m, null, false, null, CancellationToken.None));

            var budgetDestination = await central.ScalarAsync("SELECT TOP (1) DestinationID FROM dbo.CashBudgetDestinations WHERE IsActive = 1;");
            if (budgetDestination is not Guid budgetTo)
            {
                budgetTo = Guid.Parse(((dynamic)await budgets.AddDestinationAsync("مصاريف", CancellationToken.None)).destinationId.ToString());
            }

            var budget = Guid.NewGuid();
            await budgets.AddBudgetAsync(actor, budget, budgetTo, 5m, null, CancellationToken.None);

            var transfer = Guid.NewGuid();
            await transfers.SendAsync(actor, transfer, otherStation, 20m, 20m, null, CancellationToken.None);
            await transfers.SendAsync(actor, transfer, otherStation, 20m, 20m, null, CancellationToken.None);
            Assert.Equal(-35m, await sessions.PreviewExpectedCashAsync(actor, CancellationToken.None));

            // تحويل وارد من الفرع الآخر إلى نقطة التابع (برقمها الحقيقي في سجل النقاط): يظهر ويُستلم على المركز.
            var incoming = Guid.NewGuid();
            await central.ExecuteAsync(
                $"""
                 INSERT INTO dbo.CashTransfers (TransferID, ReferenceNumber, BusinessID, Kind, Amount, FromBranchID, FromBranchName, FromStationID,
                     FromStationNumber, FromStationName, FromDeviceID, FromCashSessionID, SentByUserID, SentByName, SentAt, ToBranchID, ToBranchName,
                     ToStationID, ToStationNumber, ToStationName, Status, UpdatedAt, RelayedAt)
                 VALUES ('{incoming}', N'02-1-T', '{FollowerCentralDatabase.Business}', N'Transfer', 8, '{FollowerCentralDatabase.OtherBranch}', N'Shop2',
                     '{otherStation}', 1, N'كاونتر 1', '{otherStation}', NEWID(), '{FollowerCentralDatabase.User}', N'x', SYSUTCDATETIME(),
                     '{FollowerCentralDatabase.Branch}', N'Shop1', '{XtraPOS.Api.Sales.CashTransferRules.PointId(FollowerCentralDatabase.Branch, FollowerCentralDatabase.PosNumber)}',
                     {FollowerCentralDatabase.PosNumber}, N'نقطة تابعة 7', N'Pending', SYSUTCDATETIME(), SYSUTCDATETIME());
                 """);
            Assert.Contains("incoming = 1", (await transfers.SummaryAsync(actor, CancellationToken.None)).ToString(), StringComparison.Ordinal);
            await transfers.AcceptAsync(actor, incoming, CancellationToken.None);
            Assert.Equal(-27m, await sessions.PreviewExpectedCashAsync(actor, CancellationToken.None));

            // العد: صفر معدود مقابل −35 متوقع ← فارق، ثم العد الثاني بتبرير.
            var first = await drawer.SubmitAsync(actor, null, [], null, CancellationToken.None);
            var firstId = (Guid?)first.GetType().GetProperty("countId")!.GetValue(first);
            await drawer.SubmitAsync(actor, firstId, [], "فرق تجربة", CancellationToken.None);
        });

        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashExpenses WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashBudgets WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashTransfers WHERE Status = N'Pending' AND RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashTransfers WHERE Status = N'Accepted' AND RelayedAt IS NOT NULL;"));
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.CashDrawerCounts WHERE RelayedAt IS NOT NULL;"));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.EmployeeCashErrors;"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));
    }

    [Fact]
    public async Task Credit_sale_and_collection_are_written_on_central_once()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Credit");
        if (central is null) return;
        var actor = FollowerCentralDatabase.Actor;
        var customer = Guid.Parse("60000000-0000-4000-8000-0000000000f1");
        var item = Guid.Parse("70000000-0000-4000-8000-0000000000f1");
        var session = Guid.Parse("80000000-0000-4000-8000-0000000000f1");
        await central.ExecuteAsync(
            $"""
             -- صلاحيات الدين تصل المركز من قاعدة الفرع عند إعداده (SharedDataSync).
             INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
             SELECT NEWID(), code, code, N'Credit', 1, SYSUTCDATETIME() FROM (VALUES (N'Credit.Create'), (N'Credit.Collect')) AS codes(code)
             WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = codes.code);
             INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
             SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
             FROM dbo.Roles AS role CROSS JOIN dbo.Permissions AS permission
             WHERE role.RoleCode = N'Admin' AND permission.PermissionCode IN (N'Credit.Create', N'Credit.Collect')
               AND NOT EXISTS (SELECT 1 FROM dbo.RolePermissions AS existing WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
             INSERT INTO dbo.Customers (CustomerID, BusinessID, Name, IsActive, CreatedAt, UpdatedAt)
             VALUES ('{customer}', '{FollowerCentralDatabase.Business}', N'زبون دين', 1, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.CustomerCreditPolicies (CustomerID, CreditEnabled, CreditLimit, PaymentTermDays, CreditStatus, CreatedAt, UpdatedAt)
             VALUES ('{customer}', 1, 1000, 30, N'Active', SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES ('{item}', N'CR-1', N'صنف دين', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt)
             SELECT NEWID(), '{item}', PriceTypeID, '{FollowerCentralDatabase.Branch}', 10, 1, SYSUTCDATETIME(), SYSUTCDATETIME() FROM dbo.PriceTypes WHERE PriceCode = N'Price0';
             INSERT INTO dbo.POSCashSessions (CashSessionID, BusinessID, BranchID, POSStationID, DeviceID, OpenedByUserID, OpenedAt, OpeningCashAmount, Status)
             VALUES ('{session}', '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.Branch}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.User}', SYSUTCDATETIME(), 0, N'Open');
             """);

        var endpoints = Endpoints(central);
        var connections = central.Connections;
        var pricing = new XtraPOS.Api.Catalog.PricingResolver(connections, endpoints);
        var variable = new XtraPOS.Api.Catalog.VariableValuePricingResolver(connections, endpoints);
        var stock = new XtraPOS.Api.Catalog.StockPostingService(connections);
        var payments = new XtraPOS.Api.Sales.SalePaymentService(connections);
        var database = new XtraPOS.Api.Data.BranchDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<XtraPOS.Api.Data.BranchDbContext>()
            .UseSqlServer(central.ConnectionString).Options);
        var checkout = new XtraPOS.Api.Sales.CheckoutService(connections, pricing, variable, stock, payments, new XtraPOS.Api.Security.PermissionService(database));
        var coordinator = new XtraPOS.Api.Credit.CreditSaleCoordinator(new XtraPOS.Api.Credit.CreditReservationService(), new XtraPOS.Api.Credit.CreditSaleDocumentWriter(checkout));
        var collections = new XtraPOS.Api.Credit.CreditCollectionService();

        var sale = new XtraPOS.Api.Credit.CreditSaleRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), FollowerCentralDatabase.Business, FollowerCentralDatabase.Branch,
            actor.StationId, actor.DeviceId, session, customer, actor.UserId, Guid.Empty, 30m, 0m, 30m,
            [new XtraPOS.Api.Credit.CreditSaleLine(item, 3m)]);
        var collection = new XtraPOS.Api.Credit.CreditCollectionRequest(
            Guid.NewGuid(), customer, FollowerCentralDatabase.Branch, actor.DeviceId, actor.UserId, session, 12m, "Cash", null, false);

        await central.AsFollowerAsync(async () =>
        {
            await using var centralConnection = await central.OpenAsync();
            await using var branch = await central.OpenAsync();
            var result = await coordinator.StageAsync(centralConnection, branch, sale, true, false, false, null, CancellationToken.None);
            Assert.True(result.Outcome == XtraPOS.Api.Credit.CreditSaleOutcome.Completed, result.Outcome + " " + result.Message);
            var collected = await collections.CollectAsync(centralConnection, branch, collection, true, false, false, CancellationToken.None);
            Assert.Equal(XtraPOS.Api.Credit.CreditCollectionOutcome.Completed, collected);
        });

        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.Sales WHERE SaleID = '{sale.SaleId}' AND Status = N'Completed';"));
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.CustomerReceivables WHERE SourceSaleID = '{sale.SaleId}';"));
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.CustomerCreditLedger WHERE TransactionType = N'CreditSale';"));
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.CustomerCreditLedger WHERE TransactionType = N'Repayment';"));
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.CreditAuthorizations WHERE Status = N'Completed';"));
        Assert.Equal(18m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OutstandingAmount FROM dbo.CustomerReceivables WHERE SourceSaleID = '{sale.SaleId}';")));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchDebtCollections WHERE Status = N'Completed';"));
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.BranchStockMovements WHERE SourceDocumentID = '{sale.SaleId}' AND QuantityDelta = -3;"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));
    }

    [Fact]
    public async Task Offline_scale_sale_is_recorded_as_sold_after_the_kilo_price_changed()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("OfflineScale");
        if (central is null) return;
        var actor = FollowerCentralDatabase.Actor;
        var kilo = Guid.Parse("70000000-0000-4000-8000-0000000000e1");
        var pack = Guid.Parse("70000000-0000-4000-8000-0000000000e2");
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES
                 ('{kilo}', N'1300', N'معسل كيلو', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                 ('{pack}', N'1360', N'معسل وقية', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemUnits (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, IsActive, IsBaseUnit, CreatedAt, UpdatedAt) VALUES (NEWID(), '{kilo}', 4, '{pack}', 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt)
             SELECT NEWID(), '{kilo}', PriceTypeID, NULL, 200, 1, SYSUTCDATETIME(), SYSUTCDATETIME() FROM dbo.PriceTypes WHERE PriceCode = N'Price0';
             INSERT INTO dbo.POSCashSessions (CashSessionID, BusinessID, BranchID, POSStationID, DeviceID, OpenedByUserID, OpenedAt, OpeningCashAmount, Status)
             VALUES (NEWID(), '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.Branch}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.User}', SYSUTCDATETIME(), 0, N'Open');
             """);
        var connections = central.Connections;
        var endpoints = Endpoints(central);
        var database = new XtraPOS.Api.Data.BranchDbContext(new DbContextOptionsBuilder<XtraPOS.Api.Data.BranchDbContext>().UseSqlServer(central.ConnectionString).Options);
        var checkout = new XtraPOS.Api.Sales.CheckoutService(
            connections,
            new XtraPOS.Api.Catalog.PricingResolver(connections, endpoints),
            new XtraPOS.Api.Catalog.VariableValuePricingResolver(connections, endpoints),
            new XtraPOS.Api.Catalog.StockPostingService(connections),
            new XtraPOS.Api.Sales.SalePaymentService(connections),
            new XtraPOS.Api.Security.PermissionService(database));

        // بيع على الجهاز بسعر كيلو 160 وبسعر نهائي 17، ثم صار الكيلو 200 على المركز قبل وصول الفاتورة. حصتان.
        var line = new XtraPOS.Api.Sales.CheckoutLine
        {
            CartLineId = Guid.NewGuid(),
            LineType = "VariableValueByWeight",
            EnteredScaleValue = 20m,
            Quantity = 2m,
            ExpectedFinalSellingPrice = 17m,
            ExpectedReferenceBasePrice = 160m,
            ExpectedWeightKg = 0.125m,
            ExpectedStockOwnerQuantity = 0.5m,
        };
        XtraPOS.Api.Sales.CheckoutPaymentInput[] payments = [new() { ClientPaymentKey = Guid.NewGuid(), Method = "Cash", Amount = 34m, TenderedAmount = 34m }];
        Task<XtraPOS.Api.Sales.CheckoutResult> Send(Guid cart, XtraPOS.Api.Sales.OfflineSale? offline) =>
            checkout.CheckoutAsync(actor, cart, null, [line], payments, XtraPOS.Api.Sales.CheckoutFault.None, CancellationToken.None, offline: offline);

        var sale = Guid.NewGuid();
        await central.AsFollowerAsync(async () =>
        {
            // متصلاً: تغيّر السعر يُعاد للبائع كما كان.
            Assert.IsType<XtraPOS.Api.Sales.CheckoutPriceRejected>(await Send(Guid.NewGuid(), null));
            var offline = new XtraPOS.Api.Sales.OfflineSale(DateTime.UtcNow.AddHours(-2), null, FollowerCentralDatabase.User);
            Assert.IsType<XtraPOS.Api.Sales.CheckoutSucceeded>(await Send(sale, offline));
            Assert.IsType<XtraPOS.Api.Sales.CheckoutSucceeded>(await Send(sale, offline));
        });

        Assert.Equal(1, await central.CountAsync(
            """
            SELECT COUNT(*) FROM dbo.SaleItems
            WHERE PricingMode = N'VariableValueByWeight' AND UnitPrice = 17 AND LineTotal = 34 AND PriceSource = N'OfflineSnapshot'
              AND ReferenceBasePrice = 160 AND WeightKg = 0.125 AND StockOwnerQuantity = 1;
            """));
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.Sales;"));
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.BranchStockMovements WHERE ItemID = '{pack}' AND QuantityDelta = -1;"));
    }

    [Fact]
    public async Task Purchase_invoice_is_saved_approved_and_unapproved_on_central()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("Purchase");
        if (central is null) return;
        var actor = FollowerCentralDatabase.Actor;
        var item = Guid.Parse("70000000-0000-4000-8000-0000000000f2");
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt)
             VALUES ('{item}', N'PU-1', N'صنف شراء', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             """);
        var connections = central.Connections;
        var endpoints = Endpoints(central);
        var stock = new XtraPOS.Api.Catalog.StockPostingService(connections);
        var counting = new XtraPOS.Api.Inventory.InventoryCountService(connections, endpoints, stock, new XtraPOS.Api.Inventory.InventoryFinalizeSignal(), NullLogger<XtraPOS.Api.Inventory.InventoryCountService>.Instance);
        var purchases = new XtraPOS.Api.Purchases.PurchaseService(connections, stock, counting);

        await central.AsFollowerAsync(async () =>
        {
            await purchases.SaveAsync(actor, new XtraPOS.Api.Purchases.PurchaseService.SaveRequest
            {
                SupplierName = "تاجر تجربة",
                PaymentMethod = "Credit",
                InvoiceDate = DateOnly.FromDateTime(DateTime.Today),
                Lines = [new XtraPOS.Api.Purchases.PurchaseService.LineRequest { ItemId = item, Quantity = 5m, UnitCost = 4m }],
            }, CancellationToken.None);
            var invoice = (Guid)(await central.ScalarAsync("SELECT TOP (1) InvoiceID FROM dbo.PurchaseInvoices;"))!;
            await purchases.ListAsync(actor, null, null, null, null, null, CancellationToken.None);
            await purchases.ApproveAsync(actor, invoice, CancellationToken.None);
            Assert.Equal(5m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{FollowerCentralDatabase.Branch}' AND ItemID = '{item}';")));
            Assert.Equal(20m, Convert.ToDecimal(await central.ScalarAsync("SELECT SUM(Amount) FROM dbo.SupplierLedger;")));
            await purchases.UnapproveAsync(actor, invoice, CancellationToken.None);
        });

        Assert.Equal(0m, Convert.ToDecimal(await central.ScalarAsync($"SELECT OnHandQuantity FROM dbo.BranchStockSnapshots WHERE BranchID = '{FollowerCentralDatabase.Branch}' AND ItemID = '{item}';")));
        Assert.Equal(2, await central.CountAsync("SELECT COUNT(*) FROM dbo.SupplierLedger;"));
        Assert.Equal(0m, Convert.ToDecimal(await central.ScalarAsync("SELECT SUM(Amount) FROM dbo.SupplierLedger;")));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.PurchaseCentralOutbox WHERE SentAt IS NULL;"));
        Assert.Equal(2, await central.CountAsync($"SELECT COUNT(*) FROM dbo.InventoryCorrectionRequests WHERE ItemID = '{item}';"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.StockMovements;"));
        Assert.Equal(0, await central.CountAsync("SELECT COUNT(*) FROM dbo.BranchOperationLog;"));
    }

    [Fact]
    public async Task Counter_scan_from_the_public_page_lands_on_central_for_a_follower()
    {
        // النقطة التابعة: رمز نقطتها ونتيجة مسح الزبون (بطاقة جديدة غير مربوطة) يُكتبان على المركز مباشرة.
        await using var central = await FollowerCentralDatabase.CreateAsync("LinkCounter");
        if (central is null) return;
        var membership = new XtraPOS.Api.Membership.MembershipService(
            central.Connections,
            Endpoints(central),
            new XtraPOS.Api.Setup.LocalAppHostState(null),
            new XtraPOS.Api.Membership.MembershipRelay(Path.Combine(Path.GetTempPath(), "follower-link-" + Guid.NewGuid().ToString("N"))),
            Microsoft.Extensions.Options.Options.Create(new XtraPOS.Api.Membership.MembershipOptions { Enabled = true }));
        var station = FollowerCentralDatabase.Actor.StationId;
        var sale = Guid.NewGuid();

        var result = await central.AsFollowerAsync(async () =>
        {
            var counter = await membership.EnsureCounterTokenAsync(FollowerCentralDatabase.Business, FollowerCentralDatabase.Branch, station, CancellationToken.None);
            await membership.WatchCounterAsync(station, sale, null, CancellationToken.None);
            Assert.Equal(counter.Token, await membership.ReadCounterTokenAsync(station, CancellationToken.None));
            await membership.ApplyRemoteCounterAsync(
                counter.Token,
                new XtraPOS.Api.Membership.SharedCounterView("Verified", "Wallet", "9944123456789012", null, "بطاقة"),
                CancellationToken.None);
            return await membership.ConsumeCounterResultAsync(station, CancellationToken.None);
        });

        Assert.Equal("Unlinked", result.Status);
        Assert.Equal(1, await central.CountAsync("SELECT COUNT(*) FROM dbo.MembershipCounterCodes;"));
    }

    internal static SyncEndpointStore Endpoints(FollowerCentralDatabase central)
    {
        var protection = new EphemeralDataProtectionProvider();
        return new SyncEndpointStore(central.Connections, protection, new CentralConnectionFileStore(protection, Path.GetTempPath()), new TestHost());
    }

    internal sealed class TestHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "XtraPOS.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
