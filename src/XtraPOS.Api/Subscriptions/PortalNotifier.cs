using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public sealed record PortalNotice(long NoticeId, string Kind, string? CompanyName, DateOnly? DueDate, DateTime CreatedAt);

/// <summary>إشعارات العميل بقناته المختارة. لا رمز تفعيل ولا سر فيها؛ توجهه إلى حسابه فقط.</summary>
public sealed class PortalNotifier(PlatformDatabase platform, PortalCatalog catalog, IOptions<SubscriptionOptions> options, IHttpClientFactory clients)
{
    public const string Subscribed = "Subscribed";
    public const string Renewed = "Renewed";
    public const string Upgraded = "Upgraded";
    public const string Expiring = "Expiring";
    public const string PaymentFailed = "PaymentFailed";

    private sealed record NotifyPayload(Guid AccountId, string Kind, string? Company, string? DueDate);

    /// <summary>إشعار داخل الحساب ومهمة إرسال، بمفتاح يمنع التكرار.</summary>
    public static async Task AddAsync(SqlConnection connection, SqlTransaction? transaction, Guid accountId, string key, string kind, string? company, DateOnly? due, CancellationToken cancellationToken)
    {
        await PortalSql.ExecuteAsync(connection, transaction,
            """
            INSERT INTO dbo.PortalNotices (AccountID, NoticeKey, Kind, CompanyName, DueDate)
            SELECT @account, @key, @kind, @company, @due WHERE NOT EXISTS (SELECT 1 FROM dbo.PortalNotices WITH (UPDLOCK, HOLDLOCK) WHERE NoticeKey = @key);
            """,
            cancellationToken, ("account", accountId), ("key", key), ("kind", kind), ("company", company), ("due", due));
        await PlatformJobs.EnqueueAsync(connection, transaction, PlatformJobs.Notify, "notify:" + key,
            new NotifyPayload(accountId, kind, company, due?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), cancellationToken);
    }

