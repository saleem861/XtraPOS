using System.Net.Http.Headers;
using System.Text.Json;

namespace XtraPOS.Api.Platform;

/// <summary>
/// الرد على رسالة واتساب من شاشة «رسائل واتساب» (المالك 25 ديسمبر 2026). على الموقع العام فقط، برمز الدخول الدائم
/// (WhatsApp__AccessToken) الذي يكتبه المالك على الخادم. ميتا تقبل الرد الحر خلال 24 ساعة من آخر رسالة من الزبون فقط،
/// وتحاسب عليه بعد أول ألف رد في الشهر.
/// </summary>
public sealed class WhatsAppReplySender(IHttpClientFactory httpClientFactory, IConfiguration configuration, WhatsAppInbox inbox, ILogger<WhatsAppReplySender> logger)
{
    public const int MaxTextLength = 4000;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(configuration["WhatsApp:AccessToken"]) && !string.IsNullOrWhiteSpace(configuration["WhatsApp:PhoneNumberId"]);

    public async Task<WhatsAppInboxReplyResult> SendAsync(long inboxId, string? text, string? sentBy, CancellationToken cancellationToken)
    {
        var body = (text ?? "").Trim();
        if (body.Length == 0) return new("Empty", "اكتب نص الرد أولاً.");
        if (body.Length > MaxTextLength) return new("Empty", "نص الرد أطول من المسموح.");
        if (!IsConfigured) return new("NotConfigured", "الرد غير مضبوط على الموقع بعد.");
        if (await inbox.ReplyTargetAsync(inboxId, cancellationToken) is not { } target) return new("NotFound", "الرسالة غير موجودة أو لا رقم لمرسلها.");
        if (!target.WindowOpen) return new("WindowClosed", "مرّ أكثر من 24 ساعة على آخر رسالة من هذا الزبون، وواتساب لا يسمح بالرد بعدها.");

        var version = string.IsNullOrWhiteSpace(configuration["WhatsApp:GraphVersion"]) ? "v27.0" : configuration["WhatsApp:GraphVersion"]!.Trim();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://graph.facebook.com/{version}/{configuration["WhatsApp:PhoneNumberId"]!.Trim()}/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration["WhatsApp:AccessToken"]!.Trim());
        request.Content = JsonContent.Create(new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to = target.Phone.TrimStart('+'),
            type = "text",
            text = new { body },
        });

        string answer;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await httpClientFactory.CreateClient("WhatsApp").SendAsync(request, limit.Token);
            answer = await response.Content.ReadAsStringAsync(limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                // سبب ميتا يُسجَّل برمزه فقط؛ لا نص الرد ولا رقم الزبون في السجل.
                logger.LogWarning("WhatsApp reply was rejected: status {Status}, Meta code {Code}.", (int)response.StatusCode, MetaErrorCode(answer));
                return new("Rejected", RejectedMessage(MetaErrorCode(answer)));
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            return new("Unreachable", "تعذر الوصول إلى واتساب الآن. حاول بعد قليل.");
        }

        await inbox.SaveReplyAsync(MetaMessageId(answer) ?? $"out-{Guid.NewGuid():N}", target.Phone, body, Clean(sentBy), cancellationToken);
        return new("Sent");
    }

    public static string RejectedMessage(int? metaCode) => metaCode switch
    {
        131047 => "مرّ أكثر من 24 ساعة على آخر رسالة من هذا الزبون، وواتساب لا يسمح بالرد بعدها.",
        131042 => "واتساب رفض الإرسال: وسيلة الدفع في حساب ميتا غير صالحة أو ناقصة.",
        190 => "رمز الدخول إلى واتساب منتهٍ أو غير صحيح. يلزم كتابة رمز جديد على الخادم.",
        131026 => "الرسالة لا تصل إلى هذا الرقم على واتساب.",
        _ => metaCode is int code ? $"واتساب رفض الرد (رمز {code})." : "واتساب رفض الرد.",
    };

    public static int? MetaErrorCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("code", out var code) && code.TryGetInt32(out var value) ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? MetaMessageId(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() > 0
                && messages[0].TryGetProperty("id", out var id) ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Clean(string? value)
    {
        var trimmed = (value ?? "").Trim();
        return trimmed.Length == 0 ? null : trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }
}
