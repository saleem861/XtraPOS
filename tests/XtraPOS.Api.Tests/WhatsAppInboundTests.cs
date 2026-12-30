using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Endpoints;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>تحقق الزبون برسالة واتساب منه إلى رقم VellPOS (25 ديسمبر 2026).</summary>
public class WhatsAppInboundTests
{
    private const string Number = "972500000000";
    private static readonly DateTime Now = new(2026, 12, 25, 19, 0, 0, DateTimeKind.Utc);

    private static byte[] Payload(string text, string? from = "970591111111", string phoneNumberId = "PNID")
    {
        var message = new Dictionary<string, object> { ["id"] = "wamid.1", ["timestamp"] = "1", ["type"] = "text", ["text"] = new { body = text } };
        if (from is not null) message["from"] = from;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            @object = "whatsapp_business_account",
            entry = new[] { new { id = "1", changes = new[] { new { field = "messages", value = new { metadata = new { phone_number_id = phoneNumberId }, messages = new[] { message } } } } } },
        });
    }

    private static string Sign(byte[] body, string secret) => "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();

    [Fact]
    public void Message_with_the_code_verifies_the_sender_number_once()
    {
        var store = new WhatsAppCodeStore();
        var business = Guid.NewGuid();
        var started = store.Start(business, Number, Now)!;
        Assert.StartsWith($"https://wa.me/{Number}?text=", started.Link);
        Assert.Contains(started.Code, Uri.UnescapeDataString(started.Link));
        Assert.Equal("Pending", store.Read(started.Id, business, Now)!.Status);

        var message = Assert.Single(WhatsAppWebhook.TextMessages(Payload("كود التحقق " + started.Code.ToLowerInvariant()), "PNID"));
        Assert.True(store.Receive(message, Now.AddMinutes(1)));
        Assert.Equal(new WhatsAppCodeView("Verified", "+970591111111"), store.Read(started.Id, business, Now.AddMinutes(1)));

        // رسالة ثانية من رقم آخر بالكود نفسه لا تغيّر الرقم، وشركة أخرى لا تقرأه.
        Assert.False(store.Receive(message with { From = "+972522222222" }, Now.AddMinutes(1)));
        Assert.Equal("+970591111111", store.Read(started.Id, business, Now.AddMinutes(1))!.PhoneE164);
        Assert.Null(store.Read(started.Id, Guid.NewGuid(), Now.AddMinutes(1)));
    }

    [Fact]
    public async Task Waiting_read_answers_the_moment_the_message_arrives()
    {
        var store = new WhatsAppCodeStore();
        var business = Guid.NewGuid();
        var started = store.Start(business, "972593676848", DateTime.UtcNow)!;

        // لا رسالة: ينتظر المهلة ثم يجيب «لم تصل».
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("Pending", (await store.WaitAsync(started.Id, business, TimeSpan.FromMilliseconds(150), CancellationToken.None))!.Status);
        Assert.True(clock.ElapsedMilliseconds >= 100);

        // الرسالة تصل أثناء الانتظار: الجواب فوري، لا بعد انتهاء المهلة.
        var waiting = store.WaitAsync(started.Id, business, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        Assert.True(store.Receive(new WhatsAppInboundMessage("+970591111111", started.Code), DateTime.UtcNow));
        var view = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("Verified", "+970591111111"), (view!.Status, view.PhoneE164));

        // كود وصلت رسالته أو كود مجهول: لا انتظار.
        Assert.Equal("Verified", (await store.WaitAsync(started.Id, business, TimeSpan.FromSeconds(30), CancellationToken.None))!.Status);
        Assert.Null(await store.WaitAsync(Guid.NewGuid(), business, TimeSpan.FromSeconds(30), CancellationToken.None));
    }

    [Fact]
    public void Expired_unknown_or_numberless_messages_do_not_verify()
    {
        var store = new WhatsAppCodeStore();
        var business = Guid.NewGuid();
        var started = store.Start(business, Number, Now)!;
        Assert.False(store.Receive(new WhatsAppInboundMessage("+970591111111", "مرحبا"), Now));
        Assert.False(store.Receive(new WhatsAppInboundMessage("+970591111111", "VP-AAAAAAAA"), Now));
        Assert.False(store.Receive(Assert.Single(WhatsAppWebhook.TextMessages(Payload(started.Code, from: null), "PNID")), Now));
        Assert.Equal("NoNumber", store.Read(started.Id, business, Now)!.Status);
        Assert.False(store.Receive(new WhatsAppInboundMessage("+970591111111", started.Code), Now.Add(WhatsAppCodeStore.Lifetime)));
        Assert.Null(store.Read(started.Id, business, Now.Add(WhatsAppCodeStore.Lifetime)));
    }

    [Fact]
    public void Palestinian_numbers_are_looked_up_under_both_prefixes()
    {
        var forms = WhatsAppPhoneForms.For("+972591111111");
        Assert.Equal("0591111111", forms.Local);
        Assert.Equal(["+970591111111", "+972591111111"], forms.E164);
        Assert.Contains("0591111111", forms.Phones);
        Assert.Contains("00970591111111", forms.Phones);
        Assert.Equal(["0591111111"], forms.CustomerNumbers);
        var other = WhatsAppPhoneForms.For("+962791111111");
        Assert.Equal(["+962791111111"], other.E164);
        Assert.Empty(other.CustomerNumbers);
    }

    [Fact]
    public void Other_numbers_and_odd_payloads_are_ignored()
    {
        Assert.Empty(WhatsAppWebhook.TextMessages(Payload("x", phoneNumberId: "OTHER"), "PNID"));
        foreach (var odd in new[] { "", "[]", "{\"entry\":5}", "{\"entry\":[1,{\"changes\":[{\"field\":\"messages\",\"value\":null}]}]}" })
        {
            Assert.Empty(WhatsAppWebhook.TextMessages(Encoding.UTF8.GetBytes(odd), null));
        }
    }

    [Fact]
    public void Inbox_keeps_every_message_type_with_sender_name_and_time()
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            entry = new[]
            {
                new
                {
                    changes = new[]
                    {
                        new
                        {
                            field = "messages",
                            value = new
                            {
                                metadata = new { phone_number_id = "PNID" },
                                contacts = new[] { new { wa_id = "970591111111", profile = new { name = "أحمد" } } },
                                messages = new object[]
                                {
                                    new { id = "wamid.A", from = "970591111111", timestamp = "1798228800", type = "text", text = new { body = "مرحبا" } },
                                    new { id = "wamid.B", from = "970591111111", timestamp = "x", type = "image", image = new { id = "9" } },
                                    new { from = "970591111111", type = "text", text = new { body = "بلا معرف" } },
                                },
                            },
                        },
                    },
                },
            },
        });
        var found = WhatsAppWebhook.InboxMessages(body, "PNID");
        Assert.Equal(2, found.Count);
        Assert.Equal(new WhatsAppInboxMessage("wamid.A", "+970591111111", "أحمد", "text", "مرحبا", DateTimeOffset.FromUnixTimeSeconds(1798228800).UtcDateTime), found[0]);
        Assert.Equal(new WhatsAppInboxMessage("wamid.B", "+970591111111", "أحمد", "image", null, null), found[1]);
        Assert.Empty(WhatsAppWebhook.InboxMessages(body, "OTHER"));
        Assert.Empty(WhatsAppWebhook.InboxMessages(Encoding.UTF8.GetBytes("{\"entry\":5}"), null));
    }

    [Fact]
    public async Task Messages_that_are_not_codes_land_in_the_inbox_once()
    {
        var password = Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD");
        if (string.IsNullOrWhiteSpace(password)) return;
        var server = Environment.GetEnvironmentVariable("SqlServer__Server")?.Trim() is { Length: > 0 } named ? named : "localhost";
        var database = "XtraPOS_Platform_Test_Inbox";
        var master = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder { DataSource = server, InitialCatalog = "master", UserID = "sa", Password = password, TrustServerCertificate = true }.ConnectionString;
        async Task DropAsync()
        {
            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(master);
            await connection.OpenAsync();
            await using var drop = new Microsoft.Data.SqlClient.SqlCommand($"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END", connection);
            await drop.ExecuteNonQueryAsync();
        }

        await DropAsync();
        try
        {
            await using var app = await StartAsync(configured: true, new Dictionary<string, string?>
            {
                ["Platform:Server"] = server, ["Platform:Database"] = database, ["Platform:User"] = "sa", ["Platform:Password"] = password,
            });
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            async Task SendAsync(byte[] body)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, WhatsAppWebhookEndpoints.Path) { Content = new ByteArrayContent(body) };
                request.Headers.Add(WhatsAppWebhook.SignatureHeader, Sign(body, "secret"));
                Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(request)).StatusCode);
            }

            await SendAsync(Payload("مرحبا، متى تفتحون؟"));
            await SendAsync(Payload("مرحبا، متى تفتحون؟"));
            await SendAsync(Payload("كود التحقق VP-ABCD2345"));

            await using var scope = app.Services.CreateAsyncScope();
            var inbox = scope.ServiceProvider.GetRequiredService<XtraPOS.Api.Platform.WhatsAppInbox>();
            var page = await inbox.ListAsync(50, CancellationToken.None);
            var only = Assert.Single(page.Messages);
            Assert.Equal(("+970591111111", "text", "مرحبا، متى تفتحون؟", false), (only.FromE164, only.MessageType, only.Body, only.IsRead));
            Assert.Equal(1, page.Unread);
            await inbox.MarkReadAsync(only.InboxId, CancellationToken.None);
            page = await inbox.ListAsync(50, CancellationToken.None);
            Assert.True(page.Messages[0].IsRead);
            Assert.Equal(0, page.Unread);

            // الرد: بلا رمز إرسال على الموقع لا يُرسل شيء. الهدف رقم مرسل الرسالة ونافذة 24 ساعة مفتوحة، والرد المحفوظ يظهر صادراً مقروءاً.
            var sender = scope.ServiceProvider.GetRequiredService<XtraPOS.Api.Platform.WhatsAppReplySender>();
            Assert.False(sender.IsConfigured);
            Assert.Equal("NotConfigured", (await sender.SendAsync(only.InboxId, "أهلاً", "طارق", CancellationToken.None)).Code);
            Assert.Equal("Empty", (await sender.SendAsync(only.InboxId, "  ", "طارق", CancellationToken.None)).Code);
            Assert.Equal(("+970591111111", true), (await inbox.ReplyTargetAsync(only.InboxId, CancellationToken.None))!.Value);
            await inbox.SaveReplyAsync("wamid.reply-1", "+970591111111", "نفتح 9 صباحاً", "طارق", CancellationToken.None);
            await inbox.SaveReplyAsync("wamid.reply-1", "+970591111111", "نفتح 9 صباحاً", "طارق", CancellationToken.None);
            page = await inbox.ListAsync(50, CancellationToken.None);
            Assert.Equal(2, page.Messages.Count);
            var reply = page.Messages[0];
            Assert.Equal(("Out", "+970591111111", "طارق", "نفتح 9 صباحاً", true), (reply.Direction, reply.ToE164, reply.SentBy, reply.Body, reply.IsRead));
            Assert.Equal("In", page.Messages[1].Direction);
            Assert.Equal(0, page.Unread);
            Assert.Null(await inbox.ReplyTargetAsync(reply.InboxId, CancellationToken.None));
        }
        finally
        {
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
            await DropAsync();
        }
    }

    [Fact]
    public void Reply_reads_metas_answer_and_explains_a_refusal()
    {
        Assert.Equal("wamid.X1", XtraPOS.Api.Platform.WhatsAppReplySender.MetaMessageId("""{"messaging_product":"whatsapp","messages":[{"id":"wamid.X1"}]}"""));
        Assert.Null(XtraPOS.Api.Platform.WhatsAppReplySender.MetaMessageId("not json"));
        Assert.Equal(131047, XtraPOS.Api.Platform.WhatsAppReplySender.MetaErrorCode("""{"error":{"message":"Re-engagement message","code":131047}}"""));
        Assert.Null(XtraPOS.Api.Platform.WhatsAppReplySender.MetaErrorCode("{}"));
        Assert.Contains("24 ساعة", XtraPOS.Api.Platform.WhatsAppReplySender.RejectedMessage(131047));
        Assert.Contains("وسيلة الدفع", XtraPOS.Api.Platform.WhatsAppReplySender.RejectedMessage(131042));
        Assert.Contains("رمز الدخول", XtraPOS.Api.Platform.WhatsAppReplySender.RejectedMessage(190));
        Assert.Contains("999", XtraPOS.Api.Platform.WhatsAppReplySender.RejectedMessage(999));
    }

    [Fact]
    public async Task Webhook_answers_meta_and_accepts_only_signed_messages()
    {
        await using var app = await StartAsync(configured: true);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        Assert.Equal("123", await http.GetStringAsync(WhatsAppWebhookEndpoints.Path + "?hub.mode=subscribe&hub.verify_token=verify&hub.challenge=123"));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(WhatsAppWebhookEndpoints.Path + "?hub.mode=subscribe&hub.verify_token=no&hub.challenge=123")).StatusCode);

        var store = app.Services.GetRequiredService<WhatsAppCodeStore>();
        var business = Guid.NewGuid();
        var started = store.Start(business, Number, DateTime.UtcNow)!;
        var body = Payload(started.Code);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(http, body, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(http, body, Sign(body, "wrong")));
        Assert.Equal("Pending", store.Read(started.Id, business, DateTime.UtcNow)!.Status);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, body, Sign(body, "secret")));
        Assert.Equal("Verified", store.Read(started.Id, business, DateTime.UtcNow)!.Status);

        // تطبيق VELLPOS: بصمته في الرسالة نفسها، فيستلم مفتاح رقم المرسل، ومن ليس معه السر لا يستلم شيئاً.
        var secret = string.Concat(Enumerable.Repeat("ab", 32));
        var next = store.Start(business, Number, DateTime.UtcNow)!;
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync(WhatsAppWebhookEndpoints.AppLinkPath, new { secret })).StatusCode);
        var withApp = Payload($"{next.Code}\n{WhatsAppAppLinks.CodeOf(secret)}");
        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, withApp, Sign(withApp, "secret")));
        var linked = await (await http.PostAsJsonAsync(WhatsAppWebhookEndpoints.AppLinkPath, new { secret })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("0591111111", linked.GetProperty("phone").GetString());
        var key = WhatsAppAppOtp.PhoneKey(app.Services.GetRequiredService<XtraPOS.Api.Membership.MembershipCodeSecrets>().Find(business), "0591111111")!;
        Assert.Equal(Convert.ToBase64String(key), linked.GetProperty("key").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync(WhatsAppWebhookEndpoints.AppLinkPath, new { secret = new string('a', 64) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(WhatsAppWebhookEndpoints.AppLinkPath, new { secret = "x" })).StatusCode);
    }

    [Fact]
    public async Task Webhook_is_closed_without_the_server_secrets()
    {
        await using var app = await StartAsync(configured: false);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(WhatsAppWebhookEndpoints.Path + "?hub.mode=subscribe&hub.verify_token=&hub.challenge=1")).StatusCode);
        var body = Payload("x");
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(http, body, Sign(body, "")));
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient http, byte[] body, string? signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, WhatsAppWebhookEndpoints.Path) { Content = new ByteArrayContent(body) };
        if (signature is not null) request.Headers.Add(WhatsAppWebhook.SignatureHeader, signature);
        return (await http.SendAsync(request)).StatusCode;
    }

    private static async Task<WebApplication> StartAsync(bool configured, Dictionary<string, string?>? platform = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        if (configured)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WhatsApp:AppSecret"] = "secret",
                ["WhatsApp:WebhookVerifyToken"] = "verify",
                ["WhatsApp:BusinessNumber"] = "+" + Number,
                ["WhatsApp:PhoneNumberId"] = "PNID",
            });
        }
        if (platform is not null) builder.Configuration.AddInMemoryCollection(platform);
        builder.Services.AddSingleton<WhatsAppCodeStore>();
        builder.Services.AddSingleton<WhatsAppAppLinks>();
        builder.Services.AddSingleton<XtraPOS.Api.CentralHost.StaffPhoneEntries>();
        var data = Directory.CreateTempSubdirectory().FullName;
        builder.Services.AddSingleton(new XtraPOS.Api.Membership.MembershipCodeSecrets(data));
        builder.Services.AddSingleton(new XtraPOS.Api.Membership.MembershipRelay(data));
        builder.Services.Configure<XtraPOS.Api.Platform.PlatformOptions>(builder.Configuration.GetSection(XtraPOS.Api.Platform.PlatformOptions.Section));
        builder.Services.AddSingleton<XtraPOS.Api.Platform.PlatformDatabase>();
        builder.Services.AddScoped<XtraPOS.Api.Platform.WhatsAppInbox>();
        builder.Services.AddHttpClient("WhatsApp");
        builder.Services.AddScoped<XtraPOS.Api.Platform.WhatsAppReplySender>();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSingleton<XtraPOS.Api.Security.PasswordService>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<XtraPOS.Api.Platform.VendorService>();
        StaffPhoneEntryFlowTests.AddCloud(builder.Services);
        var app = builder.Build();
        app.MapWhatsAppWebhookEndpoints();
        app.Urls.Clear();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }
}