    public async Task<IReadOnlyList<PortalNotice>> ListAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null, "SELECT TOP (20) NoticeID, Kind, CompanyName, DueDate, CreatedAt FROM dbo.PortalNotices WHERE AccountID = @id ORDER BY NoticeID DESC;",
            row => new PortalNotice(row.GetInt64(0), row.GetString(1), row.Text(2), row.Day(3), row.Time(4)), cancellationToken, ("id", accountId));
    }

    /// <summary>تذكير واحد لكل موعد من مواعيد المالك (30 و7 و1 افتراضياً) ولكل تاريخ انتهاء.</summary>
    public async Task ScanExpiringAsync(CancellationToken cancellationToken)
    {
        var days = await catalog.NoticeDaysAsync(cancellationToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var connection = await platform.OpenAsync(cancellationToken);
        var rows = await PortalSql.QueryAsync(connection, null,
            """
            SELECT item.AccountID, license.LicenseID, license.CompanyName, license.ExpiresAt, plans.Months
            FROM dbo.Subscriptions AS item JOIN dbo.Licenses AS license ON license.LicenseID = item.LicenseID
            LEFT JOIN dbo.SubscriptionPlans AS plans ON plans.PlanID = item.PlanID
            WHERE license.SuspendedAt IS NULL AND license.ExpiresAt BETWEEN @today AND DATEADD(DAY, @days, @today);
            """,
            row => (Account: row.GetGuid(0), License: row.GetGuid(1), Company: row.GetString(2), Expires: row.Day(3)!.Value, Months: row.IsDBNull(4) ? (int?)null : row.GetInt32(4)),
            cancellationToken, ("today", today), ("days", days.Max()));
        foreach (var row in rows)
        {
            if (PricingRules.NoticeDay(row.Expires.DayNumber - today.DayNumber, days, row.Months) is int day)
            {
                await AddAsync(connection, null, row.Account, $"expiring:{row.License:N}:{row.Expires:yyyyMMdd}:{day}", Expiring, row.Company, row.Expires, cancellationToken);
            }
        }
    }

    public async Task SendAsync(string payload, CancellationToken cancellationToken)
    {
        var notice = JsonSerializer.Deserialize<NotifyPayload>(payload)!;
        await using var connection = await platform.OpenAsync(cancellationToken);
        var account = await PortalSql.FirstAsync(connection, null,
            "SELECT Email, NotifyChannel, Language, (SELECT Subject FROM dbo.PortalIdentities WHERE AccountID = @id AND Provider = N'Phone') FROM dbo.PortalAccounts WHERE AccountID = @id AND IsActive = 1;",
            row => new { Email = row.Text(0), Channel = row.GetString(1), Language = row.GetString(2), Phone = row.Text(3) }, cancellationToken, ("id", notice.AccountId));
        if (account is null || account.Channel == "None") throw new JobSkippedException("no channel");
        var link = options.Value.PublicOrigin.TrimEnd('/') + "/account";
        var (subject, text) = Text(notice.Kind, account.Language, notice.Company ?? "", notice.DueDate);
        if (account.Channel == "Email")
        {
            if (account.Email is null) throw new JobSkippedException("no email");
            await MailAsync(account.Email, subject, $"{text}\n\n{link}", cancellationToken);
            return;
        }

        if (account.Phone is null) throw new JobSkippedException("no phone");
        await MessageAsync(account.Phone, account.Channel, notice, $"{text} {link}", cancellationToken);
    }

    public Task SendAdminAsync(string payload, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.AdminEmail)) throw new JobSkippedException("no admin email");
        using var document = JsonDocument.Parse(payload);
        return MailAsync(options.Value.AdminEmail, "تنبيه من بوابة VellPOS", document.RootElement.GetProperty("message").GetString()!, cancellationToken);
    }

    public static (string Subject, string Text) Text(string kind, string language, string company, string? due) => (kind, language == "en") switch
    {
        (Subscribed, false) => ("تم اشتراكك في VellPOS", $"تم الاشتراك لـ«{company}» والترخيص جاهز. افتح حسابك لتفعيل النظام."),
        (Subscribed, true) => ("Your VellPOS subscription is ready", $"The subscription for {company} is active and the license is ready. Open your account to activate."),
        (Renewed, false) => ("تم تجديد اشتراك VellPOS", $"تم تجديد اشتراك «{company}» حتى {due}. لا يلزم أي تثبيت."),
        (Renewed, true) => ("Your VellPOS subscription was renewed", $"The subscription for {company} was renewed until {due}. Nothing to install."),
        (Upgraded, false) => ("تم تحديث اشتراك VellPOS", $"أُضيفت الفروع أو الأجهزة إلى اشتراك «{company}»."),
        (Upgraded, true) => ("Your VellPOS subscription was updated", $"Branches or devices were added to {company}."),
        (Expiring, false) => ("موعد تجديد VellPOS", $"ينتهي اشتراك «{company}» بتاريخ {due}. جدّد من حسابك."),
        (Expiring, true) => ("VellPOS renewal reminder", $"The subscription for {company} ends on {due}. Renew from your account."),
        (PaymentFailed, false) => ("لم تكتمل عملية الدفع", $"لم تكتمل عملية الدفع لاشتراك «{company}». افتح حسابك للمحاولة مرة أخرى."),
        (PaymentFailed, true) => ("Your payment did not complete", $"The payment for {company} did not complete. Open your account to try again."),
        _ => ("VellPOS", company),
    };

    /// <summary>Twilio Messages. واتساب خارج نافذة 24 ساعة يحتاج قالباً معتمداً، فلا يُرسل بلا قالب.</summary>
    private async Task MessageAsync(string phone, string channel, NotifyPayload notice, string text, CancellationToken cancellationToken)
    {
        var otp = options.Value.Otp;
        var settings = options.Value.Messaging;
        var whatsApp = channel == "WhatsApp";
        var from = whatsApp ? settings.WhatsAppFrom : settings.SmsFrom;
        string? template = null;
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(otp.AccountSid) || string.IsNullOrWhiteSpace(otp.ApiKeySid) || string.IsNullOrWhiteSpace(otp.ApiKeySecret)
            || (whatsApp && !settings.Templates.TryGetValue(notice.Kind, out template)))
        {
            throw new JobSkippedException($"{channel} messages are not configured");
        }

        var form = new Dictionary<string, string> { ["To"] = whatsApp ? "whatsapp:" + phone : phone, ["From"] = whatsApp ? "whatsapp:" + from : from };
        if (whatsApp)
        {
            form["ContentSid"] = template!;
            form["ContentVariables"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["1"] = notice.Company ?? "", ["2"] = notice.DueDate ?? "" });
        }
        else
        {
            form["Body"] = text;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.twilio.com/2010-04-01/Accounts/{otp.AccountSid}/Messages.json") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{otp.ApiKeySid}:{otp.ApiKeySecret}")));
        using var response = await clients.CreateClient("TwilioVerify").SendAsync(request, cancellationToken);
        if ((int)response.StatusCode is >= 400 and < 500 and not 429) throw new JobSkippedException($"Twilio refused: {(int)response.StatusCode}");
        response.EnsureSuccessStatusCode();
    }

    private async Task MailAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        var settings = options.Value.Messaging;
        if (string.IsNullOrWhiteSpace(settings.SmtpHost) || string.IsNullOrWhiteSpace(settings.EmailFrom)) throw new JobSkippedException("email is not configured");
        using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort) { EnableSsl = true, Timeout = 20000 };
        if (!string.IsNullOrWhiteSpace(settings.SmtpUser)) client.Credentials = new NetworkCredential(settings.SmtpUser, settings.SmtpPassword);
        using var message = new MailMessage(settings.EmailFrom, to, subject, body) { SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8 };
        await client.SendMailAsync(message, cancellationToken);
    }
}
