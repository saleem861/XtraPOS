using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public enum OtpCheck { Approved, Wrong, Expired, Unavailable }

/// <summary>طبقة مزود الرموز: يُبدَّل المزود من الإعداد دون أي تغيير في شاشة العميل.</summary>
public interface IPortalOtpProvider
{
    string Name { get; }
    bool IsConfigured { get; }
    IReadOnlyList<string> Channels { get; }
    /// <summary>true = نحن ننشئ الرمز ونتحقق منه (بصمته في قاعدتنا)، false = المزود.</summary>
    bool OwnsCode { get; }
    Task<bool> SendAsync(string phoneE164, string channel, string? code, CancellationToken cancellationToken);
    Task<OtpCheck> CheckAsync(string phoneE164, string code, CancellationToken cancellationToken);
}

public sealed class TwilioPortalOtpProvider(IHttpClientFactory clients, IOptions<SubscriptionOptions> options, SubscriptionEnvironment environment, ILogger<TwilioPortalOtpProvider> logger)
    : IPortalOtpProvider
{
    private SubscriptionOptions.OtpOptions Settings => options.Value.Otp;

    public string Name => "Twilio";
    public bool OwnsCode => false;
    public IReadOnlyList<string> Channels => ["whatsapp", "sms"];
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Settings.ApiKeySid) && !string.IsNullOrWhiteSpace(Settings.ApiKeySecret)
        && Settings.ServiceSid?.StartsWith("VA", StringComparison.Ordinal) == true;

    public async Task<bool> SendAsync(string phoneE164, string channel, string? code, CancellationToken cancellationToken) =>
        (await PostAsync("Verifications", new() { ["To"] = phoneE164, ["Channel"] = channel, ["Locale"] = "ar" }, cancellationToken)).Ok;

    public async Task<OtpCheck> CheckAsync(string phoneE164, string code, CancellationToken cancellationToken)
    {
        var (ok, httpStatus, status) = await PostAsync("VerificationCheck", new() { ["To"] = phoneE164, ["Code"] = code }, cancellationToken);
        if (ok) return status == "approved" ? OtpCheck.Approved : OtpCheck.Wrong;
        // 404: لا تحقق معلّق (انتهى أو استُعمل). 429: تجاوز محاولات المزود.
        return httpStatus is 404 or 429 ? OtpCheck.Expired : httpStatus == 400 ? OtpCheck.Wrong : OtpCheck.Unavailable;
    }

    private async Task<(bool Ok, int HttpStatus, string? Status)> PostAsync(string path, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        var url = $"{environment.BaseUrl(Settings.BaseUrl, "https://verify.twilio.com")}/v2/Services/{Settings.ServiceSid}/{path}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Settings.ApiKeySid}:{Settings.ApiKeySecret}")));
        try
        {
            using var response = await clients.CreateClient("TwilioVerify").SendAsync(request, cancellationToken);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Twilio Verify {Path} answered {Status}, code {Code}.", path, (int)response.StatusCode, LahzaPaymentProvider.Text(body.RootElement, "code"));
            }

            return (response.IsSuccessStatusCode, (int)response.StatusCode, LahzaPaymentProvider.Text(body.RootElement, "status"));
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning("Twilio Verify {Path} could not be reached: {Error}.", path, exception.GetType().Name);
            return (false, 0, null);
        }
    }
}

/// <summary>بديل: واتساب مباشرة من Meta بقالب المصادقة المستعمل في تحقق الزبائن. بلا SMS.</summary>
public sealed class MetaPortalOtpProvider(IWhatsAppVerificationProvider whatsApp) : IPortalOtpProvider
{
    public string Name => "MetaWhatsApp";
    public bool OwnsCode => true;
    public IReadOnlyList<string> Channels => ["whatsapp"];
    public bool IsConfigured => whatsApp is not UnconfiguredWhatsAppProvider;

