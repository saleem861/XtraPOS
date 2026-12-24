using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public sealed record PortalSession(Guid AccountId, byte[] TokenHash, DateTime VerifiedAt, string Language)
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);
    public bool IsFresh => DateTime.UtcNow - VerifiedAt < FreshFor;
}

public sealed record PortalIdentity(string Provider, string? Display);

public sealed record PortalProfile(string? Email, string NotifyChannel, string Language, string? Phone, IReadOnlyList<PortalIdentity> Identities, int Passkeys, int Sessions);

public sealed record PasskeyAnswer(string? Challenge, string? Id, string? ClientDataJSON, string? AttestationObject, string? AuthenticatorData, string? Signature);

/// <summary>حسابات العملاء وجلساتهم ووسائل دخولهم. لا كلمات مرور.</summary>
public sealed class PortalAccountService(PlatformDatabase platform, PasskeyChallenges challenges)
{
    public const int SessionDays = 60;
    private const int SessionAbsoluteDays = 180;

    // ---------------------------------------------------------------- الدخول

    /// <summary>صاحب هذه الوسيلة، أو حساب جديد لها. لا ربط بتشابه البريد أو الاسم.</summary>
    public async Task<Guid> SignInAsync(string provider, string subject, string? display, string language, CancellationToken cancellationToken)
    {
        // بريد Google/Apple للتذكير والإيصال فقط، يغيّره العميل متى شاء؛ ولا يُستعمل أبداً لمطابقة الحسابات.
        var email = provider == "Phone" ? null : ProviderEmail(display);
        await using var connection = await platform.OpenAsync(cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var found = await PortalSql.FirstAsync(connection, transaction,
                """
                SELECT account.AccountID, account.IsActive
                FROM dbo.PortalIdentities AS item JOIN dbo.PortalAccounts AS account ON account.AccountID = item.AccountID
                WHERE item.Provider = @provider AND item.Subject = @subject;
                """,
                row => new { Id = row.GetGuid(0), Active = row.GetBoolean(1) }, cancellationToken, ("provider", provider), ("subject", subject));
            if (found is not null)
            {
                if (!found.Active) throw new PortalException("ACCOUNT_STOPPED", StatusCodes.Status403Forbidden);
                await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.PortalAccounts SET LastLoginAt = SYSUTCDATETIME() WHERE AccountID = @id;", cancellationToken, ("id", found.Id));
                await transaction.CommitAsync(cancellationToken);
                return found.Id;
            }

            var id = Guid.NewGuid();
            try
            {
                await PortalSql.ExecuteAsync(connection, transaction,
                    """
                    INSERT INTO dbo.PortalAccounts (AccountID, Email, Language, NotifyChannel, LastLoginAt) VALUES (@id, @email, @language, @notify, SYSUTCDATETIME());
                    INSERT INTO dbo.PortalIdentities (AccountID, Provider, Subject, Display) VALUES (@id, @provider, @subject, @display);
                    """,
                    cancellationToken, ("id", id), ("language", language), ("notify", provider == "Phone" ? "WhatsApp" : email is null ? "None" : "Email"), ("email", email), ("provider", provider), ("subject", subject), ("display", PortalSql.Clip(display, 254)));
                await transaction.CommitAsync(cancellationToken);
                return id;
            }
            catch (SqlException exception) when (PortalSql.IsDuplicate(exception) && attempt == 0)
            {
                // ضغطتان متزامنتان لأول دخول: الثانية تجد حساب الأولى.
                await transaction.RollbackAsync(cancellationToken);
            }
        }
    }

