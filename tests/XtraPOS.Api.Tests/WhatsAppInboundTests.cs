using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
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

    private static async Task<WebApplication> StartAsync(bool configured)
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
        builder.Services.AddSingleton<WhatsAppCodeStore>();
        var app = builder.Build();
        app.MapWhatsAppWebhookEndpoints();
        app.Urls.Clear();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }
}
