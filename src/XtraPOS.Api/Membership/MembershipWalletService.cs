using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Data;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Membership;

public sealed record MembershipCardDesignView(MembershipCardDesign Design, string ShopName, DateTime? UpdatedAtUtc, string? UpdatedByName, bool Stored);

public sealed record MembershipWalletIssued(MembershipWalletCardFace Face, string Ticket, string? GoogleUrl, bool Apple, bool Delivered, string Kind);

/// <summary>ما يُرسل للمتصفح ليطلب البصمة: التحدي، رقم البطاقة (معرّف المستخدم عند التسجيل)، والحالة المشفّرة التي يعيدها مع الرد.</summary>
public sealed record MembershipPasskeyChallenge(string Challenge, string RpId, string State, string? UserId, string? UserName, string? Title);

/// <summary>بطاقة فُتحت بالبصمة: وجهها، جلسة قصيرة لتجديد الرمز، وأول رمز متغير.</summary>
public sealed record MembershipPasskeyOpened(MembershipWalletCardFace Face, string Ticket, string Session, string Code, string? Otp, int Seconds, MembershipWalletIssued? Issued);

/// <summary>
/// «بطاقة العضوية في المحفظة»: إصدار البطاقة على الموقع العام (الصفحة التي يفتحها هاتف الزبون)، تسليمها لشاشة
/// البيع عبر الوسيط نفسه الذي يحمل حسابات Google، ومسح باركودها عند نقطة البيع.
/// البطاقة في نظام العضوية «حساب» مزوّده Wallet ومعرّفه رقم البطاقة، فتسري عليها قواعد الربط والتحقق نفسها.
/// </summary>
public sealed class MembershipWalletService(
    MembershipService membership,
    MembershipRelay relay,
    IOptions<MembershipOptions> options,
    IDataProtectionProvider protection,
    SqlConnectionFactory connections,
    MembershipPasskeyStore passkeys)
{
    // المسار المباشر (الموقع يملك القاعدة): بيع وزبون أُنشئت لهما بطاقة من رمز النقطة، فلا تُنشأ ثانية.
    private static readonly ConcurrentDictionary<string, long> UsedSaleCustomers = new();

    public const string DesignMigrationMissing = "قاعدة البيانات لم تُحدَّث بعد لتصميم بطاقة العضوية.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<Guid, (MembershipCardDesign? Design, long ReadAt)> DesignCache = new();

    public bool GoogleReady =>
        !string.IsNullOrWhiteSpace(options.Value.WalletGoogleIssuerId) && File.Exists(options.Value.WalletGoogleKeyFile ?? "");

    public bool AppleReady =>
        !string.IsNullOrWhiteSpace(options.Value.WalletApplePassTypeId)
        && !string.IsNullOrWhiteSpace(options.Value.WalletAppleTeamId)
        && File.Exists(options.Value.WalletAppleCertificateFile ?? "");

    // ---------------------------------------------------------------- التصميم (الإعدادات)

    public async Task<MembershipCardDesignView> ReadDesignAsync(Guid businessId, CancellationToken cancellationToken)
    {
        await using var connection = await membership.OpenCentralAsync(cancellationToken);
        var shop = await ShopNameAsync(connection, businessId, cancellationToken) ?? "";
        if (!await TableExistsAsync(connection, cancellationToken)) return new MembershipCardDesignView(MembershipCardDesign.Clean(null), shop, null, null, false);
        await using var command = new SqlCommand(
            "SELECT DesignJson, UpdatedAt, UpdatedByName FROM dbo.MembershipCardDesigns WHERE BusinessID = @business;", connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new MembershipCardDesignView(MembershipCardDesign.Clean(null), shop, null, null, false);
        return new MembershipCardDesignView(
            Parse(reader.GetString(0)),
            shop,
            DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            true);
    }

    public async Task<MembershipCardDesignView> SaveDesignAsync(Guid businessId, MembershipCardDesign? wanted, string? userName, CancellationToken cancellationToken)
    {
        var design = MembershipCardDesign.Clean(wanted);
        await using (var connection = await membership.OpenCentralAsync(cancellationToken))
        {
            if (!await TableExistsAsync(connection, cancellationToken)) throw new MembershipException("MEMBERSHIP_CARD_DESIGN_MIGRATION");
            await using var command = new SqlCommand(
                """
                UPDATE dbo.MembershipCardDesigns
                SET DesignJson = @json, UpdatedAt = SYSUTCDATETIME(), UpdatedByName = @by
                WHERE BusinessID = @business;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.MembershipCardDesigns (BusinessID, DesignJson, UpdatedAt, UpdatedByName)
                    VALUES (@business, @json, SYSUTCDATETIME(), @by);
                """, connection);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(design, Json);
            command.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = (object?)userName ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        DesignCache.TryRemove(businessId, out _);
        return await ReadDesignAsync(businessId, cancellationToken);
    }

    /// <summary>التصميم ليُنشر مع رمز النقطة أو رمز التسجيل. يُحفظ دقيقة في الذاكرة ولا يرمي أبداً.</summary>
    public async Task<MembershipCardDesign?> DesignForPublishAsync(Guid businessId, CancellationToken cancellationToken)
    {
        var now = Environment.TickCount64;
        if (DesignCache.TryGetValue(businessId, out var cached) && now - cached.ReadAt < 60_000) return cached.Design;
        MembershipCardDesign? design = null;
        try
        {
            var view = await ReadDesignAsync(businessId, cancellationToken);
            design = view.Stored ? view.Design : null;
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            design = null;
        }
        DesignCache[businessId] = (design, now);
        return design;
    }

    /// <summary>اسم الزبون وجواله وتصنيفه (اسم تسعيرته) ليُكتب على بطاقته. لا يرمي أبداً.</summary>
    public async Task<(string? Name, string? Phone, string? Tier, string? ShopName)> CustomerFaceAsync(Guid businessId, Guid? customerId, CancellationToken cancellationToken)
    {
        foreach (var central in new[] { true, false })
        {
            try
            {
                await using var connection = central ? await membership.OpenCentralAsync(cancellationToken) : new SqlConnection(connections.CreateBranchConnectionString());
                if (!central) await connection.OpenAsync(cancellationToken);
                var shop = await ShopNameAsync(connection, businessId, cancellationToken);
                if (customerId is not Guid id || id == Guid.Empty) return (null, null, null, shop);
                var found = await CustomerAsync(connection, id, cancellationToken);
                if (found.Name is not null) return (found.Name, found.Phone, found.Tier, shop);
            }
            catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
            {
            }
        }
        return (null, null, null, null);
    }

    private static async Task<(string? Name, string? Phone, string? Tier)> CustomerAsync(SqlConnection connection, Guid customerId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT customer.Name, customer.Phone, price.PriceName
            FROM dbo.Customers AS customer
            LEFT JOIN dbo.PriceTypes AS price ON price.PriceTypeID = customer.PriceTypeID
            WHERE customer.CustomerID = @id;
            """, connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = customerId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (null, null, null);
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static async Task<string?> ShopNameAsync(SqlConnection connection, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT BusinessName, BusinessDisplayName FROM dbo.Businesses WHERE BusinessID = @business;", connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return MembershipShop.From(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), null)?.ShopName;
    }

    private static async Task<bool> TableExistsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.MembershipCardDesigns', N'U') IS NULL THEN 0 ELSE 1 END;", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static MembershipCardDesign Parse(string json)
    {
        try
        {
            return MembershipCardDesign.Clean(JsonSerializer.Deserialize<MembershipCardDesign>(json, Json));
        }
        catch (JsonException)
        {
            return MembershipCardDesign.Clean(null);
        }
    }

    // ---------------------------------------------------------------- صفحة الهاتف (الموقع العام)

    /// <summary>ما يعرفه الموقع عن الرمز الممسوح: من الوسيط إن نشره فرع، وإلا من قاعدة الموقع نفسها.</summary>
    public async Task<MembershipWalletContext?> ContextAsync(string token, CancellationToken cancellationToken)
    {
        if (!MembershipLinks.IsEnrollmentToken(token)) return null;
        var relayed = relay.ReadWalletContext(token, DateTime.UtcNow);
        if (relayed is not null) return relayed;
        try
        {
            await using var connection = await membership.OpenCentralAsync(cancellationToken);
            Guid? business = null;
            await using (var counter = new SqlCommand("SELECT BusinessID FROM dbo.MembershipCounterCodes WHERE PublicToken = @token;", connection))
            {
                counter.Parameters.AddWithValue("@token", token);
                if (await counter.ExecuteScalarAsync(cancellationToken) is Guid id) business = id;
            }
            if (business is Guid counterBusiness)
            {
                var shop = await ShopNameAsync(connection, counterBusiness, cancellationToken);
                var design = await DesignForPublishAsync(counterBusiness, cancellationToken);
                // الزبون المُدخل الآن في البيع عند هذه النقطة (شاشة البيع تحدّث السطر كل ثانية).
                Guid? saleCustomer = null;
                Guid? sale = null;
                await using (var watched = new SqlCommand(
                    """
                    SELECT CustomerID, SaleContextID FROM dbo.MembershipCounterCodes
                    WHERE PublicToken = @token AND CustomerID IS NOT NULL AND UpdatedAt > DATEADD(second, -30, SYSUTCDATETIME());
                    """, connection))
                {
                    watched.Parameters.AddWithValue("@token", token);
                    await using var reader = await watched.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        saleCustomer = reader.GetGuid(0);
                        sale = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                    }
                }
                if (saleCustomer is null) return new MembershipWalletContext("Counter", shop, design, null, null, null) { BusinessId = counterBusiness };
                var known = await CustomerAsync(connection, saleCustomer.Value, cancellationToken);
                if (known.Name is null) return new MembershipWalletContext("Counter", shop, design, null, null, null) { BusinessId = counterBusiness };
                var used = UsedSaleCustomers.ContainsKey(SaleKey(token, sale, saleCustomer.Value));
                return new MembershipWalletContext(used ? "Used" : "Counter", shop, design, known.Name, known.Phone, known.Tier)
                {
                    SaleKey = SaleKey(token, sale, saleCustomer.Value),
                    BusinessId = counterBusiness,
                };
            }

            Guid? customer = null;
            var expired = false;
            await using (var enrollment = new SqlCommand(
                "SELECT BusinessID, CustomerID, Status, ExpiresAt FROM dbo.MembershipEnrollmentRequests WHERE TokenHash = @hash;", connection))
            {
                enrollment.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
                await using var reader = await enrollment.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                business = reader.GetGuid(0);
                customer = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                expired = reader.GetString(2) != "Pending" || DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc) <= DateTime.UtcNow;
            }
            var face = await CustomerFaceAsync(business.Value, customer, cancellationToken);
            return new MembershipWalletContext(expired ? "Expired" : "Enrollment", face.ShopName, await DesignForPublishAsync(business.Value, cancellationToken), face.Name, face.Phone, face.Tier) { BusinessId = business };
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// ينشئ البطاقة (أو يعيد بطاقة الهاتف المحفوظة في ticket) ويسلّمها: لرمز النقطة تصل شاشة البيع كحساب ممسوح،
    /// ولرمز التسجيل (شاشة إضافة/تعديل زبون) تصل البائع كحساب مثبت يُربط بالزبون عند الحفظ.
    /// </summary>
    public async Task<MembershipWalletIssued> IssueAsync(string token, string? name, string? phone, string? ticket, string? origin, CancellationToken cancellationToken, string? fixedNumber = null)
    {
        var context = await ContextAsync(token, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        if (context.Kind == "Expired") throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        if (context.Kind == "Used") throw new MembershipException("MEMBERSHIP_CARD_USED");
        var saved = MembershipWalletTicket.Unprotect(protection, ticket);
        var cardName = MembershipWalletCard.CleanName(context.CustomerName) ?? MembershipWalletCard.CleanName(name) ?? saved?.Name
            ?? throw new MembershipException("MEMBERSHIP_CARD_NAME");
        var cardPhone = MembershipWalletCard.CleanPhone(context.CustomerPhone) ?? MembershipWalletCard.CleanPhone(phone) ?? saved?.Phone;
        if (!string.IsNullOrWhiteSpace(phone) && MembershipWalletCard.CleanPhone(phone) is null) throw new MembershipException("MEMBERSHIP_CARD_PHONE");
        var number = fixedNumber ?? saved?.Number ?? MembershipWalletCard.NewNumber();
        var face = MembershipWalletCardFace.From(number, cardName, cardPhone, context.ShopName, context.Card, context.Tier ?? saved?.Tier);
        var display = MembershipWalletCard.Display(number, cardName, cardPhone);
        relay.SaveCard(new MembershipWalletCardInfo(number, cardName, cardPhone), DateTime.UtcNow);

        var delivered = false;
        if (context.Kind == "Counter")
        {
            if (relay.ReadCounter(token, DateTime.UtcNow) is not null)
            {
                delivered = relay.CompleteCounterRemembered(token, MembershipWalletCard.Provider, number, display, display, DateTime.UtcNow);
            }
            else
            {
                try
                {
                    var status = await membership.CounterStatusAsync(token, cancellationToken);
                    if (status.Status == "Pending")
                    {
                        await membership.ApplyRemoteCounterAsync(token, new SharedCounterView("Verified", MembershipWalletCard.Provider, number, display, display), cancellationToken);
                        delivered = true;
                    }
                }
                catch (Exception exception) when (exception is MembershipException or SqlException)
                {
                    delivered = false;
                }
            }
            if (delivered && context.CustomerName is not null)
            {
                relay.MarkCounterCustomerUsed(token);
                if (context.SaleKey is string saleKey)
                {
                    if (UsedSaleCustomers.Count > 2000) UsedSaleCustomers.Clear();
                    UsedSaleCustomers[saleKey] = Environment.TickCount64;
                }
            }
        }
        else
        {
            delivered = relay.CompleteEnrollmentCard(token, number, display, DateTime.UtcNow)
                || await CompleteEnrollmentInSqlAsync(token, number, display, cancellationToken);
            if (!delivered) throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        }

        return new MembershipWalletIssued(face, MembershipWalletTicket.Protect(protection, face), GoogleUrl(face, origin), AppleReady, delivered, context.Kind);
    }

    /// <summary>المسار المباشر (الموقع يملك القاعدة): مثل ما يفعله دخول Google لرمز التسجيل، بلا جولة دخول.</summary>
    private async Task<bool> CompleteEnrollmentInSqlAsync(string token, string number, string display, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await membership.OpenCentralAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using (var update = new SqlCommand(
                """
                UPDATE dbo.MembershipEnrollmentRequests
                SET Provider = @provider, ProviderSubject = @subject, ProviderEmail = @display, ProviderAccountDisplay = @display
                WHERE TokenHash = @hash AND Status = N'Pending' AND ExpiresAt > SYSUTCDATETIME();
                """, connection, transaction))
            {
                update.Parameters.AddWithValue("@provider", MembershipWalletCard.Provider);
                update.Parameters.AddWithValue("@subject", number);
                update.Parameters.AddWithValue("@display", display);
                update.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return false;
                }
            }
            await using (var insert = new SqlCommand(
                """
                INSERT INTO dbo.MembershipAuthAttempts
                    (AttemptID, BusinessID, CustomerID, Provider, StateHash, Nonce, PkceVerifier, ProviderSubject, Status, ExpiresAt, CreatedAt, OwnershipVerifiedAt)
                VALUES
                    (NEWID(), NULL, NULL, @provider, @state, N'wallet', N'wallet', @subject, N'Authenticated', DATEADD(minute, 15, SYSUTCDATETIME()), SYSUTCDATETIME(), NULL);
                """, connection, transaction))
            {
                insert.Parameters.AddWithValue("@provider", MembershipWalletCard.Provider);
                insert.Parameters.Add("@state", SqlDbType.Binary, 32).Value = RandomNumberGenerator.GetBytes(32);
                insert.Parameters.AddWithValue("@subject", number);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return false;
        }
    }

    public string? GoogleUrl(MembershipWalletCardFace face, string? origin)
    {
        if (!GoogleReady) return null;
        var account = GoogleWalletPass.ReadServiceAccount(options.Value.WalletGoogleKeyFile);
        if (account is null) return null;
        try
        {
            return GoogleWalletPass.SaveUrl(options.Value.WalletGoogleIssuerId!.Trim(), account, origin, face, DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private static string SaleKey(string token, Guid? sale, Guid customer) => $"{token}|{sale:N}|{customer:N}";

    // ---------------------------------------------------------------- البصمة والرمز المتغير

    private const string CreatePurpose = "create";
    private const string OpenPurpose = "get";
    private const string SessionPurpose = "session";
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(15);

    /// <summary>تحدي تسجيل البصمة لبطاقة تُنشأ من هذا الرمز. يرمي الأخطاء نفسها التي يرميها الإنشاء (رمز منتهٍ، اسم ناقص).</summary>
    public async Task<MembershipPasskeyChallenge> PasskeyCreateOptionsAsync(string token, string? name, string? ticket, string origin, CancellationToken cancellationToken)
    {
        var context = await ContextAsync(token, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        if (context.Kind == "Expired") throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        if (context.Kind == "Used") throw new MembershipException("MEMBERSHIP_CARD_USED");
        var saved = MembershipWalletTicket.Unprotect(protection, ticket);
        var cardName = MembershipWalletCard.CleanName(context.CustomerName) ?? MembershipWalletCard.CleanName(name) ?? saved?.Name
            ?? throw new MembershipException("MEMBERSHIP_CARD_NAME");
        // بطاقة هذا الهاتف المحفوظة تبقى برقمها ما لم يكن لها مفتاح بصمة سابق (فلا يتبدل صاحبها بمسح جديد).
        var number = saved is not null && !passkeys.HasPasskey(saved.Number) ? saved.Number : MembershipWalletCard.NewNumber();
        var challenge = RandomNumberGenerator.GetBytes(32);
        var encoded = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(challenge);
        var state = MembershipPasskeyStates.Protect(protection, new MembershipPasskeyState(CreatePurpose, encoded, number, token), ChallengeLifetime);
        var face = MembershipWalletCardFace.From(number, cardName, null, context.ShopName, context.Card, context.Tier);
        return new MembershipPasskeyChallenge(
            encoded,
            MembershipPasskey.RpId(origin),
            state,
            Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Text.Encoding.ASCII.GetBytes(number)),
            cardName,
            face.Title);
    }

    /// <summary>الزبون لمس البصمة: يُتحقق من الرد، تُنشأ البطاقة وتُسلَّم للبائع، ويُحفظ مفتاحها.</summary>
    public async Task<MembershipPasskeyOpened> PasskeyRegisterAsync(
        string token, string? state, string? name, string? phone, byte[]? clientDataJson, byte[]? attestationObject, string origin, CancellationToken cancellationToken)
    {
        var known = MembershipPasskeyStates.Unprotect(protection, state, CreatePurpose);
        if (known?.Number is null || known.Token != token) throw new MembershipException("MEMBERSHIP_PASSKEY_EXPIRED");
        var registered = MembershipPasskey.VerifyRegistration(
                clientDataJson, attestationObject, Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(known.Challenge), origin)
            ?? throw new MembershipException("MEMBERSHIP_PASSKEY_INVALID");
        var context = await ContextAsync(token, cancellationToken);
        var issued = await IssueAsync(token, name, phone, null, origin, cancellationToken, known.Number);
        var now = DateTime.UtcNow;
        passkeys.Save(registered, issued.Face, now, context?.BusinessId, context?.Tier);
        return Opened(issued.Face, now, issued, context?.BusinessId);
    }

    /// <summary>تحدي فتح البطاقة من الأيقونة المثبتة: بلا رمز ولا اسم، الهاتف يختار مفتاحه بنفسه.</summary>
    public MembershipPasskeyChallenge PasskeyOpenOptions(string origin)
    {
        var encoded = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var state = MembershipPasskeyStates.Protect(protection, new MembershipPasskeyState(OpenPurpose, encoded, null, null), ChallengeLifetime);
        return new MembershipPasskeyChallenge(encoded, MembershipPasskey.RpId(origin), state, null, null, null);
    }

    public async Task<MembershipPasskeyOpened> PasskeyOpenAsync(string? state, string? credentialId, byte[]? clientDataJson, byte[]? authenticatorData, byte[]? signature, string origin, CancellationToken cancellationToken)
    {
        var known = MembershipPasskeyStates.Unprotect(protection, state, OpenPurpose) ?? throw new MembershipException("MEMBERSHIP_PASSKEY_EXPIRED");
        var passkey = passkeys.Find(credentialId) ?? throw new MembershipException("MEMBERSHIP_PASSKEY_UNKNOWN");
        var count = MembershipPasskey.VerifyAssertion(
                clientDataJson, authenticatorData, signature, passkey.PublicKey, Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(known.Challenge), origin)
            ?? throw new MembershipException("MEMBERSHIP_PASSKEY_INVALID");
        var now = DateTime.UtcNow;
        passkeys.Used(passkey.CredentialId, count, now);
        return Opened(await CurrentFaceAsync(passkey, cancellationToken), now, null, passkey.BusinessId);
    }

    /// <summary>البطاقة بآخر «تصميم بطاقة العضوية» للشركة: تغيير التصميم يظهر على كل بطاقة عند فتحها التالي.</summary>
    private async Task<MembershipWalletCardFace> CurrentFaceAsync(MembershipPasskeyStore.Passkey passkey, CancellationToken cancellationToken)
    {
        if (passkey.BusinessId is not Guid business) return passkey.Face;
        var relayed = relay.ReadDesign(business);
        var design = relayed?.Card;
        var shop = relayed?.ShopName;
        if (design is null)
        {
            try
            {
                var view = await ReadDesignAsync(business, cancellationToken);
                if (!view.Stored) return passkey.Face;
                design = view.Design;
                shop = view.ShopName;
            }
            catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
            {
                return passkey.Face;
            }
        }
        return MembershipWalletCardFace.From(passkey.Face.Number, passkey.Face.Name, passkey.Face.Phone, shop, design, passkey.Tier);
    }

    /// <summary>الصفحة المفتوحة تجدد الرمز كل دقيقة بجلستها القصيرة، بلا بصمة ثانية.</summary>
    public (string Code, string? Otp, int Seconds)? PasskeyNewCode(string? session)
    {
        var known = MembershipPasskeyStates.Unprotect(protection, session, SessionPurpose);
        if (known?.Number is null) return null;
        var code = passkeys.NewCode(known.Number, DateTime.UtcNow, Guid.TryParse(known.Token, out var business) ? business : null);
        return (code.Code, code.Short, (int)MembershipLiveCode.Lifetime.TotalSeconds);
    }

    private MembershipPasskeyOpened Opened(MembershipWalletCardFace face, DateTime utcNow, MembershipWalletIssued? issued, Guid? businessId)
    {
        var code = passkeys.NewCode(face.Number, utcNow, businessId);
        return new MembershipPasskeyOpened(
            face,
            MembershipWalletTicket.Protect(protection, face),
            // الجلسة تحمل الشركة (في خانة Token) ليبقى للرمز المجدَّد رقمه القصير.
            MembershipPasskeyStates.Protect(protection, new MembershipPasskeyState(SessionPurpose, "", face.Number, businessId?.ToString("N")), SessionLifetime),
            code.Code,
            code.Short,
            (int)MembershipLiveCode.Lifetime.TotalSeconds,
            issued);
    }

    public MembershipWalletCardFace? ReadTicket(string? ticket) => MembershipWalletTicket.Unprotect(protection, ticket);

    public byte[]? ApplePass(MembershipWalletCardFace face)
    {
        if (!AppleReady) return null;
        var settings = options.Value;
        try
        {
            using var signer = new X509Certificate2(settings.WalletAppleCertificateFile!, settings.WalletAppleCertificatePassword, X509KeyStorageFlags.EphemeralKeySet);
            using var intermediate = File.Exists(settings.WalletAppleWwdrFile ?? "") ? new X509Certificate2(settings.WalletAppleWwdrFile!) : null;
            return AppleWalletPass.Build(settings.WalletApplePassTypeId!.Trim(), settings.WalletAppleTeamId!.Trim(), face, signer, intermediate, DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- نقطة البيع (قارئ الباركود)

    /// <summary>
    /// البائع مسح باركود البطاقة بقارئ الباركود. بطاقة مربوطة بزبون = تحقق ناجح له. بطاقة غير مربوطة تُحفظ دقائق
    /// عند هذه النقطة كحساب غير مسجّل، فيربطها البائع بزبون أو يضيف زبوناً جديداً بالأزرار المعتادة.
    /// </summary>
    public async Task<(string Status, Guid? CustomerId, string? Account)> ScanAsync(
        Guid businessId, Guid branchId, Guid counterId, string? scanned, Func<string, Task<MembershipWalletCardInfo?>>? lookup, CancellationToken cancellationToken,
        Func<string, Task<MembershipWalletCardInfo?>>? redeem = null, bool otp = false)
    {
        var number = MembershipWalletCard.Normalize(scanned);
        MembershipWalletCardInfo? redeemed = null;
        // «إدخال OTP»: الخانات الأربع الظاهرة تحت الرمز، يكتبها البائع الذي لا يملك قارئاً يقرأ من الشاشة.
        var brief = otp ? new string((scanned ?? "").Where(char.IsDigit).Select(item => (char)('0' + char.GetNumericValue(item))).ToArray()) : null;
        if (otp && brief is not { Length: 4 }) return ("Invalid", null, null);
        if (number is null && (brief ?? MembershipLiveCode.Normalize(scanned)) is string live)
        {
            // الرمز المتغير من بطاقة فُتحت بالبصمة: يُستبدل برقم البطاقة عند الموقع العام، ولمرة واحدة.
            number = brief is null ? passkeys.Redeem(live, DateTime.UtcNow) : passkeys.RedeemShort(live, businessId, DateTime.UtcNow);
            if (number is null && redeem is not null)
            {
                try
                {
                    redeemed = await redeem(live);
                    number = MembershipWalletCard.Normalize(redeemed?.Number);
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException)
                {
                    number = null;
                }
            }
            if (number is null) return ("Expired", null, null);
        }
        if (number is null) return ("Invalid", null, null);
        await using (var connection = await membership.OpenCentralAsync(cancellationToken))
        {
            await using var find = new SqlCommand(
                """
                UPDATE dbo.CustomerMembershipIdentities
                SET LastAuthenticatedAt = SYSUTCDATETIME()
                OUTPUT inserted.CustomerID
                WHERE Provider = @provider AND ProviderSubject = @subject AND Status = N'Active';
                """, connection);
            find.Parameters.AddWithValue("@provider", MembershipWalletCard.Provider);
            find.Parameters.AddWithValue("@subject", number);
            if (await find.ExecuteScalarAsync(cancellationToken) is Guid customer) return ("Verified", customer, null);
        }

        var info = redeemed ?? relay.ReadCard(number);
        if (info is null && lookup is not null)
        {
            try
            {
                info = await lookup(number);
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException)
            {
                info = null;
            }
        }
        var display = MembershipWalletCard.Display(number, info?.Name, info?.Phone);
        await membership.EnsureCounterTokenAsync(businessId, branchId, counterId, cancellationToken);
        await using (var connection = await membership.OpenCentralAsync(cancellationToken))
        {
            await using var pending = new SqlCommand(
                """
                UPDATE dbo.MembershipCounterCodes
                SET PendingProvider = @provider, PendingSubject = @subject, PendingEmail = @display, PendingAt = SYSUTCDATETIME()
                WHERE CounterID = @id;
                """, connection);
            pending.Parameters.AddWithValue("@provider", MembershipWalletCard.Provider);
            pending.Parameters.AddWithValue("@subject", number);
            pending.Parameters.AddWithValue("@display", display);
            pending.Parameters.AddWithValue("@id", counterId);
            await pending.ExecuteNonQueryAsync(cancellationToken);
        }
        return ("Unlinked", null, display);
    }
}