    public async Task<string> OpenSessionAsync(Guid accountId, string? address, string? userAgent, CancellationToken cancellationToken)
    {
        var token = PortalTokens.New();
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null,
            """
            DELETE FROM dbo.PortalSessions WHERE AccountID = @account AND ExpiresAt <= SYSUTCDATETIME();
            INSERT INTO dbo.PortalSessions (TokenHash, AccountID, ExpiresAt, VerifiedAt, Address, UserAgent)
            VALUES (@hash, @account, DATEADD(DAY, @days, SYSUTCDATETIME()), SYSUTCDATETIME(), @address, @agent);
            """,
            cancellationToken, ("hash", PortalTokens.Hash(token)), ("account", accountId), ("days", SessionDays), ("address", address), ("agent", PortalSql.Clip(userAgent, 200)));
        return token;
    }

    public async Task<PortalSession?> FindSessionAsync(string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        var hash = PortalTokens.Hash(token);
        await using var connection = await platform.OpenAsync(cancellationToken);
        var session = await PortalSql.FirstAsync(connection, null,
            """
            SELECT item.AccountID, item.VerifiedAt, account.Language, item.LastSeenAt
            FROM dbo.PortalSessions AS item JOIN dbo.PortalAccounts AS account ON account.AccountID = item.AccountID
            WHERE item.TokenHash = @hash AND item.ExpiresAt > SYSUTCDATETIME() AND account.IsActive = 1;
            """,
            row => new { Session = new PortalSession(row.GetGuid(0), hash, row.Time(1), row.GetString(2)), Seen = row.Time(3) },
            cancellationToken, ("hash", hash));
        if (session is null) return null;
        if (DateTime.UtcNow - session.Seen > TimeSpan.FromHours(1))
        {
            await PortalSql.ExecuteAsync(connection, null,
                """
                UPDATE dbo.PortalSessions SET LastSeenAt = SYSUTCDATETIME(),
                    ExpiresAt = CASE WHEN DATEADD(DAY, @days, SYSUTCDATETIME()) > DATEADD(DAY, @absolute, CreatedAt) THEN DATEADD(DAY, @absolute, CreatedAt) ELSE DATEADD(DAY, @days, SYSUTCDATETIME()) END
                WHERE TokenHash = @hash;
                """,
                cancellationToken, ("hash", hash), ("days", SessionDays), ("absolute", SessionAbsoluteDays));
        }

        return session.Session;
    }

    public async Task MarkVerifiedAsync(byte[] tokenHash, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.PortalSessions SET VerifiedAt = SYSUTCDATETIME() WHERE TokenHash = @hash;", cancellationToken, ("hash", tokenHash));
    }

    public async Task CloseSessionAsync(byte[] tokenHash, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null, "DELETE FROM dbo.PortalSessions WHERE TokenHash = @hash;", cancellationToken, ("hash", tokenHash));
    }

    public async Task CloseOtherSessionsAsync(PortalSession session, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null, "DELETE FROM dbo.PortalSessions WHERE AccountID = @account AND TokenHash <> @hash;", cancellationToken, ("account", session.AccountId), ("hash", session.TokenHash));
    }

    // ---------------------------------------------------------------- الحساب

    public async Task<PortalProfile> ProfileAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var identities = await PortalSql.QueryAsync(connection, null,
            "SELECT Provider, Subject, Display FROM dbo.PortalIdentities WHERE AccountID = @id ORDER BY IdentityID;",
            row => (Provider: row.GetString(0), Subject: row.GetString(1), Display: row.Text(2)), cancellationToken, ("id", accountId));
        var phone = identities.FirstOrDefault(item => item.Provider == "Phone").Subject;
        return (await PortalSql.FirstAsync(connection, null,
            """
            SELECT Email, NotifyChannel, Language,
                   (SELECT COUNT(*) FROM dbo.PortalPasskeys WHERE AccountID = @id),
                   (SELECT COUNT(*) FROM dbo.PortalSessions WHERE AccountID = @id AND ExpiresAt > SYSUTCDATETIME())
            FROM dbo.PortalAccounts WHERE AccountID = @id;
            """,
            row => new PortalProfile(row.Text(0), row.GetString(1), row.GetString(2), phone is null ? null : PortalPhone.Local(phone),
                identities.Select(item => new PortalIdentity(item.Provider, item.Provider == "Phone" ? PortalPhone.Local(item.Subject) : item.Display)).ToList(),
                row.GetInt32(3), row.GetInt32(4)),
            cancellationToken, ("id", accountId)))!;
    }

    public async Task<string?> PhoneAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.ScalarAsync<string>(connection, null, "SELECT Subject FROM dbo.PortalIdentities WHERE AccountID = @id AND Provider = N'Phone';", cancellationToken, ("id", accountId));
    }

    public async Task UpdateAsync(Guid accountId, string? email, string? notifyChannel, string? language, CancellationToken cancellationToken)
    {
        var address = NormalizeEmail(email);
        if (notifyChannel is not ("WhatsApp" or "Sms" or "Email" or "None")) throw new PortalException("NOT_FOUND");
        if (notifyChannel == "Email" && address is null) throw new PortalException("EMAIL_INVALID");
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.PortalAccounts SET Email = @email, NotifyChannel = @notify, Language = @language WHERE AccountID = @id;",
            cancellationToken, ("email", address), ("notify", notifyChannel), ("language", language == "en" ? "en" : "ar"), ("id", accountId));
    }

    private static string? ProviderEmail(string? value)
    {
        try
        {
            return NormalizeEmail(value);
        }
        catch (PortalException)
        {
            return null;
        }
    }

    public static string? NormalizeEmail(string? email)
    {
        var text = email?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        var at = text.IndexOf('@');
        if (text.Length > 254 || at < 1 || at != text.LastIndexOf('@') || text.IndexOf('.', at) < at + 2 || text.EndsWith('.')
            || text.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '<' or '>' or ',' or ';' or '"'))
        {
            throw new PortalException("EMAIL_INVALID");
        }

        return text;
    }

    /// <summary>ربط وسيلة دخول بحساب مفتوح جلسته مؤكدة حديثاً. الوسيلة المملوكة لحساب آخر تُرفض ولا يُدمج الحسابان.</summary>
    public async Task LinkIdentityAsync(Guid accountId, string provider, string subject, string? display, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var owner = await PortalSql.ScalarAsync<Guid?>(connection, null, "SELECT AccountID FROM dbo.PortalIdentities WHERE Provider = @provider AND Subject = @subject;", cancellationToken, ("provider", provider), ("subject", subject));
        if (owner == accountId) return;
        if (owner is not null) throw new PortalException("IDENTITY_TAKEN", StatusCodes.Status409Conflict);
        try
        {
            await PortalSql.ExecuteAsync(connection, null, "INSERT INTO dbo.PortalIdentities (AccountID, Provider, Subject, Display) VALUES (@id, @provider, @subject, @display);",
                cancellationToken, ("id", accountId), ("provider", provider), ("subject", subject), ("display", PortalSql.Clip(display, 254)));
        }
        catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
        {
            throw new PortalException("IDENTITY_EXISTS", StatusCodes.Status409Conflict);
        }

        await VendorService.LogAsync(connection, null, null, "PortalIdentityLinked", $"{provider} — {accountId}", null, cancellationToken);
    }

    public async Task<bool> OwnsIdentityAsync(Guid accountId, string provider, string subject, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.ScalarAsync<int>(connection, null, "SELECT COUNT(*) FROM dbo.PortalIdentities WHERE AccountID = @id AND Provider = @provider AND Subject = @subject;",
            cancellationToken, ("id", accountId), ("provider", provider), ("subject", subject)) > 0;
    }

    /// <summary>الرقم الجديد ثبتت ملكيته برمز، والجلسة مؤكدة حديثاً. باقي الجلسات تُغلق.</summary>
    public async Task ChangePhoneAsync(PortalSession session, string phoneE164, string? address, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PortalSql.ExecuteAsync(connection, transaction,
                """
                UPDATE dbo.PortalIdentities SET Subject = @phone WHERE AccountID = @id AND Provider = N'Phone';
                IF @@ROWCOUNT = 0 INSERT INTO dbo.PortalIdentities (AccountID, Provider, Subject) VALUES (@id, N'Phone', @phone);
                DELETE FROM dbo.PortalSessions WHERE AccountID = @id AND TokenHash <> @hash;
                """,
                cancellationToken, ("phone", phoneE164), ("id", session.AccountId), ("hash", session.TokenHash));
        }
        catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
        {
            throw new PortalException("IDENTITY_TAKEN", StatusCodes.Status409Conflict);
        }

        await transaction.CommitAsync(cancellationToken);
        await VendorService.LogAsync(connection, null, null, "PortalPhoneChanged", session.AccountId.ToString(), address, cancellationToken);
    }

    // ---------------------------------------------------------------- البصمة (Passkeys)

    public object PasskeyRegistrationOptions(PortalSession session, string rpId) => new
    {
        challenge = challenges.Issue("portal-register", session.AccountId),
        rpId,
        userId = PasskeyCeremony.Encode(session.AccountId.ToByteArray()),
    };

    public async Task RegisterPasskeyAsync(PortalSession session, PasskeyAnswer answer, string rpId, IReadOnlySet<string> origins, CancellationToken cancellationToken)
    {
        if (!challenges.Take(answer.Challenge, "portal-register", session.AccountId)) throw new PortalException("PASSKEY_FAILED", StatusCodes.Status401Unauthorized);
        var key = Ceremony(() => PasskeyCeremony.ReadRegistration(Client(answer), answer.AttestationObject ?? "", answer.Challenge!, rpId, origins));
        await using var connection = await platform.OpenAsync(cancellationToken);
        try
        {
            await PortalSql.ExecuteAsync(connection, null, "INSERT INTO dbo.PortalPasskeys (CredentialID, AccountID, PublicKeyX, PublicKeyY) VALUES (@credential, @id, @x, @y);",
                cancellationToken, ("credential", key.CredentialId), ("id", session.AccountId), ("x", key.X), ("y", key.Y));
        }
        catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
        {
            throw new PortalException("PASSKEY_FAILED", StatusCodes.Status409Conflict);
        }
    }

    public object PasskeyLoginOptions(string rpId) => new { challenge = challenges.Issue("portal-login", null), rpId };

    public async Task<Guid> PasskeyLoginAsync(PasskeyAnswer answer, string rpId, IReadOnlySet<string> origins, CancellationToken cancellationToken)
    {
        if (!challenges.Take(answer.Challenge, "portal-login", null)) throw new PortalException("PASSKEY_FAILED", StatusCodes.Status401Unauthorized);
        await using var connection = await platform.OpenAsync(cancellationToken);
        var credential = Ceremony(() => PasskeyCeremony.Decode(answer.Id ?? ""));
        var key = await PortalSql.FirstAsync(connection, null,
            """
            SELECT item.AccountID, item.PublicKeyX, item.PublicKeyY FROM dbo.PortalPasskeys AS item
            JOIN dbo.PortalAccounts AS account ON account.AccountID = item.AccountID
            WHERE item.CredentialID = @credential AND account.IsActive = 1;
            """,
            row => new { Account = row.GetGuid(0), X = (byte[])row[1], Y = (byte[])row[2] }, cancellationToken, ("credential", credential))
            ?? throw new PortalException("PASSKEY_FAILED", StatusCodes.Status401Unauthorized);
        VerifyPasskey(answer, key.X, key.Y, rpId, origins);
        await PortalSql.ExecuteAsync(connection, null,
            "UPDATE dbo.PortalPasskeys SET LastUsedAt = SYSUTCDATETIME() WHERE CredentialID = @credential; UPDATE dbo.PortalAccounts SET LastLoginAt = SYSUTCDATETIME() WHERE AccountID = @id;",
            cancellationToken, ("credential", credential), ("id", key.Account));
        return key.Account;
    }

    public async Task RemovePasskeysAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null, "DELETE FROM dbo.PortalPasskeys WHERE AccountID = @id;", cancellationToken, ("id", accountId));
    }

    internal static void VerifyPasskey(PasskeyAnswer answer, byte[] x, byte[] y, string rpId, IReadOnlySet<string> origins) =>
        Ceremony(() =>
        {
            PasskeyCeremony.VerifyAssertion(Client(answer), PasskeyCeremony.Decode(answer.AuthenticatorData ?? ""), PasskeyCeremony.Decode(answer.Signature ?? ""), x, y, answer.Challenge!, rpId, origins);
            return true;
        });

    internal static string Client(PasskeyAnswer answer) => System.Text.Encoding.UTF8.GetString(PasskeyCeremony.Decode(answer.ClientDataJSON ?? ""));

    /// <summary>أي بيانات بصمة تالفة أو مزورة ← رفض واحد، لا خطأ 500.</summary>
    internal static T Ceremony<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception exception) when (exception is PasskeyRejectedException or FormatException or ArgumentException or CryptographicException
            or System.Formats.Cbor.CborContentException or InvalidOperationException or OverflowException or IndexOutOfRangeException)
        {
            throw new PortalException("PASSKEY_FAILED", StatusCodes.Status401Unauthorized);
        }
    }
}

