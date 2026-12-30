using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>أكواد دخول الموظف برسالة واتساب، بلا قاعدة.</summary>
public class StaffPhoneEntryTests
{
    private static readonly DateTime Now = new(2026, 12, 26, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void The_first_message_names_its_sender_and_the_entry_is_used_once()
    {
        var entries = new StaffPhoneEntries();
        var started = entries.Start("972593676848", "10.0.0.1", Now)!;
        Assert.StartsWith("https://wa.me/972593676848?text=", started.Link);
        Assert.Contains(started.Code, Uri.UnescapeDataString(started.Link));
        Assert.DoesNotContain(started.Id.ToString("N"), started.Link.Replace("-", ""));
        Assert.Null(WhatsAppCodeStore.CodeIn(started.Code));
        Assert.Equal("Pending", entries.Read(started.Id, Now)!.Status);

        Assert.False(entries.Receive(new WhatsAppInboundMessage(null, started.Code), Now));
        Assert.Equal("NoNumber", entries.Read(started.Id, Now)!.Status);
        Assert.True(entries.Receive(new WhatsAppInboundMessage("+972591111111", $"دخول {started.Code}"), Now));
        Assert.False(entries.Receive(new WhatsAppInboundMessage("+970592222222", started.Code), Now));
        Assert.Equal(new StaffEntryView("Verified", "0591111111"), entries.Read(started.Id, Now));
        Assert.True(entries.Use(started.Id));
        Assert.False(entries.Use(started.Id));

        var other = entries.Start("972593676848", "10.0.0.1", Now)!;
        Assert.Equal(new StaffEntryView("Pending", null), entries.Read(other.Id, Now));
        Assert.Null(entries.Read(other.Id, Now.Add(StaffPhoneEntries.Lifetime)));
    }

    [Fact]
    public void One_address_cannot_fill_the_store()
    {
        var entries = new StaffPhoneEntries();
        for (var index = 0; index < StaffPhoneEntries.MaxOpenPerAddress; index++) Assert.NotNull(entries.Start("1", "10.0.0.1", Now));
        Assert.Null(entries.Start("1", "10.0.0.1", Now));
        Assert.NotNull(entries.Start("1", "10.0.0.2", Now));
        Assert.NotNull(entries.Start("1", "10.0.0.1", Now.Add(StaffPhoneEntries.Lifetime)));
    }
}

/// <summary>من إرسال الرسالة حتى فتح الجلسة، على مركز ومنصّة حقيقيين (يُتخطى دون SQL Server بحساب sa).</summary>
public class StaffPhoneEntryFlowTests
{
    private const string Platform = "XtraPOS_Platform_Test_StaffEntry";
    private static readonly Guid Employee = Guid.Parse("50000000-0000-4000-8000-0000000000e1");

    [Fact]
    public async Task Employee_links_a_phone_and_enters_by_a_message_and_an_admin_also_needs_the_password()
    {
        var sa = Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD");
        if (string.IsNullOrWhiteSpace(sa)) return;
        await using var central = await FollowerCentralDatabase.CreateAsync("StaffEntry");
        if (central is null) return;
        var server = new SqlConnectionStringBuilder(central.ConnectionString).DataSource;
        await central.ExecuteAsync($"IF DB_ID(N'{Platform}') IS NOT NULL BEGIN ALTER DATABASE [{Platform}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Platform}]; END");
        try
        {
            await using var app = await StartAsync(server, sa);
            await SeedAsync(app, central, server, sa);
            using var http = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.First()) };

            Assert.True((await http.GetFromJsonAsync<JsonElement>("/api/central-host/status")).GetProperty("staffEntry").GetBoolean());

            // رقم لا يخص أحداً: لا يدخل برسالته.
            var stranger = await StartEntryAsync(http);
            Assert.Equal("Pending", (await CheckAsync(http, stranger.Id)).GetProperty("status").GetString());
            await SendAsync(http, "970597777777", stranger.Code);
            Assert.Equal("Unknown", (await CheckAsync(http, stranger.Id)).GetProperty("status").GetString());

            var entry = await StartEntryAsync(http);
            await SendAsync(http, "972591111111", entry.Code);
            var ready = await CheckAsync(http, entry.Id);
            Assert.Equal("Ready", ready.GetProperty("status").GetString());
            var company = Assert.Single(ready.GetProperty("companies").EnumerateArray());
            var branch = Assert.Single(company.GetProperty("branches").EnumerateArray());
            Assert.Equal(FollowerCentralDatabase.Branch, branch.GetProperty("branchId").GetGuid());
            Assert.Equal(company.GetProperty("pairingToken").GetString(), (await CheckAsync(http, entry.Id)).GetProperty("companies")[0].GetProperty("pairingToken").GetString());