    public async Task<bool> SendAsync(string phoneE164, string channel, string? code, CancellationToken cancellationToken)
    {
        try
        {
            return (await whatsApp.SendAuthenticationCodeAsync(phoneE164, code!, cancellationToken)).Delivered;
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    public Task<OtpCheck> CheckAsync(string phoneE164, string code, CancellationToken cancellationToken) => Task.FromResult(OtpCheck.Unavailable);
}

public sealed record OtpTicket(Guid ChallengeId, DateTime ExpiresAt, int ResendAfterSeconds, string Phone, string Channel);

public sealed record OtpOrigin(string? Address, string DeviceKey);

/// <summary>إرسال الرموز والتحقق منها، وحدود الإساءة. الجواب نفسه سواء كان الرقم مسجلاً أم لا.</summary>
public sealed class PortalOtpService(PlatformDatabase platform, IPortalOtpProvider provider, IOptions<SubscriptionOptions> options)
{
    public const string Login = "Login";
    public const string StepUp = "StepUp";
    public const string ChangePhone = "ChangePhone";

    public const int CodeLength = 6;
    public const int LifetimeMinutes = 5;
    public const int ResendSeconds = 45;
    public const int MaxAttempts = 5;
    public const int PhonePerHour = 5;
    public const int PhonePerDay = 10;
    public const int PhoneAttemptsPerHour = 15;
    public const int DevicePerHour = 8;
    public const int AddressPerHour = 25;

    public IReadOnlyList<string> Channels => provider.IsConfigured ? provider.Channels : [];

    public async Task<OtpTicket> SendAsync(string purpose, string? phone, string? country, string? channel, Guid? accountId, OtpOrigin origin, CancellationToken cancellationToken)
    {
        if (!provider.IsConfigured) throw new PortalException("OTP_UNAVAILABLE", StatusCodes.Status503ServiceUnavailable);
        var e164 = PortalPhone.Normalize(phone, country, options.Value.Otp.Countries);
        var selected = provider.Channels.FirstOrDefault(item => item == channel) ?? provider.Channels[0];
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var expires = now.AddMinutes(LifetimeMinutes);
        var code = provider.OwnsCode
            ? System.Security.Cryptography.RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture)
            : null;

        await using var connection = await platform.OpenAsync(cancellationToken);
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await PortalSql.LockAsync(connection, transaction, "portal-otp", cancellationToken);
            var used = (await PortalSql.FirstAsync(connection, transaction,
                """
                SELECT
                    (SELECT MAX(CreatedAt) FROM dbo.PortalOtpChallenges WHERE PhoneE164 = @phone AND Status <> N'Failed'),
                    (SELECT COUNT(*) FROM dbo.PortalOtpChallenges WHERE PhoneE164 = @phone AND CreatedAt > @hour),
                    (SELECT COUNT(*) FROM dbo.PortalOtpChallenges WHERE PhoneE164 = @phone AND CreatedAt > @day),
                    (SELECT ISNULL(SUM(Attempts), 0) FROM dbo.PortalOtpChallenges WHERE PhoneE164 = @phone AND CreatedAt > @hour),
                    (SELECT COUNT(*) FROM dbo.PortalOtpChallenges WHERE CreatedAt > @hour AND DeviceKey = @device),
                    (SELECT COUNT(*) FROM dbo.PortalOtpChallenges WHERE CreatedAt > @hour AND Address = @address),
                    (SELECT COUNT(*) FROM dbo.PortalOtpChallenges WHERE CreatedAt > @hour);
                """,
                row => new { Last = row.TimeOrNull(0), Hour = row.GetInt32(1), Day = row.GetInt32(2), Attempts = row.GetInt32(3), Device = row.GetInt32(4), Address = row.GetInt32(5), All = row.GetInt32(6) },
                cancellationToken,
                ("phone", e164), ("hour", now.AddHours(-1)), ("day", now.AddDays(-1)), ("device", origin.DeviceKey), ("address", origin.Address)))!;
            if (used.Last is DateTime last && last.AddSeconds(ResendSeconds) > now)
            {
                throw new PortalException("WAIT_RESEND", StatusCodes.Status429TooManyRequests, new { retryAfter = (int)Math.Ceiling((last.AddSeconds(ResendSeconds) - now).TotalSeconds) });
            }

            if (used.Hour >= PhonePerHour || used.Day >= PhonePerDay || used.Attempts >= PhoneAttemptsPerHour
                || used.Device >= DevicePerHour || used.Address >= AddressPerHour)
            {
                throw new PortalException("TOO_MANY", StatusCodes.Status429TooManyRequests);
            }

            if (used.All >= options.Value.Otp.MaxPerHourAll)
            {
                await transaction.RollbackAsync(cancellationToken);
                await PlatformJobs.AlertAsync(connection, null, $"otp-flood:{now:yyyyMMddHH}", $"عدد رموز التحقق تجاوز {options.Value.Otp.MaxPerHourAll} في الساعة. أُوقف الإرسال مؤقتاً.", cancellationToken);
                throw new PortalException("OTP_UNAVAILABLE", StatusCodes.Status503ServiceUnavailable);
            }

            await PortalSql.ExecuteAsync(connection, transaction,
                """
                UPDATE dbo.PortalOtpChallenges SET Status = N'Replaced' WHERE PhoneE164 = @phone AND Status = N'Pending';
                INSERT INTO dbo.PortalOtpChallenges (ChallengeID, Purpose, AccountID, PhoneE164, Channel, Provider, CodeHash, Status, CreatedAt, ExpiresAt, Address, DeviceKey)
                VALUES (@id, @purpose, @account, @phone, @channel, @provider, @hash, N'Pending', @now, @expires, @address, @device);
                """,
                cancellationToken,
                ("id", id), ("purpose", purpose), ("account", accountId), ("phone", e164), ("channel", selected), ("provider", provider.Name),
                ("hash", code is null ? null : OtpHasher.Hash(code)), ("now", now), ("expires", expires), ("address", origin.Address), ("device", origin.DeviceKey));
            await transaction.CommitAsync(cancellationToken);
        }

        if (!await provider.SendAsync(e164, selected, code, cancellationToken))
        {
            await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.PortalOtpChallenges SET Status = N'Failed' WHERE ChallengeID = @id;", cancellationToken, ("id", id));
            throw new PortalException("OTP_NOT_SENT", StatusCodes.Status503ServiceUnavailable, new { otherChannel = provider.Channels.FirstOrDefault(item => item != selected) });
        }

        return new OtpTicket(id, expires, ResendSeconds, PortalPhone.Local(e164), selected);
    }