public sealed record OidcState(string Provider, string Purpose, string State, string Nonce, string Verifier, string? SessionHash, Guid? AccountId, DateTime ExpiresAt);

/// <summary>
/// Sign in with Google / Apple: Authorization Code مع PKCE وstate وnonce. الحالة في كوكي مشفّر مربوط بالمتصفح،
/// ورمز الهوية يُتحقق منه على الخادم (التوقيع، المصدر، الجمهور، المدة، nonce) بالمدقق المستعمل أصلاً في النظام.
/// </summary>
public sealed class PortalOidcService(
    IOptions<SubscriptionOptions> options,
    MembershipCodeExchange exchange,
    IMembershipIdTokenValidator validator,
    IDataProtectionProvider protection)
{
    private readonly IDataProtector protector = protection.CreateProtector("VellPOS.Portal.OidcState.v1");

    public IReadOnlyList<string> Providers => new[] { "Google", "Apple" }.Where(IsConfigured).ToList();

    private bool IsConfigured(string provider) => provider switch
    {
        "Google" => !string.IsNullOrWhiteSpace(options.Value.Google.ClientId) && !string.IsNullOrWhiteSpace(options.Value.Google.ClientSecret),
        "Apple" => options.Value.Apple is { } apple && !string.IsNullOrWhiteSpace(apple.ClientId) && !string.IsNullOrWhiteSpace(apple.TeamId)
            && !string.IsNullOrWhiteSpace(apple.KeyId) && File.Exists(apple.PrivateKeyPath),
        _ => false,
    };

    public (string Url, string Cookie) Start(string provider, string purpose, PortalSession? session)
    {
        if (!IsConfigured(provider)) throw new PortalException("PROVIDER_OFF", StatusCodes.Status404NotFound);
        var (verifier, challenge) = MembershipPkce.Create();
        var state = new OidcState(provider, purpose, PortalTokens.New(), PortalTokens.New(), verifier,
            session is null ? null : Convert.ToHexString(session.TokenHash), session?.AccountId, DateTime.UtcNow.AddMinutes(10));
        return (MembershipPkce.AuthorizeUrl(provider, ClientId(provider), Redirect(provider), state.State, state.Nonce, challenge),
            protector.Protect(JsonSerializer.Serialize(state)));
    }

    public async Task<(OidcState State, string Subject, string? Email)> FinishAsync(string provider, string? code, string? state, string? cookie, CancellationToken cancellationToken)
    {
        OidcState? saved = null;
        try
        {
            if (!string.IsNullOrEmpty(cookie)) saved = JsonSerializer.Deserialize<OidcState>(protector.Unprotect(cookie));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            saved = null;
        }

        if (saved is null || saved.Provider != provider || saved.ExpiresAt <= DateTime.UtcNow || string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state)
            || !CryptographicOperations.FixedTimeEquals(PortalTokens.Hash(state), PortalTokens.Hash(saved.State)))
        {
            throw new PortalException("LINK_INVALID", StatusCodes.Status401Unauthorized);
        }

        try
        {
            var secret = provider == "Apple" ? AppleSecret() : options.Value.Google.ClientSecret!;
            var idToken = await exchange.ExchangeAsync(provider, ClientId(provider), secret, code, saved.Verifier, Redirect(provider), cancellationToken);
            var claims = await validator.ValidateAsync(provider, idToken, ClientId(provider), saved.Nonce, cancellationToken);
            if (!claims.SignatureValid || string.IsNullOrWhiteSpace(claims.Subject)) throw new PortalException("PROVIDER_OFF", StatusCodes.Status401Unauthorized);
            return (saved, claims.Subject, string.IsNullOrWhiteSpace(claims.Email) ? null : claims.Email);
        }
        catch (Exception exception) when (exception is MembershipException or HttpRequestException or JsonException or InvalidOperationException)
        {
            throw new PortalException("PROVIDER_OFF", StatusCodes.Status401Unauthorized);
        }
    }

    private string ClientId(string provider) => (provider == "Apple" ? options.Value.Apple.ClientId : options.Value.Google.ClientId)!;

    private string Redirect(string provider) => $"{options.Value.PublicOrigin.TrimEnd('/')}/api/account/oauth/{provider.ToLowerInvariant()}/callback";

    /// <summary>Apple تطلب client_secret موقّعاً ES256 بدل كلمة سر ثابتة. عمره 5 دقائق ولا يُحفظ.</summary>
    private string AppleSecret()
    {
        var apple = options.Value.Apple;
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(apple.PrivateKeyPath!));
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = apple.TeamId,
            Audience = "https://appleid.apple.com",
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(5),
            Claims = new Dictionary<string, object> { ["sub"] = apple.ClientId! },
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(key) { KeyId = apple.KeyId, CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } }, SecurityAlgorithms.EcdsaSha256),
        });
    }
}
