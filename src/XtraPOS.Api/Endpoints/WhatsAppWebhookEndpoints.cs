using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// ما تستدعيه ميتا على الموقع العام (Callback URL): GET مرة عند الربط، ثم POST موقّع لكل رسالة.
/// دون الأسرار في إعدادات الخادم يعيد 404، فلا يعمل على أجهزة الفروع.
/// </summary>
public static class WhatsAppWebhookEndpoints
{
    public const string Path = "/api/membership/whatsapp/webhook";

    /// <summary>تطبيق VELLPOS يستلم مفتاح رقم صاحبه بعد وصول رسالته.</summary>
    public const string AppLinkPath = "/api/membership/whatsapp/app-link";

    public static void MapWhatsAppWebhookEndpoints(this WebApplication app)
    {
        app.MapGet(Path, Confirm);
        app.MapPost(Path, ReceiveAsync);
        app.MapPost(AppLinkPath, ReadAppLink);
    }

    private static IResult Confirm(HttpContext http, IConfiguration configuration)
    {
        var options = WhatsAppInboundOptions.Read(configuration);
        if (!options.Available) return Results.NotFound();
        var query = http.Request.Query;
        return query["hub.mode"] == "subscribe" && WhatsAppWebhook.TokenMatches(options.VerifyToken, query["hub.verify_token"])
            ? Results.Text(query["hub.challenge"].ToString(), "text/plain")
            : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    /// <summary>204: لم تصل الرسالة بعد. المفتاح لا يُعطى إلا لمن معه السر الذي وصلت بصمته في رسالة واتساب.</summary>
    private static IResult ReadAppLink(WhatsAppAppLinkBody? request, HttpContext http, IConfiguration configuration, WhatsAppAppLinks links, MembershipCodeSecrets secrets, MembershipRelay relay)
    {
        if (!WhatsAppInboundOptions.Read(configuration).Available) return Results.NotFound();
        if (WhatsAppAppLinks.CodeOf(request?.Secret) is null) return Results.BadRequest();
        http.Response.Headers.CacheControl = "no-store";
        if (links.Find(request!.Secret, DateTime.UtcNow) is not { } link) return Results.NoContent();
        var phone = WhatsAppPhoneForms.For(link.PhoneE164).Local;
        return Results.Ok(new
        {
            business = link.BusinessId,
            shop = relay.ReadDesign(link.BusinessId)?.ShopName,
            phone,
            key = Convert.ToBase64String(WhatsAppAppOtp.PhoneKey(secrets.GetOrCreate(link.BusinessId), phone)!),
        });
    }

    private static async Task<IResult> ReceiveAsync(HttpContext http, IConfiguration configuration, WhatsAppCodeStore codes, WhatsAppAppLinks links, StaffPhoneEntries staff, WhatsAppInbox inbox, XtraPOS.Api.Cloud.CloudWhatsApp cloud, ILogger<WhatsAppCodeStore> logger, CancellationToken cancellationToken)
    {
        var options = WhatsAppInboundOptions.Read(configuration);
        if (!options.Available) return Results.NotFound();
        if (http.Request.ContentLength > WhatsAppWebhook.MaxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > WhatsAppWebhook.MaxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            buffer.Write(chunk, 0, read);
        }

        var body = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        if (!WhatsAppWebhook.SignatureMatches(options.AppSecret, body.Span, http.Request.Headers[WhatsAppWebhook.SignatureHeader]))
        {
            logger.LogWarning("WhatsApp webhook rejected: bad signature.");
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        // لا يُسجَّل رقم المرسل ولا نص رسالته.
        var messages = WhatsAppWebhook.TextMessages(body, options.PhoneNumberId);
        var matched = messages.Count(message => codes.Receive(message, DateTime.UtcNow) || staff.Receive(message, DateTime.UtcNow));
        // تسجيل محل سحابي وأوامر صاحبه (اشتراك، إلغاء، حالة).
        var taken = new HashSet<(string?, string)>();
        foreach (var message in messages)
        {
            if (await cloud.ReceiveAsync(message, cancellationToken)) taken.Add((message.From, message.Text));
        }

        // رسالة من تطبيق VELLPOS: معها بصمة التطبيق، فيُربط برقم المرسل عند الشركة صاحبة الكود.
        foreach (var message in messages)
        {
            if (WhatsAppAppLinks.CodeIn(message.Text) is string app && codes.ConfirmedBusiness(message) is Guid business)
            {
                links.Remember(app, new WhatsAppAppLink(business, message.From!), DateTime.UtcNow);
            }
        }
        logger.LogInformation("WhatsApp webhook: {Messages} text messages, {Matched} codes confirmed.", messages.Count, matched);

        // ما ليس كود تحقق يذهب لصندوق الرسائل ليقرأه البائع. تعذر الحفظ لا يُفشل الرد على ميتا.
        if (inbox.IsConfigured)
        {
            var keep = WhatsAppWebhook.InboxMessages(body, options.PhoneNumberId)
                .Where(message => message.Text is null || (WhatsAppCodeStore.CodeIn(message.Text) ?? StaffPhoneEntries.CodeIn(message.Text)) is null && !taken.Contains((message.FromE164, message.Text)))
                .ToList();
            try
            {
                await inbox.SaveAsync(keep, cancellationToken);
            }
            catch (Exception exception) when (exception is PlatformException or Microsoft.Data.SqlClient.SqlException)
            {
                logger.LogWarning("WhatsApp inbox could not be saved: {Reason}", exception.GetType().Name);
            }
        }

        return Results.Ok();
    }
}
