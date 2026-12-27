using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;
using XtraPOS.Api.Subscriptions;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Tests;

/// <summary>Twilio وLahza وGoogle/Apple محلياً، بشكل أجوبتهم الموثقة. لا يُتصل بأي خدمة حقيقية.</summary>
internal sealed class FakeProviders : HttpMessageHandler
{
    public const string Key = "sk_test_local_only";
    public const string Code = "246810";
    public readonly ConcurrentDictionary<string, JsonElement> Checkouts = new();
    public readonly ConcurrentDictionary<string, object> Transactions = new();
    public readonly ConcurrentDictionary<string, string> Refunds = new();
    public readonly ConcurrentDictionary<string, bool> Codes = new();
    public readonly ConcurrentBag<string> Channels = [];
    public bool WhatsAppDown, LahzaDown;
    public int RefundCalls, VerifyCalls;
    private int nextId = 9000;

    public void Pay(string reference, long? amount = null, string? currency = null, string status = "success", string? domain = null, string? transactionId = null, string? orderId = null)
    {
        var checkout = Checkouts[reference];
        Transactions[reference] = new
        {
            id = transactionId ?? Interlocked.Increment(ref nextId).ToString(), reference, status, domain,
            amount = amount ?? long.Parse(checkout.GetProperty("amount").GetString()!), currency = currency ?? checkout.GetProperty("currency").GetString(),
            metadata = new[] { orderId is null ? checkout.GetProperty("metadata").GetString() : JsonSerializer.Serialize(new { order_id = orderId }) },
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        if (request.RequestUri.Host == "verify.twilio.com") return Twilio(path, System.Web.HttpUtility.ParseQueryString(body));
        if (request.RequestUri.Host == "oauth2.googleapis.com" || request.RequestUri.Host == "appleid.apple.com")
        {
            return Json(200, new { id_token = System.Web.HttpUtility.ParseQueryString(body)["code"] });
        }

        Assert(request.Headers.Authorization?.Parameter == Key);
        if (LahzaDown) throw new HttpRequestException("down");
        if (path == "/transaction/initialize")
        {
            var data = JsonDocument.Parse(body).RootElement.Clone();
            var reference = data.GetProperty("reference").GetString()!;
            Checkouts[reference] = data;
            return Json(200, new { status = true, data = new { authorization_url = "https://checkout.lahza.io/" + reference, access_code = "x", reference } });
        }

        if (path.StartsWith("/transaction/verify/", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref VerifyCalls);
            return Transactions.TryGetValue(path["/transaction/verify/".Length..], out var found) ? Json(200, new { status = true, data = found }) : Json(404, new { status = false });
        }

        if (path == "/transaction") return Json(200, new { status = true, data = Transactions.Values });
        if (path == "/refund" && request.Method == HttpMethod.Post)
        {
            Interlocked.Increment(ref RefundCalls);
            // كما يفعل المزود الحقيقي: المرجع مقبول ورقم المعاملة مرفوض.
            if (!Transactions.ContainsKey(JsonDocument.Parse(body).RootElement.GetProperty("transaction").GetString()!)) return Json(400, new { status = false, message = "Transaction not found" });
            return Json(200, new { status = true, data = new { status = "pending" } });
        }

        if (path == "/refund")
        {
            var reference = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"]!;
            return Json(200, new { status = true, data = Refunds.TryGetValue(reference, out var status) ? new[] { new { status } } : [] });
        }

        return Json(404, new { status = false });
    }

    private HttpResponseMessage Twilio(string path, System.Collections.Specialized.NameValueCollection form)
    {
        if (path.EndsWith("/Verifications", StringComparison.Ordinal))
        {
            Channels.Add(form["Channel"]!);
            if (WhatsAppDown && form["Channel"] == "whatsapp") return Json(400, new { code = 60200, status = "failed" });
            Codes[form["To"]!] = true;
            return Json(201, new { status = "pending" });
        }

        if (!Codes.ContainsKey(form["To"]!)) return Json(404, new { code = 20404 });
        if (form["Code"] != Code) return Json(200, new { status = "pending" });
        Codes.TryRemove(form["To"]!, out _);
        return Json(200, new { status = "approved" });
    }

    private static HttpResponseMessage Json(int status, object value) => new((HttpStatusCode)status) { Content = JsonContent.Create(value) };
    private static void Assert(bool ok) { if (!ok) throw new InvalidOperationException("Unexpected credentials."); }
}

/// <summary>رمز هوية وهمي: subject|email|nonce|audience. التحقق الحقيقي من التوقيع مختبر في MembershipOidc.</summary>
internal sealed class FakeIdTokens : IMembershipIdTokenValidator
{
    public Task<MembershipProviderClaims> ValidateAsync(string provider, string idToken, string audience, string nonce, CancellationToken cancellationToken)
    {
        var parts = idToken.Split('|');
        if (parts[2] != nonce || parts[3] != audience) throw new MembershipException("MEMBERSHIP_PROVIDER_NONCE");
        return Task.FromResult(new MembershipProviderClaims(provider, parts[0], provider, audience, DateTime.UtcNow.AddMinutes(5), nonce, parts[1], true));
    }
}

/// <summary>موقع كامل للبوابة داخل الاختبار، على قاعدة منصّة مؤقتة. يحتاج MSSQL_SA_PASSWORD وإلا تُتخطى اختباراته.</summary>
internal sealed class PortalTestSite : IAsyncDisposable
{
    public const string Origin = "https://test-pos.sharbelfashion.com";
    public readonly FakeProviders Providers = new();
    public WebApplication App { get; private set; } = null!;
    public PlatformOptions Database { get; private set; } = null!;
    public string OwnerPassword { get; } = "Owner-password-1";

