using System.Net.Http.Headers;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Cloud;

/// <summary>
/// رسائل VellPOS إلى صاحب المحل على واتساب. تحتاج رمز الدخول الدائم (WhatsApp__AccessToken) على خادم الموقع؛
/// بدونه يبقى التسجيل والإلغاء يعملان، لأن رسائل صاحب المحل تصل ولو لم نستطع الرد. لا يُسجَّل رقم ولا نص.
/// </summary>
public sealed class CloudSender(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<CloudSender> logger)
{
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(configuration["WhatsApp:AccessToken"]) && !string.IsNullOrWhiteSpace(configuration["WhatsApp:PhoneNumberId"]);

    /// <summary>قالب التذكير المعتمد من ميتا، لمن مرّ على آخر رسالة منه أكثر من 24 ساعة. متغيراه: اسم المحل وتاريخ الانتهاء.</summary>
    public string? ReminderTemplate => configuration["CloudSignup:ReminderTemplate"] is { } name && !string.IsNullOrWhiteSpace(name) ? name.Trim() : null;

    public Task<bool> SendAsync(string phoneE164, string body, CancellationToken cancellationToken, params string[] buttons) =>
        PostAsync(
            buttons.Length == 0
                ? new { messaging_product = "whatsapp", recipient_type = "individual", to = phoneE164.TrimStart('+'), type = "text", text = new { body } }
                : new
                {
                    messaging_product = "whatsapp",
                    recipient_type = "individual",
                    to = phoneE164.TrimStart('+'),
                    type = "interactive",
                    interactive = new
                    {
                        type = "button",
                        body = new { text = body },
                        action = new { buttons = buttons.Select((title, index) => new { type = "reply", reply = new { id = $"cloud-{index}", title } }).ToArray() },
                    },
                },
            cancellationToken);

    public Task<bool> SendReminderAsync(string phoneE164, string shop, string day, CancellationToken cancellationToken) =>
        PostAsync(
            new
            {
                messaging_product = "whatsapp",
                to = phoneE164.TrimStart('+'),
                type = "template",
                template = new
                {
                    name = ReminderTemplate,
                    language = new { code = "ar" },
                    components = new[] { new { type = "body", parameters = new[] { new { type = "text", text = shop }, new { type = "text", text = day } } } },
                },
            },
            cancellationToken);

    private async Task<bool> PostAsync(object message, CancellationToken cancellationToken)
    {
        if (!IsConfigured) return false;
        var version = string.IsNullOrWhiteSpace(configuration["WhatsApp:GraphVersion"]) ? "v27.0" : configuration["WhatsApp:GraphVersion"]!.Trim();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://graph.facebook.com/{version}/{configuration["WhatsApp:PhoneNumberId"]!.Trim()}/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration["WhatsApp:AccessToken"]!.Trim());
        request.Content = JsonContent.Create(message);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await httpClientFactory.CreateClient("WhatsApp").SendAsync(request, limit.Token);
            if (response.IsSuccessStatusCode) return true;
            logger.LogWarning("Cloud WhatsApp message was rejected: status {Status}, Meta code {Code}.",
                (int)response.StatusCode, WhatsAppReplySender.MetaErrorCode(await response.Content.ReadAsStringAsync(limit.Token)));
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Cloud WhatsApp message could not be sent: {Reason}.", exception.GetType().Name);
        }

        return false;
    }
}
