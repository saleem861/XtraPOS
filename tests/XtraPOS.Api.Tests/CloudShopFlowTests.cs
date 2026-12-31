using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Cloud;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>التسجيل السحابي على قواعد اختبار: من رسالة واتساب إلى محل يعمل، ثم الاشتراك والفروع والموظف والإلغاء.</summary>
public class CloudShopFlowTests
{
    private const string Platform = "XtraPOS_Platform_Test_CloudFlow";
    private const string Owner = "972591111111";
    private const string Seller = "972592222222";

    [Fact]
    public async Task A_buyer_opens_a_shop_by_message_then_subscribes_adds_a_branch_and_a_seller()
    {
        var sa = Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD");
        if (string.IsNullOrWhiteSpace(sa)) return;
        await DropPlatformAsync(sa);
        await using var app = await StaffPhoneEntryFlowTests.StartAsync("localhost", sa, Platform);
        await app.Services.GetRequiredService<PlatformDatabase>().MigrateAsync(CancellationToken.None);
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.First()) };
        string? database = null;
        string? otherDatabase = null;
        try
        {
            // رقم جديد: لا محل له، فيُنشأ بقاعدة خاصة وتجربة بجهاز واحد ونقطة واحدة.
            var entry = await EnterAsync(http, Owner);
            Assert.Null(Shop(entry.View));
            Assert.Empty(entry.View.GetProperty("staffOf").EnumerateArray());
            var created = await PostAsync(http, $"/api/cloud/entries/{entry.Id}/shop", new { shopName = "بقالة التجربة", pointNames = new[] { "الصالة" }, points = 1, devices = 1, buy = false });
            Assert.Equal(HttpStatusCode.OK, created.Status);
            var again = await PostAsync(http, $"/api/cloud/entries/{entry.Id}/shop", new { shopName = "اسم آخر", points = 1, devices = 1, buy = false });
            Assert.Equal(created.Body.GetProperty("shopId").GetGuid(), again.Body.GetProperty("shopId").GetGuid());
            database = CloudHosting.DatabaseFor(created.Body.GetProperty("shopId").GetGuid());
            Assert.True(CentralDatabase.IsCustomerName(database));
            var trial = Shop(created.Body)!.Value;
            Assert.Equal("Trial", trial.GetProperty("state").GetString());
            Assert.Equal(7, trial.GetProperty("daysLeft").GetInt32());
            Assert.Equal((1, 1), Counts(trial));

            Assert.Equal("الصالة", Assert.Single(await ListAsync(sa, database, "SELECT BranchName FROM dbo.Branches")));

            // يُسأل عن الفرع دائماً ولو كان واحداً، وبالاسم الذي كتبه صاحبه.
            var only = Assert.Single((await PostAsync(http, $"/api/cloud/entries/{entry.Id}/open", new { platform = "Windows" })).Body.GetProperty("branches").EnumerateArray());
            Assert.Equal("الصالة", only.GetProperty("branchName").GetString());
            Assert.True(only.GetProperty("isNew").GetBoolean());
            var opened = await PostAsync(http, $"/api/cloud/entries/{entry.Id}/open", new { platform = "Windows", branchId = only.GetProperty("branchId").GetGuid() });
            var pc = opened.Body.GetProperty("session").GetProperty("deviceId").GetGuid();
            await RenameBranchAsync(app, pc, "الفرع الأول");
            Assert.Equal("الفرع الأول", Assert.Single(await ListAsync(sa, database, "SELECT BranchName FROM dbo.Branches")));
            await RenameBranchAsync(app, pc, "الصالة");
            Assert.Equal("Admin", Assert.Single(opened.Body.GetProperty("user").GetProperty("roles").EnumerateArray()).GetProperty("roleCode").GetString());
            // الرسالة لجهاز واحد.
            Assert.Equal(HttpStatusCode.Gone, (await PostAsync(http, $"/api/cloud/entries/{entry.Id}/open", new { platform = "Windows" })).Status);

            // جهاز ثانٍ في التجربة: مكتمل، ولا يُطرد جهاز إلا باختيار صاحبه.
            var phone = await EnterAsync(http, Owner);
            var full = await PostAsync(http, $"/api/cloud/entries/{phone.Id}/open", new { platform = "Android" });
            Assert.True(full.Body.GetProperty("full").GetBoolean());
            Assert.Single(full.Body.GetProperty("points").EnumerateArray());

            // الاشتراك من واتساب يعمل فوراً على الثقة، وإعادته لا تزيد شهراً ثانياً.
            await SendAsync(http, Owner, "اشتراك");
            await SendAsync(http, Owner, "اشتراك");
            var claim = Shop(await ReadAsync(http, phone.Id))!.Value.GetProperty("claim");
            Assert.Equal(40m, claim.GetProperty("amount").GetDecimal());
            var until = trial.GetProperty("until").GetDateTime();
            var active = Shop(await ReadAsync(http, phone.Id))!.Value;
            Assert.Equal("Active", active.GetProperty("state").GetString());
            Assert.Equal(until.AddMonths(1), active.GetProperty("until").GetDateTime());

            // فرع جديد يحتاج جهازاً، والحوالة الأولى لم تُفحص: ينتظر المبلغ. يُدفع عن الأيام الباقية، ولا يتغير موعد الانتهاء.
            await SendAsync(http, Owner, "فرع جديد");
            await SendAsync(http, Owner, "فرع جديد");
            var added = Shop(await ReadAsync(http, phone.Id))!.Value.GetProperty("order");
            Assert.Equal("Add", added.GetProperty("kind").GetString());
            Assert.Equal((2, 2), Counts(added));
            Assert.Equal(CloudRules.AddAmount(1, active.GetProperty("daysLeft").GetInt32()), added.GetProperty("amount").GetDecimal());
            await PaidAsync(app, added);
            var two = Shop(await ReadAsync(http, phone.Id))!.Value;
            Assert.Equal((2, 2), Counts(two));
            Assert.Equal(active.GetProperty("until").GetDateTime(), two.GetProperty("until").GetDateTime());

            // وصلت الحوالة: تُثبَّت مرة واحدة بلا تمديد.
            await PaidAsync(app, claim);
            await Assert.ThrowsAsync<PlatformException>(() => PaidAsync(app, claim));
            var settled = Shop(await ReadAsync(http, phone.Id))!.Value;
            Assert.Equal(JsonValueKind.Null, settled.GetProperty("claim").ValueKind);
            Assert.Equal(active.GetProperty("until").GetDateTime(), settled.GetProperty("until").GetDateTime());

            var points = (await http.GetFromJsonAsync<JsonElement>($"/api/cloud/entries/{phone.Id}/points")).GetProperty("points");
            Assert.Equal(2, points.GetArrayLength());
            var second = points[1].GetProperty("branchId").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/points", new { branchId = second, name = "المخزن" })).Status);
            Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/points", new { branchId = points[0].GetProperty("branchId").GetGuid(), name = "المخزن" })).Status);

            // صاحب المحل سجّل رقم البائع وحدد له المخزن وحده.
            await AddSellerAsync(sa, database, second);
            var seller = await EnterAsync(http, Seller);
            Assert.Null(Shop(seller.View));
            var works = Assert.Single(seller.View.GetProperty("staffOf").EnumerateArray());
            Assert.Equal("بقالة التجربة", works.GetProperty("shopName").GetString());
            var shopId = works.GetProperty("shopId").GetGuid();
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(http, $"/api/cloud/entries/{seller.Id}/open", new { platform = "Windows", shopId = Guid.NewGuid() })).Status);
            var ownerPc = opened.Body.GetProperty("session");
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, $"/api/cloud/entries/{seller.Id}/open", new { platform = "Windows", shopId }, ownerPc)).Status);
            var sellerPc = await PostAsync(http, $"/api/cloud/entries/{seller.Id}/open", new { platform = "Windows", shopId, branchId = second });
            Assert.Equal(second, sellerPc.Body.GetProperty("session").GetProperty("branchId").GetGuid());
            Assert.Equal("User", Assert.Single(sellerPc.Body.GetProperty("user").GetProperty("roles").EnumerateArray()).GetProperty("roleCode").GetString());
            // الأجهزة مكتملة: البائع يرى جهازه هو فقط، لا جهاز صاحب المحل.
            var more = await EnterAsync(http, Seller);
            var mine = await PostAsync(http, $"/api/cloud/entries/{more.Id}/open", new { platform = "Android", shopId });
            Assert.Equal(sellerPc.Body.GetProperty("session").GetProperty("deviceId").GetGuid(), Assert.Single(mine.Body.GetProperty("points").EnumerateArray()).GetProperty("deviceId").GetGuid());

            // الإلغاء من واتساب: كلمة «إلغاء» تسأل، والتأكيد يلغي التجديد ولا يقطع المدة المدفوعة.
            await SendAsync(http, Owner, "إلغاء");
            Assert.False(Shop(await ReadAsync(http, phone.Id))!.Value.GetProperty("cancelled").GetBoolean());
            await SendAsync(http, Owner, CloudRules.ConfirmCancelText);
            var cancelled = Shop(await ReadAsync(http, phone.Id))!.Value;
            Assert.True(cancelled.GetProperty("cancelled").GetBoolean());
            Assert.Equal("Active", cancelled.GetProperty("state").GetString());

            // انتهت المدة: لا يفتح، وبياناته باقية.
            await ExecuteAsync(sa, Platform, "UPDATE dbo.Licenses SET ExpiresAt = '2026-01-01';");
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/open", new { platform = "Windows" })).Status);

            // صاحب الموقع يعدّل بيده: الاسم والنوع والتواريخ، والطلب المنتظر يُغلق عند التحويل إلى مدفوع.
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var asTrial = await EditAsync(app, shopId, new CloudShopEdit("بقالة السلام", false, today, today.AddDays(3), 2, 2));
            Assert.Equal(("Trial", "بقالة السلام"), (asTrial.State, asTrial.ShopName));
            // حوالة لم تصل: يتوقف المحل، والطلب التالي لهذا الرقم ينتظر المبلغ.
            await SendAsync(http, Owner, "اشتراك");
            var trusted = (await AccountAsync(app, shopId)).Shop;
            Assert.Equal(("Active", true), (trusted.State, trusted.Claim is not null));
            await RejectAsync(app, trusted.Claim!.OrderId);
            await Assert.ThrowsAsync<PlatformException>(() => RejectAsync(app, trusted.Claim.OrderId));
            Assert.Equal("Expired", (await AccountAsync(app, shopId)).Shop.State);
            await SendAsync(http, Owner, "اشتراك");
            var waiting = (await AccountAsync(app, shopId)).Shop;
            Assert.Equal(("Expired", false, true), (waiting.State, waiting.Trusted, waiting.Order is not null));
            await Assert.ThrowsAsync<PlatformException>(() => EditAsync(app, shopId, new CloudShopEdit("بقالة السلام", true, today, today.AddMonths(6), 1, 2)));
            var asPaid = await EditAsync(app, shopId, new CloudShopEdit("بقالة السلام", true, today, today.AddMonths(6), 3, 4));
            Assert.Equal(("Active", today.AddMonths(6), 3, 4), (asPaid.State, asPaid.Until!.Value, asPaid.Points, asPaid.Devices));
            Assert.Null(asPaid.Order);
            var row = await AccountAsync(app, shopId);
            Assert.True(row.Paid);
            Assert.Equal(today, row.StartsOn);
            Assert.Equal("بقالة السلام", Assert.Single(await ListAsync(sa, database, "SELECT BusinessName FROM dbo.Businesses")));
            Assert.Equal("3", Assert.Single(await ListAsync(sa, database, "SELECT CAST(COUNT(*) AS nvarchar(9)) FROM dbo.Branches WHERE IsActive = 1")));

            // نسخة دائمة بلا نهاية: لا تُطلب لها أشهر.
            var forever = await EditAsync(app, shopId, new CloudShopEdit("بقالة السلام", true, today, null, 3, 4));
            Assert.Equal(("Active", null), (forever.State, forever.Until));
            Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/order", new { points = 3, devices = 5 })).Status);

            // محل ثانٍ على الرقم نفسه: قاعدته وتجربته له وحده، والاسم نفسه مرتين محل واحد.
            var other = await PostAsync(http, $"/api/cloud/entries/{phone.Id}/shop", new { shopName = "معرض النور", pointNames = new[] { "المعرض" }, points = 1, devices = 1, buy = false, another = true });
            var otherId = other.Body.GetProperty("shopId").GetGuid();
            otherDatabase = CloudHosting.DatabaseFor(otherId);
            Assert.NotEqual(shopId, otherId);
            Assert.Equal(otherId, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/shop", new { shopName = "معرض النور", points = 1, devices = 1, buy = false, another = true })).Body.GetProperty("shopId").GetGuid());
            var both = await ReadAsync(http, phone.Id);
            Assert.Null(Shop(both));
            Assert.Equal([shopId, otherId], both.GetProperty("shops").EnumerateArray().Select(item => item.GetProperty("shopId").GetGuid()));

            // أوامر واتساب: بلا رقم لا يُلغى شيء، ومع الرقم يُلغى ذلك المحل وحده.
            await SendAsync(http, Owner, CloudRules.ConfirmCancelText);
            Assert.False((await AccountAsync(app, shopId)).Shop.Cancelled || (await AccountAsync(app, otherId)).Shop.Cancelled);
            await SendAsync(http, Owner, CloudRules.ConfirmCancelText + " ٢");
            Assert.True((await AccountAsync(app, otherId)).Shop.Cancelled);
            Assert.False((await AccountAsync(app, shopId)).Shop.Cancelled);
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/open", new { platform = "Windows" })).Status);
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/open", new { platform = "Windows", shopId = otherId })).Status);

            // شركة قديمة ليست محلاً سحابياً: تظهر لصاحب الرقم مع محلاته. الحاسوب لصاحبها وحده، والبيع يفتح بلا كلمة مرور.
            await ExecuteAsync(sa, Platform, $"DELETE FROM dbo.CloudOrders WHERE AccountID = '{otherId}'; DELETE FROM dbo.CloudAccounts WHERE AccountID = '{otherId}';");
            var old = Assert.Single((await ReadAsync(http, phone.Id)).GetProperty("staffOf").EnumerateArray());
            Assert.Equal(("معرض النور", false), (old.GetProperty("shopName").GetString(), old.GetProperty("owner").GetBoolean()));
            var companyId = old.GetProperty("shopId").GetGuid();
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, $"/api/cloud/entries/{phone.Id}/open", new { platform = "Windows", shopId = companyId })).Status);
            await ExecuteAsync(sa, Platform, $"INSERT INTO dbo.CompanyOwners (CompanyID, Phone) VALUES ('{companyId}', N'0{Owner[3..]}');");
            await ExecuteAsync(sa, Platform, $"UPDATE dbo.Companies SET DisplayName = N'اسم الصاحب' WHERE CompanyID = '{companyId}';");
            var mineNow = Assert.Single((await ReadAsync(http, phone.Id)).GetProperty("staffOf").EnumerateArray());
            Assert.Equal(("اسم الصاحب", true), (mineNow.GetProperty("shopName").GetString(), mineNow.GetProperty("owner").GetBoolean()));
            var hall = Assert.Single((await PostAsync(http, $"/api/cloud/entries/{phone.Id}/open", new { platform = "Windows", shopId = companyId })).Body.GetProperty("branches").EnumerateArray());
            var hallPc = await PostAsync(http, $"/api/cloud/entries/{phone.Id}/open", new { platform = "Windows", shopId = companyId, branchId = hall.GetProperty("branchId").GetGuid() });
            Assert.Equal("Admin", Assert.Single(hallPc.Body.GetProperty("user").GetProperty("roles").EnumerateArray()).GetProperty("roleCode").GetString());

            // هاتف صاحب الشركة: يعود وحده إلى نقطته المسماة له، برقمها، بلا سؤال عن الفرع.
            await ExecuteAsync(sa, otherDatabase, "UPDATE dbo.CentralMobileDevices SET Platform = N'Android', DeviceName = N'موبايل د.';");
            await ExecuteAsync(sa, Platform, "UPDATE dbo.CompanyOwners SET PointNumber = 1;");
            var own = await EnterAsync(http, Owner);
            var ownPhone = (await PostAsync(http, $"/api/cloud/entries/{own.Id}/open", new { platform = "Android", shopId = companyId })).Body.GetProperty("session");
            Assert.Equal("موبايل د.", ownPhone.GetProperty("deviceName").GetString());
        }
        finally
        {
            SqlConnection.ClearAllPools();
            if (database is not null) await DropAsync(sa, database);
            if (otherDatabase is not null) await DropAsync(sa, otherDatabase);
            await DropPlatformAsync(sa);
        }
    }

    [Fact]
    public async Task Seed_matches_the_roles_permissions_and_movement_types_of_a_branch()
    {
        var sa = Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD");
        if (string.IsNullOrWhiteSpace(sa)) return;
        const string branch = "XtraPOS_Branch_Test_CloudSeedCheck";
        const string central = "XtraPOS_Central_Test_CloudSeedCheck";
        await DropAsync(sa, branch);
        await DropAsync(sa, central);
        try
        {
            await ExecuteAsync(sa, "master", $"CREATE DATABASE [{branch}] COLLATE Arabic_CI_AS; CREATE DATABASE [{central}] COLLATE Arabic_CI_AS;");
            var connections = new SqlConnectionFactory(Options.Create(new SqlServerOptions { Server = "localhost", Database = branch, User = "sa", Password = sa, ConnectTimeoutSeconds = 30 }));
            await Task.WhenAll(
                BranchMigrationCommand.ExecuteAsync(connections, new MigrationRunner(connections, NullLogger<MigrationRunner>.Instance), branch, TextWriter.Null, CancellationToken.None),
                new XtraPOS.Api.Data.Central.CentralMigrationRunner().ApplyAsync(Connection(sa, central), CancellationToken.None));
            await CloudHosting.SeedAsync(Connection(sa, central), CancellationToken.None);
            await CloudHosting.SeedAsync(Connection(sa, central), CancellationToken.None);
            foreach (var sql in new[]
            {
                "SELECT PermissionCode FROM dbo.Permissions WHERE IsActive = 1",
                "SELECT RoleCode FROM dbo.Roles WHERE IsActive = 1 AND RoleCode IN (N'Admin', N'Supervisor', N'User')",
                "SELECT r.RoleCode + N'/' + p.PermissionCode FROM dbo.RolePermissions AS x JOIN dbo.Roles AS r ON r.RoleID = x.RoleID JOIN dbo.Permissions AS p ON p.PermissionID = x.PermissionID WHERE r.RoleCode IN (N'Admin', N'Supervisor', N'User')",
                "SELECT MovementCode FROM dbo.StockMovementTypes",
            })
            {
                var missing = (await ListAsync(sa, branch, sql)).Except(await ListAsync(sa, central, sql)).ToList();
                Assert.True(missing.Count == 0, $"CloudSeed.sql ينقصه: {string.Join("، ", missing)}");
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await DropAsync(sa, branch);
            await DropAsync(sa, central);
        }
    }

    private static JsonElement? Shop(JsonElement view) => view.TryGetProperty("shop", out var shop) && shop.ValueKind == JsonValueKind.Object ? shop : null;

    private static (int Points, int Devices) Counts(JsonElement item) => (item.GetProperty("points").GetInt32(), item.GetProperty("devices").GetInt32());

    private static async Task PaidAsync(WebApplication app, JsonElement order)
    {
        using var scope = app.Services.CreateScope();
        var vendor = scope.ServiceProvider.GetRequiredService<VendorService>();
        await vendor.SetVendorUserAsync("vendor", "Vendor-pass-123", CancellationToken.None);
        var vendorId = (await vendor.VerifyVendorAsync("vendor", "Vendor-pass-123", null, CancellationToken.None))!.Value;
        await scope.ServiceProvider.GetRequiredService<CloudService>().ConfirmPaidAsync(order.GetProperty("orderId").GetGuid(), vendorId, null, CancellationToken.None);
    }

    private static async Task RejectAsync(WebApplication app, Guid orderId)
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<CloudService>().RejectClaimAsync(orderId, Guid.NewGuid(), null, CancellationToken.None);
    }

    private static async Task<CloudAccountView> EditAsync(WebApplication app, Guid shopId, CloudShopEdit edit)
    {
        using var scope = app.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<CloudService>().EditAsync(shopId, edit, null, CancellationToken.None)).View;
    }

    private static async Task<CloudVendorRow> AccountAsync(WebApplication app, Guid shopId)
    {
        using var scope = app.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<CloudService>().AllAsync(CancellationToken.None)).Single(row => row.AccountId == shopId);
    }

    /// <summary>«اسم الفرع» من إعدادات الجهاز نفسه.</summary>
    private static async Task RenameBranchAsync(WebApplication app, Guid device, string name)
    {
        using var scope = app.Services.CreateScope();
        var cloud = scope.ServiceProvider.GetRequiredService<CloudService>();
        var id = Assert.Single(await cloud.AllAsync(CancellationToken.None)).AccountId;
        await cloud.RenameBranchOfDeviceAsync(await cloud.ByIdAsync(id, CancellationToken.None), device, name, CancellationToken.None);
    }

    private static async Task<(Guid Id, JsonElement View)> EnterAsync(HttpClient http, string from)
    {
        var started = (await PostAsync(http, "/api/cloud/entries", new { })).Body;
        var id = started.GetProperty("id").GetGuid();
        Assert.Equal("Pending", (await ReadAsync(http, id)).GetProperty("status").GetString());
        await SendAsync(http, from, Uri.UnescapeDataString(started.GetProperty("link").GetString()!.Split("text=")[1]));
        var view = await ReadAsync(http, id);
        Assert.Equal("Verified", view.GetProperty("status").GetString());
        return (id, view);
    }

    private static Task<JsonElement> ReadAsync(HttpClient http, Guid id) => http.GetFromJsonAsync<JsonElement>($"/api/cloud/entries/{id}");

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient http, string url, object body, JsonElement? device = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (device is { } linked)
        {
            request.Headers.Add("X-Device-Id", linked.GetProperty("deviceId").GetString());
            request.Headers.Add("X-Device-Token", linked.GetProperty("deviceToken").GetString());
            request.Headers.Add(CentralHostIdentity.FollowerHeader, CentralHostIdentity.FollowerValue);
        }

        using var response = await http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static async Task SendAsync(HttpClient http, string from, string text)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            entry = new[] { new { changes = new[] { new { field = "messages", value = new { messages = new[] { new { from, id = "wamid." + Guid.NewGuid(), type = "text", text = new { body = text } } } } } } } },
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, WhatsAppWebhookEndpoints.Path) { Content = new ByteArrayContent(body) };
        request.Headers.Add(WhatsAppWebhook.SignatureHeader, "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), body)));
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(request)).StatusCode);
    }

    private static Task AddSellerAsync(string sa, string database, Guid branch) => ExecuteAsync(sa, database,
        $"""
         DECLARE @id uniqueidentifier = NEWID();
         INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, EmployeeNumber, PasswordHash, IsActive, MustChangePassword, CreatedAt)
         VALUES (@id, N'seller', N'SELLER', N'بائع', N'7', N'x', 1, 0, SYSUTCDATETIME());
         INSERT INTO dbo.UserRoles (UserID, RoleID, AssignedAt) SELECT @id, RoleID, SYSUTCDATETIME() FROM dbo.Roles WHERE RoleCode = N'User';
         INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES (@id, '{branch}', 1, SYSUTCDATETIME());
         INSERT INTO dbo.UserMobilePhones (UserID, Phone, UpdatedByID) VALUES (@id, N'0592222222', @id);
         """);

    private static string Connection(string sa, string database) =>
        new SqlConnectionStringBuilder { DataSource = "localhost", InitialCatalog = database, UserID = "sa", Password = sa, Encrypt = true, TrustServerCertificate = true }.ConnectionString;

    private static async Task ExecuteAsync(string sa, string database, string sql)
    {
        await using var connection = new SqlConnection(Connection(sa, database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> ListAsync(string sa, string database, string sql)
    {
        await using var connection = new SqlConnection(Connection(sa, database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values;
    }

    private static Task DropPlatformAsync(string sa) => DropAsync(sa, Platform);

    private static async Task DropAsync(string sa, string database)
    {
        Assert.True(database.Contains("_Test_", StringComparison.Ordinal) || CentralDatabase.IsCustomerName(database));
        await ExecuteAsync(sa, "master",
            $"""
             IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END;
             IF N'{database}' LIKE N'XtraPOS[_]Central[_]C%' AND SUSER_ID(N'{database}') IS NOT NULL DROP LOGIN [{database}];
             """);
    }
}