    public static async Task<PortalTestSite?> CreateAsync(Action<Dictionary<string, string?>>? configure = null)
    {
        var password = Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD");
        if (string.IsNullOrWhiteSpace(password)) return null;
        var site = new PortalTestSite
        {
            Database = new PlatformOptions
            {
                Server = Environment.GetEnvironmentVariable("SqlServer__Server")?.Trim() is { Length: > 0 } server ? server : "localhost",
                Database = "XtraPOS_Platform_Test_" + Guid.NewGuid().ToString("N")[..8], User = "sa", Password = password,
            },
        };
        var settings = new Dictionary<string, string?>
        {
            ["Subscriptions:Enabled"] = "true",
            ["Subscriptions:PublicOrigin"] = Origin,
            ["Subscriptions:Otp:ApiKeySid"] = "SKlocal",
            ["Subscriptions:Otp:ApiKeySecret"] = "local",
            ["Subscriptions:Otp:ServiceSid"] = "VAlocal",
            ["Subscriptions:Google:ClientId"] = "google-client",
            ["Subscriptions:Google:ClientSecret"] = "local",
            ["Subscriptions:Lahza:SecretKey"] = FakeProviders.Key,
            ["Subscriptions:Lahza:EmailRequired"] = "false",
        };
        configure?.Invoke(settings);
        site.Start(settings);
        await site.App.Services.GetRequiredService<PlatformDatabase>().MigrateAsync(default);
        await site.App.StartAsync();
        return site;
    }