            async Task<HttpResponseMessage> LinkAsync(JsonElement from, Guid to, string platform)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/central-host/devices")
                {
                    Content = JsonContent.Create(new { pairingToken = from.GetProperty("pairingToken").GetString(), branchId = to, deviceName = "موبايل", platform }),
                };
                request.Headers.Add(CentralHostIdentity.CompanyJoinHeader, from.GetProperty("joinCode").GetString());
                return await http.SendAsync(request);
            }

            Assert.Equal(HttpStatusCode.Forbidden, (await LinkAsync(company, FollowerCentralDatabase.Branch, "desktop")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await LinkAsync(company, FollowerCentralDatabase.OtherBranch, "android")).StatusCode);
            var linked = await LinkAsync(company, FollowerCentralDatabase.Branch, "android");
            Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
            var device = await linked.Content.ReadFromJsonAsync<JsonElement>();

            async Task<(HttpStatusCode Status, JsonElement Body, string? Cookie)> LoginAsync(Guid id, string? password = null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/central-host/auth/login/whatsapp") { Content = JsonContent.Create(new { entryId = id, password }) };
                Device(request);
                using var response = await http.SendAsync(request);
                return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(), response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.First().Split(';')[0] : null);
            }

            void Device(HttpRequestMessage request)
            {
                request.Headers.Add("X-Device-Id", device.GetProperty("deviceId").GetString());
                request.Headers.Add("X-Device-Token", device.GetProperty("deviceToken").GetString());
                request.Headers.Add(CentralHostIdentity.FollowerHeader, CentralHostIdentity.FollowerValue);
            }

            var entered = await LoginAsync(entry.Id);
            Assert.Equal(HttpStatusCode.OK, entered.Status);
            Assert.Equal(Employee, entered.Body.GetProperty("user").GetProperty("userId").GetGuid());
            Assert.Equal("User", Assert.Single(entered.Body.GetProperty("user").GetProperty("roles").EnumerateArray()).GetProperty("roleCode").GetString());
            using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/central-host/auth/me"))
            {
                Device(me);
                me.Headers.Add("Cookie", entered.Cookie);
                Assert.Equal(Employee, (await (await http.SendAsync(me)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetGuid());
            }

            // الرسالة لدخول واحد، ودون رسالة لا دخول.
            Assert.Equal(HttpStatusCode.Gone, (await LoginAsync(entry.Id)).Status);
            var waiting = await StartEntryAsync(http);
            Assert.Equal(HttpStatusCode.Gone, (await LoginAsync(waiting.Id)).Status);

            // مدير النظام على الجهاز المربوط: الرسالة وحدها لا تكفي.
            var admin = await StartEntryAsync(http);
            await SendAsync(http, "970592222222", admin.Code);
            var asked = await LoginAsync(admin.Id);
            Assert.True(asked.Body.GetProperty("passwordNeeded").GetBoolean());
            Assert.Null(asked.Cookie);
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(admin.Id, "wrong")).Status);
            Assert.Equal(FollowerCentralDatabase.User, (await LoginAsync(admin.Id, "Admin-pass-1")).Body.GetProperty("user").GetProperty("userId").GetGuid());

            // موظف توقف بعد إرسال رسالته لا يدخل.
            var stopped = await StartEntryAsync(http);
            await SendAsync(http, "970591111111", stopped.Code);
            await central.ExecuteAsync($"UPDATE dbo.Users SET IsActive = 0 WHERE UserID = '{Employee}';");
            Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(stopped.Id)).Status);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await central.ExecuteAsync($"IF DB_ID(N'{Platform}') IS NOT NULL BEGIN ALTER DATABASE [{Platform}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Platform}]; END");
        }
    }

    [Fact]
    public async Task Users_screen_saves_one_mobile_per_active_employee()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("StaffMobiles");
        if (central is null) return;
        await central.ExecuteAsync(
            """
            INSERT INTO dbo.Roles (RoleID, RoleCode, RoleName, IsSystemRole, IsActive, CreatedAt)
            SELECT NEWID(), N'User', N'مستخدم', 1, 1, SYSUTCDATETIME() WHERE NOT EXISTS (SELECT 1 FROM dbo.Roles WHERE RoleCode = N'User');
            """);
        var service = new UserAdministrationService(central.Connections, FollowerCentralFlowTests.Endpoints(central), new PasswordService(), NullLogger<UserAdministrationService>.Instance);

        async Task<Guid> CreateAsync(string number, string? mobile) => (await central.AsFollowerAsync(() => service.CreateAsync(
            FollowerCentralDatabase.User,
            new CreateManagedUserRequest { FullName = "موظف " + number, EmployeeNumber = number, Username = "user." + number, MobilePhone = mobile, RoleCode = "User", BranchIds = [FollowerCentralDatabase.Branch], PasswordMode = "auto" },
            CancellationToken.None))).UserId;
        Task UpdateAsync(Guid id, string number, string? mobile) => central.AsFollowerAsync(() => service.UpdateAsync(
            FollowerCentralDatabase.User, id, new UpdateManagedUserRequest { FullName = "موظف " + number, EmployeeNumber = number, Username = "user." + number, MobilePhone = mobile }, CancellationToken.None));
        async Task<Guid?> FindAsync(string phone)
        {
            await using var connection = await central.OpenAsync();
            return await StaffPhones.FindAsync(connection, phone, CancellationToken.None);
        }

        var first = await CreateAsync("901", "+970 59-333-3333");
        Assert.Equal(first, await FindAsync("0593333333"));
        await UpdateAsync(first, "901", null);
        Assert.Equal(first, await FindAsync("0593333333"));
        await Assert.ThrowsAsync<UserAdministrationException>(() => CreateAsync("902", "0593333333"));
        await Assert.ThrowsAsync<UserAdministrationException>(() => UpdateAsync(first, "901", "abc"));

        // رقم الموظف نفسه موبايل: يكفي ما لم يُسجَّل له موبايل آخر.
        var numbered = await CreateAsync("0568518640", null);
        Assert.Equal(numbered, await FindAsync("0568518640"));
        await UpdateAsync(numbered, "0568518640", "0594444444");
        Assert.Null(await FindAsync("0568518640"));
        Assert.Equal("0594444444", (await central.AsFollowerAsync(() => service.ListAsync(new UserListFilter(null, null, null, null), CancellationToken.None))).Users.Single(user => user.UserId == numbered).MobilePhone);

        await central.ExecuteAsync($"UPDATE dbo.Users SET IsActive = 0 WHERE UserID = '{first}';");
        Assert.Null(await FindAsync("0593333333"));
        await UpdateAsync(numbered, "0568518640", "0593333333");
        Assert.Equal(numbered, await FindAsync("0593333333"));
        await UpdateAsync(numbered, "0568518640", "");
        Assert.Null(await FindAsync("0593333333"));
    }

    private static async Task<(Guid Id, string Code)> StartEntryAsync(HttpClient http)
    {
        var response = await http.PostAsJsonAsync("/api/central-host/staff-entry", new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("id").GetGuid(), StaffPhoneEntries.CodeIn(Uri.UnescapeDataString(body.GetProperty("link").GetString()!))!);
    }

    private static async Task<JsonElement> CheckAsync(HttpClient http, Guid id) =>
        await (await http.PostAsJsonAsync($"/api/central-host/staff-entry/{id}", new { linked = false })).Content.ReadFromJsonAsync<JsonElement>();

    private static async Task SendAsync(HttpClient http, string from, string text)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            entry = new[] { new { changes = new[] { new { field = "messages", value = new { messages = new[] { new { from, id = "wamid." + text, type = "text", text = new { body = text } } } } } } } },
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, WhatsAppWebhookEndpoints.Path) { Content = new ByteArrayContent(body) };
        request.Headers.Add(WhatsAppWebhook.SignatureHeader, "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), body)));
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(request)).StatusCode);
    }

    private static async Task SeedAsync(WebApplication app, FollowerCentralDatabase central, string server, string sa)
    {
        var passwords = new PasswordService();
        var hash = passwords.Hash(new AppUser { UserId = FollowerCentralDatabase.User, Username = "follower" }, "Admin-pass-1");
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
             SELECT NEWID(), N'System.Administer', N'إدارة النظام', N'System', 1, SYSUTCDATETIME() WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'System.Administer');
             INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
             SELECT r.RoleID, p.PermissionID, SYSUTCDATETIME() FROM dbo.Roles AS r JOIN dbo.Permissions AS p ON p.PermissionCode = N'System.Administer'
             WHERE r.RoleCode = N'Admin' AND NOT EXISTS (SELECT 1 FROM dbo.RolePermissions AS x WHERE x.RoleID = r.RoleID AND x.PermissionID = p.PermissionID);
             INSERT INTO dbo.Roles (RoleID, RoleCode, RoleName, IsSystemRole, IsActive, CreatedAt)
             SELECT NEWID(), N'User', N'مستخدم', 1, 1, SYSUTCDATETIME() WHERE NOT EXISTS (SELECT 1 FROM dbo.Roles WHERE RoleCode = N'User');
             UPDATE dbo.Users SET PasswordHash = N'{hash}' WHERE UserID = '{FollowerCentralDatabase.User}';
             INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
             VALUES ('{Employee}', N'employee', N'EMPLOYEE', N'موظف', N'x', 1, 0, SYSUTCDATETIME());
             INSERT INTO dbo.UserRoles (UserID, RoleID, AssignedAt) SELECT '{Employee}', RoleID, SYSUTCDATETIME() FROM dbo.Roles WHERE RoleCode = N'User';
             INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt) VALUES ('{Employee}', '{FollowerCentralDatabase.Branch}', 1, SYSUTCDATETIME());
             INSERT INTO dbo.UserMobilePhones (UserID, Phone, UpdatedByID)
             VALUES ('{Employee}', N'0591111111', '{Employee}'), ('{FollowerCentralDatabase.User}', N'0592222222', '{Employee}');
             """);

        var platform = app.Services.GetRequiredService<PlatformDatabase>();
        await platform.MigrateAsync(CancellationToken.None);
        using var scope = app.Services.CreateScope();
        var vendor = scope.ServiceProvider.GetRequiredService<VendorService>();
        await vendor.SetVendorUserAsync("vendor", "Vendor-pass-123", CancellationToken.None);
        var vendorId = (await vendor.VerifyVendorAsync("vendor", "Vendor-pass-123", null, CancellationToken.None))!.Value;
        var (license, _) = await vendor.IssueAsync(
            vendorId, new NewLicenseInput("شركة التجربة", "Central", 5, 5, null, null, server, null, central.Name, "sa", sa), null, CancellationToken.None);
        await using var connection = await platform.OpenAsync(CancellationToken.None);
        await using var company = new SqlCommand(
            """
            INSERT INTO dbo.Companies (CompanyID, LicenseID, Name, BusinessID, JoinCodeProtected, JoinCodeHash, CompanyKeyHash, ActivatedByDeviceID)
            VALUES (NEWID(), @license, N'شركة التجربة', @business, N'x', CRYPT_GEN_RANDOM(32), CRYPT_GEN_RANDOM(32), NEWID());
            """,
            connection);
        company.Parameters.AddWithValue("@license", license);
        company.Parameters.AddWithValue("@business", FollowerCentralDatabase.Business);
        await company.ExecuteNonQueryAsync();
    }

    /// <summary>التسجيل السحابي وما يعتمد عليه.</summary>
    internal static void AddCloud(IServiceCollection services)
    {
        services.AddHttpClient();
        services.AddSingleton<XtraPOS.Api.Data.Central.CentralMigrationRunner>();
        services.AddScoped<XtraPOS.Api.Sync.CentralDatabaseService>();
        services.AddSingleton<LicenseSigner>();
        services.AddScoped<LicenseService>();
        XtraPOS.Api.Cloud.CloudServices.Add(services);
    }

    internal static async Task<WebApplication> StartAsync(string server, string sa, string platformName = Platform)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WhatsApp:AppSecret"] = "secret",
            ["WhatsApp:WebhookVerifyToken"] = "verify",
            ["WhatsApp:BusinessNumber"] = "972593676848",
            ["Platform:Server"] = server,
            ["Platform:Database"] = platformName,
            ["Platform:User"] = "sa",
            ["Platform:Password"] = sa,
        });
        var data = Directory.CreateTempSubdirectory().FullName;
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.Configure<XtraPOS.Api.Configuration.SqlServerOptions>(options =>
        {
            options.Server = server;
            options.Database = "XtraPOS_Branch_Test_StaffEntryUnused";
            options.User = "sa";
            options.Password = sa;
        });
        builder.Services.AddSingleton<SqlConnectionFactory>();
        builder.Services.AddSingleton(services => new XtraPOS.Api.Sync.CentralConnectionFileStore(services.GetRequiredService<IDataProtectionProvider>(), data));
        builder.Services.AddScoped<XtraPOS.Api.Sync.SyncEndpointStore>();
        builder.Services.AddSingleton<PasswordService>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.Configure<PlatformOptions>(builder.Configuration.GetSection(PlatformOptions.Section));
        builder.Services.AddSingleton<PlatformDatabase>();
        builder.Services.AddScoped<VendorService>();
        builder.Services.AddScoped<WhatsAppInbox>();
        builder.Services.AddSingleton<WhatsAppCodeStore>();
        builder.Services.AddSingleton<WhatsAppAppLinks>();
        builder.Services.AddSingleton<StaffPhoneEntries>();
        builder.Services.AddSingleton(new XtraPOS.Api.Membership.MembershipCodeSecrets(data));
        builder.Services.AddSingleton(new XtraPOS.Api.Membership.MembershipRelay(data));
        builder.Services.AddSingleton<CentralHostPairings>();
        builder.Services.AddSingleton<CentralHostThrottle>();
        builder.Services.AddScoped<CompanyCentralResolver>();
        builder.Services.AddScoped<CentralHostIdentity>();
        AddCloud(builder.Services);
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        var app = builder.Build();
        app.UseAuthentication();
        app.MapCentralHostEndpoints(centralHostOnly: false);
        app.MapWhatsAppWebhookEndpoints();
        app.MapCloudEndpoints();
        app.Urls.Clear();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }
}