    /// <summary>يعيد الرقم الذي ثبتت ملكيته. الرمز لمرة واحدة، ومن المتصفح نفسه الذي طلبه.</summary>
    public async Task<string> VerifyAsync(string purpose, Guid challengeId, string? code, Guid? accountId, OtpOrigin origin, CancellationToken cancellationToken)
    {
        var digits = PhoneNormalizer.Normalize(code) ?? "";
        if (digits.Length != CodeLength || !digits.All(char.IsAsciiDigit)) throw new PortalException("CODE_WRONG");
        await using var connection = await platform.OpenAsync(cancellationToken);
        // تُحسب المحاولة قبل السؤال، فلا تتجاوز طلبات متزامنة الحد.
        var challenge = await PortalSql.FirstAsync(connection, null,
            """
            UPDATE dbo.PortalOtpChallenges SET Attempts = Attempts + 1
            OUTPUT inserted.PhoneE164, inserted.CodeHash
            WHERE ChallengeID = @id AND Purpose = @purpose AND Status = N'Pending' AND ExpiresAt > SYSUTCDATETIME() AND Attempts < @max
              AND DeviceKey = @device AND (AccountID = @account OR (AccountID IS NULL AND @account IS NULL));
            """,
            row => new { Phone = row.GetString(0), Hash = row.Text(1) },
            cancellationToken,
            ("id", challengeId), ("purpose", purpose), ("max", MaxAttempts), ("device", origin.DeviceKey), ("account", accountId))
            ?? throw new PortalException("CODE_EXPIRED");

        var result = challenge.Hash is null
            ? await provider.CheckAsync(challenge.Phone, digits, cancellationToken)
            : OtpHasher.Matches(digits, challenge.Hash) ? OtpCheck.Approved : OtpCheck.Wrong;
        switch (result)
        {
            case OtpCheck.Wrong: throw new PortalException("CODE_WRONG");
            case OtpCheck.Expired: throw new PortalException("CODE_EXPIRED");
            case OtpCheck.Unavailable: throw new PortalException("OTP_UNAVAILABLE", StatusCodes.Status503ServiceUnavailable);
        }

        var consumed = await PortalSql.ExecuteAsync(connection, null,
            "UPDATE dbo.PortalOtpChallenges SET Status = N'Used' WHERE ChallengeID = @id AND Status = N'Pending';",
            cancellationToken, ("id", challengeId));
        if (consumed != 1) throw new PortalException("CODE_EXPIRED");
        return challenge.Phone;
    }
}