    private void Start(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Staging" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddDataProtection();
        builder.Services.AddAuthentication().AddCookie(VendorService.Scheme, options => options.Cookie.Name = "XtraPOS.Vendor");
        builder.Services.AddSingleton(Options.Create(Database));
        builder.Services.AddSingleton<PlatformDatabase>();
        builder.Services.AddSingleton<PasswordService>();
        builder.Services.AddSingleton<LicenseSigner>();
        builder.Services.AddSingleton<CentralMigrationRunner>();
        builder.Services.AddScoped<CentralDatabaseService>();
        builder.Services.AddScoped<VendorService>();
        builder.Services.AddScoped<LicenseService>();
        builder.Services.AddScoped<MembershipCodeExchange>();
        builder.Services.AddScoped<IMembershipIdTokenValidator, FakeIdTokens>();
        builder.Services.AddSingleton<IWhatsAppVerificationProvider, UnconfiguredWhatsAppProvider>();
        builder.Services.AddSubscriptionPortal(builder.Configuration, builder.Environment);
        // الاختبار يشغّل المهام بنفسه في اللحظة التي يريدها.
        builder.Services.Remove(builder.Services.Single(item => item.ImplementationType == typeof(SubscriptionWorker)));
        foreach (var name in new[] { "Lahza", "TwilioVerify", "MembershipOidc" }) builder.Services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => Providers).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        App = builder.Build();
        App.Use((context, next) =>
        {
            // حد الطلبات لكل عنوان مشترك في العملية كلها، فلكل موقع اختبار عناوينه.
            context.Connection.RemoteIpAddress = new IPAddress(MD5.HashData(Encoding.UTF8.GetBytes(Database.Database + context.Request.Headers["X-Test-Address"].FirstOrDefault())));
            return next();
        });
        App.MapVendorEndpoints();
        App.MapPortalEndpoints();
    }

    public PortalClient Client(string address = "10.0.0.1") => new(App.GetTestServer(), address);

    public async Task<T> WithAsync<TService, T>(Func<TService, Task<T>> action) where TService : notnull
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public Task WithAsync<TService>(Func<TService, Task> action) where TService : notnull => WithAsync<TService, bool>(async service =>
    {
        await action(service);
        return true;
    });

    public Task RunJobsAsync() => WithAsync<PortalJobRunner>(runner => runner.RunAsync(default));

    /// <summary>حالة المهام الخلفية نصاً، ليظهر السبب في رسالة الاختبار إن لم تُنفّذ مهمة.</summary>
    public Task<string> JobsTextAsync() => ScalarAsync<string>("SELECT ISNULL(STRING_AGG(CONCAT(Kind, N' ', Status, N' attempts=', Attempts, N' next=', NextAttemptAt, N' now=', SYSUTCDATETIME(), N' ', LastError), NCHAR(10)), N'no jobs') FROM dbo.PlatformJobs;");

    /// <summary>كل المهام المؤجلة تصبح مستحقة الآن.</summary>
    public Task DueNowAsync() => SqlAsync("UPDATE dbo.PlatformJobs SET NextAttemptAt = DATEADD(SECOND, -2, SYSUTCDATETIME()) WHERE Status = N'Waiting'; UPDATE dbo.SubscriptionPayments SET NextCheckAt = DATEADD(SECOND, -2, SYSUTCDATETIME()) WHERE NextCheckAt IS NOT NULL;");

    public async Task<Guid> PlanAsync(Func<Plan, Plan>? change = null)
    {
        var plan = PortalRulesTests.Plan() with { PlanId = Guid.Empty };
        return await WithAsync<PortalCatalog, Guid>(catalog => catalog.SavePlanAsync(change is null ? plan : change(plan), "test", new Actor("test", null), default));
    }

