using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Subscriptions;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>بوابة الاشتراك كاملة عبر HTTP على قاعدة مؤقتة ومزودين محليين. لا خصم حقيقي ولا رسالة حقيقية.</summary>
public sealed class PortalFlowTests
{
    private const long Price = 120_000;

    private static HttpContent Webhook(object value, out string signature, string? key = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value);
        signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key ?? FakeProviders.Key), body)).ToLowerInvariant();
        return new ByteArrayContent(body);
    }

    private static async Task<HttpStatusCode> NotifyAsync(PortalTestSite site, string reference, string? key = null, string type = "charge.success", object? extra = null)
    {
        var client = site.Client("161.35.20.140");
        client.Site = null;
        var content = Webhook(new { @event = type, data = new { reference, transaction_reference = reference, status = "success", extra } }, out var signature, key);
        return (await client.SendAsync(HttpMethod.Post, "/api/payments/lahza/webhook", content, request => request.Headers.Add("x-lahza-signature", signature))).StatusCode;
    }

    private static ActivationRequest Activation(string code, int devices = 1, int branches = 1)
    {
        var ids = Enumerable.Range(0, branches).Select(_ => Guid.NewGuid()).ToList();
        var points = Enumerable.Range(0, devices).Select(number => new ActivationDevice(Guid.NewGuid(), ids[number % branches], "Computer", number + 1, "كاونتر " + (number + 1))).ToList();
        return new ActivationRequest(code, Guid.NewGuid(), "محل الاختبار", null, null, null, points[0].DeviceId, ids.Select((id, index) => new ActivationBranch(id, "فرع " + (index + 1))).ToList(), points);
    }

    private static async Task<(PortalClient Client, Guid Subscription, string Code)> SubscribedAsync(PortalTestSite site, string phone, Guid plan, int branches = 1, int devices = 2, long amount = Price)
    {
        var client = await site.Client().SignInAsync(phone);
        var (order, reference) = await client.CheckoutAsync(client.Order(plan, amount, branches: branches, devices: devices));
        site.Providers.Pay(reference);
        Assert.Equal("Paid", (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("status").GetString());
        await site.RunJobsAsync();
        var subscription = (await client.GetAsync("/api/account/subscriptions"))[0].GetProperty("subscriptionId").GetGuid();
        return (client, subscription, (await client.PostAsync($"/api/account/subscriptions/{subscription}/code")).GetProperty("code").GetString()!);
    }

    [Fact]
    public async Task New_customer_pays_and_activates_with_the_existing_license_system()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = site.Client();
        Assert.True((await client.GetAsync("/api/account/config")).GetProperty("enabled").GetBoolean());
        Assert.Equal(1, (await client.GetAsync("/api/account/plans")).GetArrayLength());
        Assert.Equal(Price + 12_000, (await client.PostAsync("/api/account/quote", new { orderType = "New", planId = plan, branches = 1, devices = 3 })).GetProperty("totalMinor").GetInt64());

        await client.SignInAsync("0599123456");
        var (order, reference) = await client.CheckoutAsync(client.Order(plan, Price));
        Assert.Equal("120000", site.Providers.Checkouts[reference].GetProperty("amount").GetString());
        Assert.False(site.Providers.Checkouts[reference].TryGetProperty("card", out _));
        // العودة قبل الدفع: لا شيء يصدر.
        Assert.Equal("AwaitingPayment", (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("status").GetString());
        site.Providers.Pay(reference);
        Assert.Equal(HttpStatusCode.OK, await NotifyAsync(site, reference));
        await site.RunJobsAsync();
        var done = await client.GetAsync($"/api/account/orders/{order}");
        Assert.Equal("Fulfilled", done.GetProperty("status").GetString());

        var subscription = (await client.GetAsync("/api/account/subscriptions"))[0];
        Assert.Equal("Unused", subscription.GetProperty("status").GetString());
        var id = subscription.GetProperty("subscriptionId").GetGuid();
        var code = (await client.PostAsync($"/api/account/subscriptions/{id}/code")).GetProperty("code").GetString()!;
        var preview = await site.WithAsync<LicenseService, LicensePreview>(licenses => licenses.PreviewAsync(code, null, default));
        Assert.Equal("محل الاختبار", preview.CompanyName);
        await site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code), null, default));
        var active = (await client.GetAsync("/api/account/subscriptions"))[0];
        Assert.Equal("Active", active.GetProperty("status").GetString());
        Assert.Equal(1, active.GetProperty("usedDevices").GetInt32());
        await client.PostAsync($"/api/account/subscriptions/{id}/code", expected: 409);
        // الرمز استُعمل: لا يُستعمل ثانية لشركة أخرى.
        await Assert.ThrowsAsync<PlatformException>(() => site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code), null, default)));
        Assert.Equal("Subscribed", Assert.Single((await client.GetAsync("/api/account/me")).GetProperty("notices").EnumerateArray()).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Codes_fall_back_to_sms_expire_and_work_once_from_the_same_browser()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var client = site.Client();
        site.Providers.WhatsAppDown = true;
        var refused = await client.PostAsync("/api/account/otp/send", new { phone = "0599000001", channel = "whatsapp" }, 503);
        Assert.Equal("sms", refused.GetProperty("data").GetProperty("otherChannel").GetString());
        var sent = await client.PostAsync("/api/account/otp/send", new { phone = "0599000001", channel = "sms" });
        Assert.Equal("0599 000 001", sent.GetProperty("phone").GetString());
        var challengeId = sent.GetProperty("challengeId").GetGuid();
        await client.PostAsync("/api/account/otp/send", new { phone = "0599000001", channel = "sms" }, 429);

        Assert.Equal("CODE_EXPIRED", (await site.Client().PostAsync("/api/account/otp/verify", new { challengeId, code = FakeProviders.Code }, 400)).GetProperty("code").GetString());
        Assert.Equal("CODE_WRONG", (await client.PostAsync("/api/account/otp/verify", new { challengeId, code = "000000" }, 400)).GetProperty("code").GetString());
        await client.GetAsync("/api/account/me", 401);
        await client.PostAsync("/api/account/otp/verify", new { challengeId, code = "٢٤٦٨١٠" });
        await client.GetAsync("/api/account/me");
        Assert.Equal("CODE_EXPIRED", (await client.PostAsync("/api/account/otp/verify", new { challengeId, code = FakeProviders.Code }, 400)).GetProperty("code").GetString());

        var second = await client.PostAsync("/api/account/otp/send", new { phone = "0599000002", channel = "sms" });
        await site.SqlAsync("UPDATE dbo.PortalOtpChallenges SET ExpiresAt = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE Status = N'Pending';");
        Assert.Equal("CODE_EXPIRED", (await client.PostAsync("/api/account/otp/verify", new { challengeId = second.GetProperty("challengeId").GetGuid(), code = FakeProviders.Code }, 400)).GetProperty("code").GetString());
        // لا رمز في القاعدة بأي شكل.
        Assert.Equal(0, await site.ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PortalOtpChallenges WHERE CodeHash IS NOT NULL;"));
    }

    [Fact]
    public async Task Guessing_and_flooding_are_stopped()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var client = site.Client();
        var id = (await client.PostAsync("/api/account/otp/send", new { phone = "0599000003" })).GetProperty("challengeId").GetGuid();
        var tries = await Task.WhenAll(Enumerable.Range(0, 20).Select(number => client.SendAsync(HttpMethod.Post, "/api/account/otp/verify", new { challengeId = id, code = $"1000{number:D2}" })));
        Assert.All(tries, item => Assert.Equal(HttpStatusCode.BadRequest, item.StatusCode));
        Assert.Equal(PortalOtpService.MaxAttempts, await site.ScalarAsync<int>("SELECT Attempts FROM dbo.PortalOtpChallenges;"));
        // حتى الرمز الصحيح بعد استنفاد المحاولات.
        await client.PostAsync("/api/account/otp/verify", new { challengeId = id, code = FakeProviders.Code }, 400);

        var sent = 0;
        for (var number = 10; number < 24; number++)
        {
            if ((await client.SendAsync(HttpMethod.Post, "/api/account/otp/send", new { phone = $"05990001{number}" })).IsSuccessStatusCode) sent++;
        }

        Assert.Equal(PortalOtpService.DevicePerHour - 1, sent);
        Assert.True(await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.LicenseEvents WHERE EventType = N'PortalOtpBlocked';") > 0);
    }

    [Fact]
    public async Task Google_sign_in_needs_this_browser_and_never_merges_by_email()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;

        async Task<string> GoogleAsync(PortalClient client, string subject, string email, string purpose = "login", PortalClient? returnTo = null, string? nonce = null, string audience = "google-client")
        {
            var start = await client.SendAsync(HttpMethod.Get, $"/api/account/oauth/google/start?purpose={purpose}");
            var location = start.Headers.Location!;
            if (!location.IsAbsoluteUri || location.Host != "accounts.google.com") return location.ToString();
            var query = HttpUtility.ParseQueryString(location.Query);
            Assert.Equal("S256", query["code_challenge_method"]);
            Assert.Equal(PortalTestSite.Origin + "/api/account/oauth/google/callback", query["redirect_uri"]);
            var token = $"{subject}|{email}|{nonce ?? query["nonce"]}|{audience}";
            var back = await (returnTo ?? client).SendAsync(HttpMethod.Get, $"/api/account/oauth/google/callback?code={Uri.EscapeDataString(token)}&state={query["state"]}");
            return back.Headers.Location!.ToString();
        }

        var first = site.Client();
        Assert.Equal("/account", await GoogleAsync(first, "g-1", "a@example.com"));
        var profile = (await first.GetAsync("/api/account/me")).GetProperty("profile");
        Assert.Equal("Google", profile.GetProperty("identities")[0].GetProperty("provider").GetString());

        // البريد نفسه بمعرّف مختلف: حساب آخر لا دمج.
        var second = site.Client();
        await GoogleAsync(second, "g-2", "a@example.com");
        Assert.Equal(2, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PortalAccounts;"));
        // العودة في متصفح آخر، أو nonce أو جمهور مختلف: مرفوضة.
        Assert.Contains("error=", await GoogleAsync(site.Client(), "g-3", "b@example.com", returnTo: site.Client()));
        Assert.Contains("error=", await GoogleAsync(site.Client(), "g-3", "b@example.com", nonce: "other"));
        Assert.Contains("error=", await GoogleAsync(site.Client(), "g-3", "b@example.com", audience: "someone-else"));
        Assert.Equal(2, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PortalAccounts;"));

        // ربط Google بحساب هاتف: نجاح لوسيلة حرة، ورفض لوسيلة لها حساب.
        var phone = await site.Client().SignInAsync("0599000004");
        Assert.Contains("IDENTITY_TAKEN", await GoogleAsync(phone, "g-1", "a@example.com", "link"));
        Assert.Equal("/account", await GoogleAsync(phone, "g-9", "c@example.com", "link"));
        Assert.Equal(2, (await phone.GetAsync("/api/account/me")).GetProperty("profile").GetProperty("identities").GetArrayLength());
        await site.SqlAsync("UPDATE dbo.PortalSessions SET VerifiedAt = DATEADD(HOUR, -1, SYSUTCDATETIME());");
        Assert.Contains("VERIFY_AGAIN", await GoogleAsync(phone, "g-10", "d@example.com", "link"));
        Assert.Equal("/account?error=PROVIDER_OFF", (await phone.SendAsync(HttpMethod.Get, "/api/account/oauth/apple/start")).Headers.Location!.ToString());
    }

    [Fact]
    public async Task Changing_phone_needs_fresh_proof_and_the_new_number()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var client = await site.Client().SignInAsync("0599000005");
        var other = await site.Client("10.0.0.2").SignInAsync("0599000006");
        await site.SqlAsync("UPDATE dbo.PortalSessions SET VerifiedAt = DATEADD(HOUR, -1, SYSUTCDATETIME()); UPDATE dbo.PortalOtpChallenges SET CreatedAt = DATEADD(MINUTE, -5, CreatedAt);");
        await client.PostAsync("/api/account/otp/send", new { purpose = "ChangePhone", phone = "0599000007" }, 403);
        var step = await client.PostAsync("/api/account/otp/send", new { purpose = "StepUp", phone = "0599000007" });
        Assert.Equal("0599 000 005", step.GetProperty("phone").GetString());
        await client.PostAsync("/api/account/otp/verify", new { purpose = "StepUp", challengeId = step.GetProperty("challengeId").GetGuid(), code = FakeProviders.Code });

        async Task ChangeAsync(string phone, int expected)
        {
            var sent = await client.PostAsync("/api/account/otp/send", new { purpose = "ChangePhone", phone });
            await client.PostAsync("/api/account/otp/verify", new { purpose = "ChangePhone", challengeId = sent.GetProperty("challengeId").GetGuid(), code = FakeProviders.Code }, expected);
        }

        await ChangeAsync("0599000006", 409);
        await ChangeAsync("0599000007", 200);
        Assert.Equal("0599 000 007", (await client.GetAsync("/api/account/me")).GetProperty("profile").GetProperty("phone").GetString());
        await other.GetAsync("/api/account/me");
    }

    [Fact]
    public async Task Passkey_signs_the_customer_in_once_per_challenge()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var client = await site.Client().SignInAsync("0599000008");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credential = RandomNumberGenerator.GetBytes(16);
        var options = await client.PostAsync("/api/account/passkeys/options");
        await client.PostAsync("/api/account/passkeys", PortalClient.Registration(options.GetProperty("challenge").GetString()!, key, credential));
        var phone = site.Client();
        var challenge = (await phone.PostAsync("/api/account/passkeys/login-options")).GetProperty("challenge").GetString()!;
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var answer = PortalClient.Assertion(challenge, key, credential);
        await phone.PostAsync("/api/account/passkeys/login", answer);
        await phone.GetAsync("/api/account/me");
        await site.Client().PostAsync("/api/account/passkeys/login", answer, 401);
        var next = (await phone.PostAsync("/api/account/passkeys/login-options")).GetProperty("challenge").GetString()!;
        await site.Client().PostAsync("/api/account/passkeys/login", PortalClient.Assertion(next, stranger, credential), 401);
        await site.Client().PostAsync("/api/account/passkeys/login", new { challenge = "x", id = "%%%", signature = "!" }, 401);
    }

    [Fact]
    public async Task Price_from_the_browser_is_never_used()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000009");
        var refused = await client.PostAsync("/api/account/orders", client.Order(plan, 100), 409);
        Assert.Equal("PRICE_CHANGED", refused.GetProperty("code").GetString());
        Assert.Equal(Price, refused.GetProperty("data").GetProperty("quote").GetProperty("totalMinor").GetInt64());
        await client.PostAsync("/api/account/orders", client.Order(plan, Price, currency: "JOD"), 409);
        await client.PostAsync("/api/account/orders", client.Order(plan, Price, branches: 2), 400);
        await client.PostAsync("/api/account/orders", client.Order(plan, Price, devices: 11), 400);
        await client.PostAsync("/api/account/orders", client.Order(plan, Price, devices: -1), 400);
        await client.PostAsync("/api/account/orders", client.Order(Guid.NewGuid(), Price), 400);
        Assert.Empty(site.Providers.Checkouts);

        // تغيير السعر بعد إنشاء الطلب لا يغيّر الطلب.
        var (order, reference) = await client.CheckoutAsync(client.Order(plan, Price));
        await site.SqlAsync("UPDATE dbo.SubscriptionPlans SET PriceMinor = 999999;");
        site.Providers.Pay(reference);
        await client.GetAsync($"/api/account/orders/{order}");
        await site.RunJobsAsync();
        Assert.Equal(Price, (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("amountMinor").GetInt64());
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
    }

    [Fact]
    public async Task Same_click_and_same_webhook_many_times_issue_one_license()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000010");
        var body = client.Order(plan, Price, key: Guid.NewGuid());
        var clicks = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostAsync("/api/account/orders", body)));
        Assert.Single(clicks.Select(item => item.GetProperty("orderId").GetGuid()).Distinct());
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.SubscriptionOrders;"));
        var order = clicks[0].GetProperty("orderId").GetGuid();
        var reference = await site.ScalarAsync<string>("SELECT TOP (1) Reference FROM dbo.SubscriptionPayments WHERE Status = N'Pending';");
        site.Providers.Pay(reference);
        var answers = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => NotifyAsync(site, reference)));
        Assert.All(answers, item => Assert.Equal(HttpStatusCode.OK, item));
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PaymentInbox;"));
        // إشعارات مختلفة النص للدفعة نفسها، ومنفّذون متوازون، وتحديثات من العميل.
        await Task.WhenAll(Enumerable.Range(0, 6).Select(number => NotifyAsync(site, reference, extra: number)));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => site.RunJobsAsync()).Concat(Enumerable.Range(0, 6).Select(_ => (Task)client.GetAsync($"/api/account/orders/{order}"))));
        await site.RunJobsAsync();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => site.WithAsync<PortalLicenseService>(licenses => licenses.FulfillAsync(order, default))));
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.FinancialLedger WHERE EntryType = N'PaymentConfirmed';"));
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PortalNotices;"));
    }

    [Fact]
    public async Task Reading_an_order_while_its_payment_is_written_never_shows_an_error()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var client = await site.Client().SignInAsync("0599000041");
        var (order, reference) = await client.CheckoutAsync(client.Order(await site.PlanAsync(), Price));
        await using var connection = new SqlConnection(site.Database.ConnectionString(site.Database.Database));
        await connection.OpenAsync();
        for (var round = 0; round < 5; round++)
        {
            // ترتيب كتابة الدفعة نفسه: الدفعة ثم الطلب. القارئ يمسكهما بالعكس، فيختاره SQL Server ضحية للتشابك.
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (var payment = new SqlCommand("SET DEADLOCK_PRIORITY HIGH; UPDATE dbo.SubscriptionPayments SET CheckedAt = NULL WHERE Reference = @reference;", connection, transaction))
            {
                payment.Parameters.AddWithValue("@reference", reference);
                await payment.ExecuteNonQueryAsync();
            }

            var reads = Enumerable.Range(0, 3).Select(_ => client.GetAsync($"/api/account/orders/{order}")).ToArray();
            await Task.Delay(400);
            await using (var item = new SqlCommand("UPDATE dbo.SubscriptionOrders SET PaidAt = NULL WHERE OrderID = @order;", connection, transaction))
            {
                item.Parameters.AddWithValue("@order", order);
                await item.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
            Assert.All(await Task.WhenAll(reads), item => Assert.Equal("AwaitingPayment", item.GetProperty("status").GetString()));
        }
    }

    [Fact]
    public async Task Forged_or_misleading_webhooks_change_nothing()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000011");
        var (_, reference) = await client.CheckoutAsync(client.Order(plan, Price));
        Assert.Equal(HttpStatusCode.Unauthorized, await NotifyAsync(site, reference, key: "sk_test_attacker"));
        var stranger = site.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.SendAsync(HttpMethod.Post, "/api/payments/lahza/webhook", new { @event = "charge.success", data = new { reference } })).StatusCode);
        Assert.Equal(0, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PaymentInbox;"));
        // موقّع لكنه يدّعي نجاحاً لا يؤكده المزود.
        Assert.Equal(HttpStatusCode.OK, await NotifyAsync(site, reference));
        await site.RunJobsAsync();
        Assert.Equal(0, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
        var big = new ByteArrayContent(new byte[PortalPaymentService.MaxWebhookBytes + 1]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await stranger.SendAsync(HttpMethod.Post, "/api/payments/lahza/webhook", big)).StatusCode);
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("domain")]
    [InlineData("order")]
    public async Task A_wrong_payment_waits_for_the_owner_and_issues_nothing(string wrong)
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000012");
        var (order, reference) = await client.CheckoutAsync(client.Order(plan, Price));
        site.Providers.Pay(reference, amount: wrong == "amount" ? 1_200 : null, currency: wrong == "currency" ? "JOD" : null, domain: wrong == "domain" ? "live" : null, orderId: wrong == "order" ? Guid.NewGuid().ToString() : null);
        var view = await client.GetAsync($"/api/account/orders/{order}");
        await site.RunJobsAsync();
        Assert.Equal("Review", view.GetProperty("paymentStatus").GetString());
        Assert.False(view.GetProperty("canPay").GetBoolean());
        await client.PostAsync($"/api/account/orders/{order}/pay", expected: 409);
        Assert.Equal(0, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AdminAlerts WHERE AlertKey LIKE N'review:%';"));
    }

    [Fact]
    public async Task An_old_payment_never_pays_for_another_order()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000013");
        var (_, first) = await client.CheckoutAsync(client.Order(plan, Price));
        site.Providers.Pay(first, transactionId: "555");
        await NotifyAsync(site, first);
        await site.RunJobsAsync();
        var (order, second) = await client.CheckoutAsync(client.Order(plan, Price));
        site.Providers.Pay(second, transactionId: "555");
        Assert.Equal("Review", (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("paymentStatus").GetString());
        await site.RunJobsAsync();
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
        // المالك نفسه لا يستطيع قبول معاملة مستعملة.
        var owner = await site.OwnerAsync();
        var payment = await site.ScalarAsync<Guid>($"SELECT PaymentID FROM dbo.SubscriptionPayments WHERE Reference = N'{second}';");
        await owner.PostAsync($"/api/vendor/payments/{payment}/accept", new { reason = "محاولة" }, 409);
    }

    [Fact]
    public async Task Failed_pending_retry_and_late_success()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000014");
        var (order, first) = await client.CheckoutAsync(client.Order(plan, Price));
        site.Providers.Pay(first, status: "pending");
        Assert.Equal("Pending", (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("paymentStatus").GetString());
        site.Providers.Pay(first, status: "failed");
        await site.DueNowAsync();
        await site.WithAsync<PortalPaymentService>(payments => payments.CheckDueAsync(default));
        var failed = await client.GetAsync($"/api/account/orders/{order}");
        Assert.Equal("Failed", failed.GetProperty("paymentStatus").GetString());
        Assert.True(failed.GetProperty("canPay").GetBoolean());
        var second = (await client.PostAsync($"/api/account/orders/{order}/pay")).GetProperty("checkoutUrl").GetString()!["https://checkout.lahza.io/".Length..];
        Assert.NotEqual(first, second);
        site.Providers.Pay(second);
        await client.GetAsync($"/api/account/orders/{order}");
        // نجحت الأولى متأخرة أيضاً: تُراجع وتُسترد، ولا ترخيص ثانياً.
        site.Providers.Pay(first);
        await NotifyAsync(site, first);
        await site.RunJobsAsync();
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
        Assert.Equal("DUPLICATE", await site.ScalarAsync<string>($"SELECT ReviewReason FROM dbo.SubscriptionPayments WHERE Reference = N'{first}';"));
    }

    [Fact]
    public async Task Paid_but_not_issued_is_retried_without_paying_again()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000015");
        var (order, reference) = await client.CheckoutAsync(client.Order(plan, Price));
        site.Providers.Pay(reference);
        // انقطاع بعد الدفع وقبل الترخيص.
        await site.SqlAsync("CREATE TRIGGER dbo.TR_Break ON dbo.Licenses AFTER INSERT AS THROW 51999, N'broken', 1;");
        await client.GetAsync($"/api/account/orders/{order}");
        await site.RunJobsAsync();
        var delayed = await client.GetAsync($"/api/account/orders/{order}");
        Assert.True(delayed.GetProperty("delayed").GetBoolean());
        Assert.False(delayed.GetProperty("canPay").GetBoolean());
        await client.PostAsync($"/api/account/orders/{order}/pay", expected: 409);
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AdminAlerts;"));
        await site.SqlAsync("DROP TRIGGER dbo.TR_Break;");
        await site.DueNowAsync();
        await site.RunJobsAsync();
        Assert.Equal("Fulfilled", (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("status").GetString());
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
    }

    [Fact]
    public async Task Provider_outage_keeps_the_payment_open_and_reconciliation_finds_it()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var client = await site.Client().SignInAsync("0599000016");
        var (order, reference) = await client.CheckoutAsync(client.Order(plan, Price));
        site.Providers.Pay(reference);
        site.Providers.LahzaDown = true;
        Assert.Equal("Pending", (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("paymentStatus").GetString());
        await client.PostAsync("/api/account/orders", client.Order(plan, Price), 502);
        site.Providers.LahzaDown = false;
        site.Providers.Transactions["VP-9-UNKNOWN"] = new { id = "1", reference = "VP-9-UNKNOWN", status = "success", amount = 5, currency = "ILS", domain = "test" };
        site.Providers.Transactions["shop-other"] = new { id = "2", reference = "shop-other", status = "success", amount = 5, currency = "ILS", domain = "test" };
        await site.WithAsync<PortalPaymentService>(payments => payments.ReconcileAsync(DateTime.UtcNow.AddDays(-7), default));
        await site.RunJobsAsync();
        Assert.Equal("Fulfilled", (await client.GetAsync($"/api/account/orders/{order}")).GetProperty("status").GetString());
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AdminAlerts WHERE AlertKey = N'unknown:VP-9-UNKNOWN';"));
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AdminAlerts;"));
    }

    [Fact]
    public async Task Renewal_and_upgrade_extend_the_same_license()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var (client, id, code) = await SubscribedAsync(site, "0599000017", plan);
        await site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code, devices: 2), null, default));
        var before = await site.ScalarAsync<DateTime>("SELECT ExpiresAt FROM dbo.Licenses;");
        await client.PostAsync("/api/account/quote", new { orderType = "Renewal", subscriptionId = id, branches = 1, devices = 1 }, 409);
        var (order, reference) = await client.CheckoutAsync(client.Order(plan, Price, "Renewal", subscription: id));
        site.Providers.Pay(reference);
        await client.GetAsync($"/api/account/orders/{order}");
        await site.RunJobsAsync();
        await site.RunJobsAsync();
        Assert.Equal(before.AddMonths(12), await site.ScalarAsync<DateTime>("SELECT ExpiresAt FROM dbo.Licenses;"));

        var quote = await client.PostAsync("/api/account/quote", new { orderType = "Upgrade", subscriptionId = id, branches = 1, devices = 4 });
        var amount = quote.GetProperty("totalMinor").GetInt64();
        Assert.InRange(amount, 47_000, 49_500);
        (order, reference) = await client.CheckoutAsync(client.Order(plan, amount, "Upgrade", devices: 4, subscription: id));
        site.Providers.Pay(reference);
        await client.GetAsync($"/api/account/orders/{order}");
        await site.RunJobsAsync();
        Assert.True(await site.ScalarAsync<int>("SELECT MaxDevices FROM dbo.Licenses;") == 4, await site.JobsTextAsync());
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Companies;"));

        // منتهٍ منذ شهر: يتجدد من اليوم، ولا ترقية قبل التجديد.
        await site.SqlAsync("UPDATE dbo.Licenses SET ExpiresAt = DATEADD(MONTH, -1, SYSUTCDATETIME());");
        Assert.Equal("Expired", (await client.GetAsync("/api/account/subscriptions"))[0].GetProperty("status").GetString());
        await client.PostAsync("/api/account/quote", new { orderType = "Upgrade", subscriptionId = id, branches = 1, devices = 5 }, 409);
        (order, reference) = await client.CheckoutAsync(client.Order(plan, Price + 24_000, "Renewal", devices: 4, subscription: id));
        site.Providers.Pay(reference);
        await client.GetAsync($"/api/account/orders/{order}");
        await site.RunJobsAsync();
        Assert.Equal(DateTime.UtcNow.Date.AddMonths(12), await site.ScalarAsync<DateTime>("SELECT ExpiresAt FROM dbo.Licenses;"));
        // دائم أو موقوف: لا يُباع له تجديد.
        await site.SqlAsync("UPDATE dbo.Licenses SET ExpiresAt = NULL;");
        await client.PostAsync("/api/account/quote", new { orderType = "Renewal", subscriptionId = id, branches = 1, devices = 4 }, 409);
    }

    [Fact]
    public async Task Limits_hold_when_activating_and_resuming_devices()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var (client, id, code) = await SubscribedAsync(site, "0599000018", await site.PlanAsync());
        await Assert.ThrowsAsync<PlatformException>(() => site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code, devices: 3), null, default)));
        await Assert.ThrowsAsync<PlatformException>(() => site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code, devices: 2, branches: 2), null, default)));
        await site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code, devices: 2), null, default));
        var device = (await client.GetAsync($"/api/account/subscriptions/{id}/devices"))[0].GetProperty("deviceId").GetGuid();
        await client.PostAsync($"/api/account/subscriptions/{id}/devices/{device}/stop");
        await site.SqlAsync("INSERT INTO dbo.CompanyDevices (DeviceID, CompanyID, BranchID, Kind, Name) SELECT TOP (1) NEWID(), CompanyID, BranchID, N'Phone', N'بديل' FROM dbo.CompanyDevices;");
        await client.PostAsync($"/api/account/subscriptions/{id}/devices/{device}/resume", expected: 409);
        await client.PostAsync($"/api/account/subscriptions/{id}/devices/{Guid.NewGuid()}/stop", expected: 404);
    }

    [Fact]
    public async Task A_customer_never_reaches_another_customers_data()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var (owner, id, code) = await SubscribedAsync(site, "0599000019", plan);
        await site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code), null, default));
        var order = (await owner.GetAsync("/api/account/orders"))[0].GetProperty("orderId").GetGuid();
        var device = (await owner.GetAsync($"/api/account/subscriptions/{id}/devices"))[0].GetProperty("deviceId").GetGuid();
        var stranger = await site.Client("10.0.0.7").SignInAsync("0599000020");
        Assert.Equal(0, (await stranger.GetAsync("/api/account/subscriptions")).GetArrayLength());
        Assert.Equal(0, (await stranger.GetAsync("/api/account/orders")).GetArrayLength());
        await stranger.GetAsync($"/api/account/orders/{order}", 404);
        await stranger.PostAsync($"/api/account/orders/{order}/pay", expected: 404);
        await stranger.GetAsync($"/api/account/subscriptions/{id}/devices", 404);
        await stranger.PostAsync($"/api/account/subscriptions/{id}/code", expected: 404);
        await stranger.PostAsync($"/api/account/subscriptions/{id}/transfer", expected: 404);
        await stranger.PostAsync($"/api/account/subscriptions/{id}/devices/{device}/stop", expected: 404);
        await stranger.PostAsync("/api/account/orders", stranger.Order(plan, Price, "Renewal", subscription: id), 404);
        foreach (var path in new[] { "me", "subscriptions", "orders" }) await site.Client("10.0.0.8").GetAsync("/api/account/" + path, 401);
        foreach (var path in new[] { "licenses", "dashboard", "payments", "leads", "audit" }) await stranger.GetAsync("/api/vendor/" + path, 401);
    }

    [Fact]
    public async Task Requests_from_other_sites_are_refused()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var client = await site.Client().SignInAsync("0599000021");
        foreach (var origin in new[] { "cross-site", "same-site", "none" })
        {
            client.Site = origin;
            Assert.Equal("BAD_ORIGIN", (await client.PostAsync("/api/account/logout", expected: 403)).GetProperty("code").GetString());
            await client.PostAsync("/api/vendor/login", new { username = "owner", password = "x" }, 403);
        }

        client.Site = null;
        await client.PostAsync("/api/account/logout", expected: 403);
        await PortalClient.ReadAsync(await client.SendAsync(HttpMethod.Post, "/api/account/logout", new { }, request => request.Headers.Add("Origin", "https://evil.example")), 403);
        await client.GetAsync("/api/account/me");
        await PortalClient.ReadAsync(await client.SendAsync(HttpMethod.Post, "/api/account/logout", new { }, request => request.Headers.Add("Origin", PortalTestSite.Origin)), 200);
        await client.GetAsync("/api/account/me", 401);
    }

    [Fact]
    public async Task Sales_staff_see_their_own_work_only_and_cannot_touch_money_or_licenses()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var owner = await site.OwnerAsync();
        async Task<(Guid Id, PortalClient Client)> SellerAsync(string name, string address)
        {
            var id = (await owner.PostAsync("/api/vendor/sales-users", new { username = name, displayName = name, password = "Seller-pass-1", isActive = true, commissionBasisPoints = 1000, permissions = new[] { "Leads", "Customers", "Commissions" } })).GetProperty("id").GetGuid();
            var client = site.Client(address);
            await client.PostAsync("/api/vendor/login", new { username = name, password = "Seller-pass-1" });
            return (id, client);
        }

        var (sellerId, seller) = await SellerAsync("rami", "10.1.0.1");
        var (_, rival) = await SellerAsync("nour", "10.1.0.2");
        Assert.Equal("Sales", (await seller.GetAsync("/api/vendor/me")).GetProperty("role").GetString());
        foreach (var path in new[] { "licenses", "events", "dashboard", "payments", "audit", "ledger", "offers", "sales-users", "notice-days" }) await seller.GetAsync("/api/vendor/" + path, 403);
        await seller.PostAsync("/api/vendor/licenses", new { companyName = "مجاني", kind = "Standalone", maxBranches = 1, maxDevices = 1 }, 403);
        await seller.PostAsync("/api/vendor/plans", new { plan = PortalRulesTests.Plan() }, 403);
        await seller.PostAsync("/api/vendor/offers", new { offer = new { name = "x" } }, 403);
        await seller.PostAsync("/api/vendor/sales-users", new { id = sellerId, commissionBasisPoints = 5000, isActive = true }, 403);
        await seller.PostAsync($"/api/vendor/commissions/{Guid.NewGuid()}/pay", expected: 403);
        await seller.PostAsync($"/api/vendor/payments/{Guid.NewGuid()}/refund", new { reason = "سبب" }, 403);

        var lead = (await seller.PostAsync("/api/vendor/leads", new { companyName = "محل زبون", phone = "0599", planId = plan, branches = 1, devices = 2 })).GetProperty("id").GetGuid();
        Assert.Equal(0, (await rival.GetAsync("/api/vendor/leads")).GetArrayLength());
        await rival.PostAsync("/api/vendor/leads", new { leadId = lead, companyName = "مسروق" }, 404);
        await rival.PostAsync($"/api/vendor/leads/{lead}/link", expected: 404);
        var link = (await seller.PostAsync($"/api/vendor/leads/{lead}/link")).GetProperty("url").GetString()!;
        var token = link[(link.IndexOf("offer=", StringComparison.Ordinal) + 6)..];
        var customer = site.Client("10.1.0.9");
        Assert.Equal("محل زبون", (await customer.GetAsync("/api/account/offer/" + token)).GetProperty("companyName").GetString());
        await customer.SignInAsync("0599000022");
        var (order, reference) = await customer.CheckoutAsync(customer.Order(plan, Price, salesLink: token));
        site.Providers.Pay(reference);
        await customer.GetAsync($"/api/account/orders/{order}");
        await site.RunJobsAsync();
        Assert.Equal("Paid", (await seller.GetAsync("/api/vendor/leads"))[0].GetProperty("stage").GetString());
        var commission = (await seller.GetAsync("/api/vendor/commissions"))[0];
        Assert.Equal(12_000, commission.GetProperty("amountMinor").GetInt64());
        Assert.Equal(0, (await rival.GetAsync("/api/vendor/commissions")).GetArrayLength());
        Assert.Equal(1, (await seller.GetAsync("/api/vendor/sales-customers")).GetArrayLength());
        Assert.Equal(0, (await rival.GetAsync("/api/vendor/sales-customers")).GetArrayLength());

        // إلغاء صلاحية ثم إيقاف الموظف يسريان فوراً على الجلسة المفتوحة.
        await owner.PostAsync("/api/vendor/sales-users", new { id = sellerId, displayName = "rami", isActive = true, commissionBasisPoints = 1000, permissions = new[] { "Leads" } });
        await seller.GetAsync("/api/vendor/commissions", 403);
        await owner.PostAsync("/api/vendor/sales-users", new { id = sellerId, displayName = "rami", isActive = false, commissionBasisPoints = 1000, permissions = new[] { "Leads" } });
        await seller.GetAsync("/api/vendor/leads", 401);
    }

    [Fact]
    public async Task Owner_money_actions_need_a_security_key_and_are_audited()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var plan = await site.PlanAsync();
        var (client, id, _) = await SubscribedAsync(site, "0599000023", plan);
        var payment = await site.ScalarAsync<Guid>("SELECT PaymentID FROM dbo.SubscriptionPayments;");
        var weak = await site.OwnerAsync(mfa: false);
        await weak.GetAsync("/api/vendor/licenses");
        Assert.Equal("MFA_REQUIRED", (await weak.PostAsync($"/api/vendor/payments/{payment}/refund", new { reason = "طلب العميل" }, 403)).GetProperty("code").GetString());
        await weak.PostAsync("/api/vendor/passkeys/options", new { password = "wrong" }, 401);
        await weak.EnrollVendorKeyAsync(site.OwnerPassword);

        // بعد تسجيل المفتاح: كلمة المرور وحدها لا تفتح شيئاً، والجلسات القديمة بلا مفتاح تتوقف.
        var again = site.Client("10.9.9.8");
        var step = await again.PostAsync("/api/vendor/login", new { username = "owner", password = site.OwnerPassword });
        await again.GetAsync("/api/vendor/licenses", 401);
        var challenge = step.GetProperty("passkey").GetProperty("challenge").GetString()!;
        await again.PostAsync("/api/vendor/login/passkey", weak.VendorAnswer(challenge));
        await again.GetAsync("/api/vendor/licenses");
        await site.Client().PostAsync("/api/vendor/login/passkey", weak.VendorAnswer(challenge), 401);

        await again.PostAsync($"/api/vendor/payments/{payment}/refund", new { reason = "" }, 400);
        await again.PostAsync($"/api/vendor/payments/{payment}/refund", new { reason = "طلب العميل" });
        await again.PostAsync($"/api/vendor/payments/{payment}/refund", new { reason = "طلب العميل" }, 409);
        Assert.Equal(1, site.Providers.RefundCalls);
        site.Providers.Refunds[await site.ScalarAsync<string>("SELECT Reference FROM dbo.SubscriptionPayments;")] = "processed";
        await site.DueNowAsync();
        await site.WithAsync<PortalPaymentService>(payments => payments.CheckDueAsync(default));
        Assert.Equal("Refunded", await site.ScalarAsync<string>("SELECT Status FROM dbo.SubscriptionOrders;"));

        var license = await site.ScalarAsync<Guid>("SELECT LicenseID FROM dbo.Licenses;");
        await PortalClient.ReadAsync(await again.SendAsync(HttpMethod.Put, $"/api/vendor/licenses/{license}", new { maxBranches = 1, maxDevices = 9, reason = "تعويض" }), 204);
        var audit = (await again.GetAsync("/api/vendor/audit")).EnumerateArray().First(item => item.GetProperty("action").GetString() == "LicenseUpdated");
        Assert.Equal("owner", audit.GetProperty("actor").GetString());
        Assert.Equal("تعويض", audit.GetProperty("reason").GetString());
        Assert.Contains("\"MaxDevices\":2", audit.GetProperty("beforeJson").GetString());
        Assert.Contains("\"MaxDevices\":9", audit.GetProperty("afterJson").GetString());
        foreach (var table in new[] { "AdminAudit", "FinancialLedger" })
        {
            await Assert.ThrowsAsync<SqlException>(() => site.SqlAsync($"DELETE FROM dbo.{table};"));
            await Assert.ThrowsAsync<SqlException>(() => site.SqlAsync($"UPDATE dbo.{table} SET Actor = N'x';"));
        }

        Assert.Equal(id, (await client.GetAsync("/api/account/subscriptions"))[0].GetProperty("subscriptionId").GetGuid());
        await again.GetAsync("/api/vendor/dashboard");
        await again.GetAsync("/api/vendor/ledger");
        Assert.Equal(1, (await again.GetAsync("/api/vendor/payments")).GetArrayLength());
    }

    [Fact]
    public async Task Existing_licenses_keep_working_and_can_join_an_account()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var owner = await site.OwnerAsync();
        var issued = await owner.PostAsync("/api/vendor/licenses", new { companyName = "شركة قديمة", kind = "Standalone", maxBranches = 1, maxDevices = 3 });
        var code = issued.GetProperty("code").GetString()!;
        var license = issued.GetProperty("licenseId").GetGuid();
        await site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code), null, default));
        var link = (await owner.PostAsync($"/api/vendor/licenses/{license}/claim-link", new { reason = "ربط أول مرة" })).GetProperty("url").GetString()!;
        var token = link[(link.IndexOf("claim=", StringComparison.Ordinal) + 6)..];
        var client = await site.Client().SignInAsync("0599000024");
        Assert.Equal("شركة قديمة", (await client.PostAsync("/api/account/claim", new { token })).GetProperty("companyName").GetString());
        await client.PostAsync("/api/account/claim", new { token }, 400);
        var subscription = (await client.GetAsync("/api/account/subscriptions"))[0];
        Assert.Equal("Active", subscription.GetProperty("status").GetString());

        // نقل الملكية: برابط من صاحبها بعد تأكيد حديث.
        var transfer = (await client.PostAsync($"/api/account/subscriptions/{subscription.GetProperty("subscriptionId").GetGuid()}/transfer")).GetProperty("url").GetString()!;
        var buyer = await site.Client("10.0.0.3").SignInAsync("0599000025");
        await buyer.PostAsync("/api/account/claim", new { token = transfer[(transfer.IndexOf("claim=", StringComparison.Ordinal) + 6)..] });
        Assert.Equal(0, (await client.GetAsync("/api/account/subscriptions")).GetArrayLength());
        Assert.Equal(1, (await buyer.GetAsync("/api/account/subscriptions")).GetArrayLength());
    }

    [Fact]
    public async Task Unused_portal_codes_expire_and_are_replaced()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var (client, id, code) = await SubscribedAsync(site, "0599000026", await site.PlanAsync());
        Assert.Equal(code, (await client.PostAsync($"/api/account/subscriptions/{id}/code")).GetProperty("code").GetString());
        await site.SqlAsync("UPDATE dbo.Licenses SET CodeExpiresAt = DATEADD(MINUTE, -1, SYSUTCDATETIME());");
        await Assert.ThrowsAsync<PlatformException>(() => site.WithAsync<LicenseService>(licenses => licenses.PreviewAsync(code, null, default)));
        await Assert.ThrowsAsync<PlatformException>(() => site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(code), null, default)));
        var fresh = (await client.PostAsync($"/api/account/subscriptions/{id}/code")).GetProperty("code").GetString()!;
        Assert.NotEqual(code, fresh);
        await site.WithAsync<LicenseService>(licenses => licenses.ActivateAsync(Activation(fresh), null, default));
        Assert.Equal(0, await site.ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.Subscriptions WHERE CodeProtected LIKE N'%{fresh}%';"));
    }

    [Fact]
    public async Task Reminders_are_sent_once_per_day_setting()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        await SubscribedAsync(site, "0599000027", await site.PlanAsync());
        async Task<int> ScanAsync(int daysLeft)
        {
            await site.SqlAsync($"UPDATE dbo.Licenses SET ExpiresAt = DATEADD(DAY, {daysLeft}, CONVERT(date, SYSUTCDATETIME()));");
            await Task.WhenAll(site.WithAsync<PortalNotifier>(notifier => notifier.ScanExpiringAsync(default)), site.WithAsync<PortalNotifier>(notifier => notifier.ScanExpiringAsync(default)));
            return await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PortalNotices WHERE Kind = N'Expiring';");
        }

        Assert.Equal(0, await ScanAsync(31));
        Assert.Equal(1, await ScanAsync(30));
        Assert.Equal(1, await ScanAsync(30));
        Assert.Equal(2, await ScanAsync(7));
        await site.RunJobsAsync();
        // لا قناة إرسال مُعدّة: تُغلق المهمة بسبب واضح ويبقى الإشعار في الحساب.
        Assert.Equal(0, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PlatformJobs WHERE Status <> N'Done' AND Status <> N'Skipped';"));
    }

    [Fact]
    public async Task Closed_portal_sells_nothing_but_the_vendor_page_works()
    {
        await using var site = await PortalTestSite.CreateAsync(settings => settings["Subscriptions:Enabled"] = "false");
        if (site is null) return;
        Assert.False((await site.Client().GetAsync("/api/account/config")).GetProperty("enabled").GetBoolean());
        await site.Client().GetAsync("/api/account/plans", 503);
        await site.Client().PostAsync("/api/account/otp/send", new { phone = "0599000028" }, 503);
        Assert.Equal(HttpStatusCode.NotFound, await NotifyAsync(site, "x"));
        await (await site.OwnerAsync()).GetAsync("/api/vendor/licenses");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Central_plan_gets_its_own_database_and_a_login_that_reaches_nothing_else(bool limitedHost)
    {
        // حساب الموقع على خادم القواعد: مدير كامل، أو بأقل صلاحية تكفي (الموصى به).
        var host = "host_" + Guid.NewGuid().ToString("N")[..8];
        var hostPassword = "Zk1!" + Guid.NewGuid().ToString("N");
        await using var site = await PortalTestSite.CreateAsync(settings =>
        {
            settings["Subscriptions:CentralHosting:Server"] = "localhost";
            settings["Subscriptions:CentralHosting:User"] = limitedHost ? host : "sa";
            settings["Subscriptions:CentralHosting:Password"] = limitedHost ? hostPassword : Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD");
        });
        if (site is null) return;
        if (limitedHost) await site.SqlAsync($"USE master; CREATE LOGIN [{host}] WITH PASSWORD = N'{hostPassword}'; ALTER SERVER ROLE dbcreator ADD MEMBER [{host}]; GRANT ALTER ANY LOGIN TO [{host}];");
        var plan = await site.PlanAsync(item => item with { Kind = "Central", MaxBranches = 5 });
        string? database = null;
        try
        {
            var (_, _, code) = await SubscribedAsync(site, "0599000029", plan, branches: 2, devices: 3, amount: Price + 60_000 + 12_000);
            var setup = await site.WithAsync<LicenseService, SetupLicense>(licenses => licenses.SetupAsync(code, null, default, PlatformRules.EulaVersion));
            database = setup.CentralDatabase;
            Assert.StartsWith("XtraPOS_Central_C", database);
            var login = new Sync.SqlEndpointSettings("Central", "Remote", setup.CentralServer!, null, setup.CentralPort, database!, "Sql", setup.CentralUser, setup.CentralPassword, true, true);
            // ما يفعله حاسوب العميل عند الإعداد، بحسابه المحدود.
            await site.WithAsync<Sync.CentralDatabaseService>(centrals => centrals.CreateIfMissingAsync(login, default));
            await using var connection = new SqlConnection(login.BuildConnectionString("master"));
            await connection.OpenAsync();
            await using var visible = new SqlCommand("SELECT STRING_AGG(name, N',') FROM sys.databases WHERE database_id > 4;", connection);
            if (!limitedHost) Assert.Equal(database, await visible.ExecuteScalarAsync());
            await using var admin = new SqlCommand("SELECT IS_SRVROLEMEMBER('sysadmin') + IS_SRVROLEMEMBER('dbcreator');", connection);
            Assert.Equal(0, await admin.ExecuteScalarAsync());
            await using var other = new SqlCommand($"SELECT COUNT(*) FROM [{site.Database.Database}].dbo.Licenses;", connection);
            await Assert.ThrowsAsync<SqlException>(() => other.ExecuteScalarAsync());
        }
        finally
        {
            SqlConnection.ClearAllPools();
            if (database is not null)
            {
                await site.SqlAsync($"USE master; ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; DROP LOGIN [{database}];");
            }

            if (limitedHost) await site.SqlAsync($"USE master; DROP LOGIN [{host}];");
        }
    }

    [Fact]
    public async Task A_restored_backup_keeps_orders_licenses_and_the_one_license_rule()
    {
        await using var site = await PortalTestSite.CreateAsync();
        if (site is null) return;
        var (client, id, _) = await SubscribedAsync(site, "0599000030", await site.PlanAsync());
        var name = site.Database.Database;
        await site.SqlAsync($"BACKUP DATABASE [{name}] TO DISK = N'/var/opt/mssql/data/{name}.bak' WITH INIT, CHECKSUM;");
        await site.SqlAsync("UPDATE dbo.Licenses SET MaxDevices = 77;");
        SqlConnection.ClearAllPools();
        await site.SqlAsync($"USE master; ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [{name}] FROM DISK = N'/var/opt/mssql/data/{name}.bak' WITH REPLACE, CHECKSUM; ALTER DATABASE [{name}] SET MULTI_USER;");
        SqlConnection.ClearAllPools();
        Assert.Equal(2, (await client.GetAsync("/api/account/subscriptions"))[0].GetProperty("maxDevices").GetInt32());
        await client.PostAsync($"/api/account/subscriptions/{id}/code");
        await site.SqlAsync("UPDATE dbo.PlatformJobs SET Status = N'Waiting', NextAttemptAt = SYSUTCDATETIME();");
        await site.RunJobsAsync();
        Assert.Equal(1, await site.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Licenses;"));
        await Assert.ThrowsAsync<SqlException>(() => site.SqlAsync("DELETE FROM dbo.FinancialLedger;"));
    }
}