    public async Task SqlAsync(string sql)
    {
        await using var connection = new SqlConnection(Database.ConnectionString(Database.Database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new SqlConnection(Database.ConnectionString(Database.Database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public async Task<PortalClient> OwnerAsync(bool mfa = true)
    {
        await WithAsync<VendorService>(vendors => vendors.SetVendorUserAsync("owner", OwnerPassword, default));
        var client = Client("10.9.9.9");
        await client.PostAsync("/api/vendor/login", new { username = "owner", password = OwnerPassword });
        if (mfa) await client.EnrollVendorKeyAsync(OwnerPassword);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(Database.ConnectionString("master"));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $"""
            IF DB_ID(N'{Database.Database}') IS NOT NULL
            BEGIN ALTER DATABASE [{Database.Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database.Database}]; END;
            """, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>متصفح بسيط: كوكيز، ومصدر الصفحة، وعنوان.</summary>
internal sealed class PortalClient(TestServer server, string address)
{
    public readonly Dictionary<string, string> Cookies = new(StringComparer.Ordinal);
    public string? Site = "same-origin";
    private ECDsa? vendorKey;
    private byte[]? vendorCredential;

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, Action<HttpRequestMessage>? change = null)
    {
        using var client = server.CreateClient();
        client.BaseAddress = new Uri(PortalTestSite.Origin);
        using var request = new HttpRequestMessage(method, path);
        if (body is HttpContent content) request.Content = content;
        else if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("X-Test-Address", address);
        if (Site is not null) request.Headers.Add("Sec-Fetch-Site", Site);
        if (Cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(item => $"{item.Key}={item.Value}")));
        change?.Invoke(request);
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var value in values)
            {
                var pair = value.Split(';')[0].Split('=', 2);
                if (pair[1].Length == 0) Cookies.Remove(pair[0]);
                else Cookies[pair[0]] = pair[1];
            }
        }

        return response;
    }

    public async Task<JsonElement> GetAsync(string path, int expected = 200) => await ReadAsync(await SendAsync(HttpMethod.Get, path), expected);
    public async Task<JsonElement> PostAsync(string path, object? body = null, int expected = 200) => await ReadAsync(await SendAsync(HttpMethod.Post, path, body ?? new { }), expected);

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response, int expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Xunit.Assert.True((int)response.StatusCode == expected || (expected == 200 && (int)response.StatusCode == 204), $"{(int)response.StatusCode} (expected {expected}): {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<PortalClient> SignInAsync(string phone)
    {
        var sent = await PostAsync("/api/account/otp/send", new { phone, channel = "whatsapp" });
        await PostAsync("/api/account/otp/verify", new { challengeId = sent.GetProperty("challengeId").GetGuid(), code = FakeProviders.Code });
        return this;
    }

    public object Order(Guid plan, long amount, string type = "New", int branches = 1, int devices = 2, Guid? subscription = null, Guid? key = null, string currency = "ILS", string? salesLink = null, string company = "محل الاختبار") =>
        new { orderType = type, planId = plan, subscriptionId = subscription, branches, devices, companyName = company, idempotencyKey = key ?? Guid.NewGuid(), expectedAmountMinor = amount, expectedCurrency = currency, salesLink };

    /// <summary>طلب جديد حتى صفحة الدفع. يعيد رقم الطلب ومرجع الدفع.</summary>
    public async Task<(Guid Order, string Reference)> CheckoutAsync(object order)
    {
        var ticket = await PostAsync("/api/account/orders", order);
        return (ticket.GetProperty("orderId").GetGuid(), ticket.GetProperty("checkoutUrl").GetString()!["https://checkout.lahza.io/".Length..]);
    }

    public async Task EnrollVendorKeyAsync(string password)
    {
        vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        vendorCredential = RandomNumberGenerator.GetBytes(16);
        var options = await PostAsync("/api/vendor/passkeys/options", new { password });
        await PostAsync("/api/vendor/passkeys", new { name = "test", answer = Registration(options.GetProperty("challenge").GetString()!, vendorKey, vendorCredential) });
    }

    public object VendorAnswer(string challenge) => Assertion(challenge, vendorKey!, vendorCredential!);

    public static object Registration(string challenge, ECDsa key, byte[] credential) => new
    {
        challenge, id = PasskeyCeremony.Encode(credential),
        clientDataJSON = PasskeyCeremony.Encode(Encoding.UTF8.GetBytes(PasskeyCeremonyTests.Client("webauthn.create", PasskeyCeremony.Decode(challenge)))),
        attestationObject = PasskeyCeremonyTests.Attestation(key, credential, 0x45),
    };

    public static object Assertion(string challenge, ECDsa key, byte[] credential)
    {
        var client = PasskeyCeremonyTests.Client("webauthn.get", PasskeyCeremony.Decode(challenge));
        var auth = PasskeyCeremonyTests.Authenticator(0x05);
        return new
        {
            challenge, id = PasskeyCeremony.Encode(credential), clientDataJSON = PasskeyCeremony.Encode(Encoding.UTF8.GetBytes(client)),
            authenticatorData = PasskeyCeremony.Encode(auth), signature = PasskeyCeremony.Encode(PasskeyCeremonyTests.Sign(key, auth, client)),
        };
    }
}
