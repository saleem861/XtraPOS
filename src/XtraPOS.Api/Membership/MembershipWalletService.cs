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

public sealed record MembershipCardDesignView(MembershipCardDesign Design, string ShopName, DateTime? UpdatedAtUtc, string? UpdatedByName, bool Stored)
{
    public string? IconVersion { get; init; }
    public byte[]? Icon192 { get; init; }
    /// <summary>زبائن لهم حساب Google/Apple مربوط، وكم منهم صارت له بطاقة بصمة.</summary>
    public int LegacyMembers { get; init; }
    public int LegacyConverted { get; init; }
}

/// <summary>عرض «فعّل البصمة وثبّت بطاقتك» لعضو قديم تحقق منه فرع للتو.</summary>
public sealed record MembershipUpgradeOffer(MembershipMemberFace Member, MembershipWalletCardFace Preview);

public sealed record MembershipWalletIssued(MembershipWalletCardFace Face, string Ticket, string? GoogleUrl, bool Apple, bool Delivered, string Kind);

/// <summary>ما يُرسل للمتصفح ليطلب البصمة: التحدي، رقم البطاقة (معرّف المستخدم عند التسجيل)، والحالة المشفّرة التي يعيدها مع الرد.</summary>
public sealed record MembershipPasskeyChallenge(string Challenge, string RpId, string State, string? UserId, string? UserName, string? Title)
{
    /// <summary>مفاتيح بطاقات المحل (excludeCredentials): هاتف يحمل أحدها صاحبه زبون عائد.</summary>
    public IReadOnlyList<string> Known { get; init; } = [];
}

/// <summary>بطاقة فُتحت بالبصمة: وجهها، جلسة قصيرة لتجديد الرمز، وأول رمز متغير.</summary>
public sealed record MembershipPasskeyOpened(MembershipWalletCardFace Face, string Ticket, string Session, string Code, string? Otp, int Seconds, MembershipWalletIssued? Issued)
{
    public Guid? BusinessId { get; init; }
    public string? IconVersion { get; init; }
    /// <summary>مفتاح هذه البطاقة (base64url) ليولّد هاتف صاحبها رمزها بلا إنترنت. null إن لم تُعرف شركتها.</summary>
    public string? OfflineKey { get; init; }
    /// <summary>بطاقة بكلمة سر: معرّفها الذي يحفظه الهاتف ليفتحها بكلمة السر لاحقاً.</summary>
    public string? PasswordId { get; init; }
}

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
    MembershipPasskeyStore passkeys,
    MembershipCodeSecrets secrets,
    MembershipCardIconStore icons,
    MembershipUpgrades upgrades,
    XtraPOS.Api.Customers.CustomerPurchasesService purchases)
{
    // المسار المباشر (الموقع يملك القاعدة): بيع وزبون أُنشئت لهما بطاقة من رمز النقطة، فلا تُنشأ ثانية.
    private static readonly ConcurrentDictionary<string, long> UsedSaleCustomers = new();

    public const string DesignMigrationMissing = "قاعدة البيانات لم تُحدَّث بعد لتصميم بطاقة العضوية.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<Guid, (MembershipCardDesign? Design, string? IconVersion, long ReadAt)> DesignCache = new();

    public bool GoogleReady =>
        !string.IsNullOrWhiteSpace(options.Value.WalletGoogleIssuerId) && File.Exists(options.Value.WalletGoogleKeyFile ?? "");

    public bool AppleReady =>
        !string.IsNullOrWhiteSpace(options.Value.WalletApplePassTypeId)
        && !string.IsNullOrWhiteSpace(options.Value.WalletAppleTeamId)
        && File.Exists(options.Value.WalletAppleCertificateFile ?? "");

    // ---------------------------------------------------------------- التصميم (الإعدادات)

    public async Task<MembershipCardDesignView> ReadDesignAsync(Guid businessId, CancellationToken cancellationToken, bool reconcile = true, bool counts = false)
    {
        if (reconcile) await ReconcileDesignAsync(businessId, cancellationToken);
        await using var connection = await membership.OpenCentralAsync(cancellationToken);
        var shop = await ShopNameAsync(connection, businessId, cancellationToken) ?? "";
        var (members, converted) = counts ? await LegacyCountsAsync(connection, businessId, cancellationToken) : (0, 0);
        var empty = new MembershipCardDesignView(MembershipCardDesign.Clean(null), shop, null, null, false) { LegacyMembers = members, LegacyConverted = converted };
        if (await ReadRowAsync(connection, businessId, cancellationToken) is not DesignRow row) return empty;
        return new MembershipCardDesignView(Parse(row.Json), shop, row.UpdatedAtUtc, row.UpdatedByName, true)
        {
            IconVersion = MembershipCardIcon.IsVersion(row.IconVersion) ? row.IconVersion : null,
            Icon192 = MembershipCardIcon.IsVersion(row.IconVersion) ? row.Icon192 : null,
            LegacyMembers = members,
            LegacyConverted = converted,
        };
    }

    private sealed record DesignRow(string Json, DateTime UpdatedAtUtc, string? UpdatedByName, byte[]? Icon192, byte[]? Icon512, string? IconVersion, bool Icons);

    private static async Task<DesignRow?> ReadRowAsync(SqlConnection connection, Guid businessId, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, cancellationToken)) return null;
        var icons = await IconColumnsAsync(connection, cancellationToken);
        await using var command = new SqlCommand(
            "SELECT DesignJson, UpdatedAt, UpdatedByName" + (icons ? ", Icon192, Icon512, IconVersion" : "") + " FROM dbo.MembershipCardDesigns WHERE BusinessID = @business;", connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new DesignRow(
            reader.GetString(0),
            DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            icons && !reader.IsDBNull(3) ? (byte[])reader[3] : null,
            icons && !reader.IsDBNull(4) ? (byte[])reader[4] : null,
            icons && !reader.IsDBNull(5) ? reader.GetString(5) : null,
            icons);
    }

    private static async Task<bool> IconColumnsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.MembershipCardDesigns', N'IconVersion') IS NULL THEN 0 ELSE 1 END;", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task WriteRowAsync(SqlConnection connection, Guid businessId, DesignRow row, CancellationToken cancellationToken)
    {
        var icons = await IconColumnsAsync(connection, cancellationToken);
        await using var command = new SqlCommand(
            "UPDATE dbo.MembershipCardDesigns SET DesignJson = @json, UpdatedAt = @at, UpdatedByName = @by"
            + (icons ? ", Icon192 = @icon192, Icon512 = @icon512, IconVersion = @version" : "")
            + " WHERE BusinessID = @business;"
            + " IF @@ROWCOUNT = 0 INSERT INTO dbo.MembershipCardDesigns (BusinessID, DesignJson, UpdatedAt, UpdatedByName"
            + (icons ? ", Icon192, Icon512, IconVersion" : "")
            + ") VALUES (@business, @json, @at, @by" + (icons ? ", @icon192, @icon512, @version" : "") + ");", connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = row.Json;
        command.Parameters.Add("@at", SqlDbType.DateTime2).Value = row.UpdatedAtUtc;
        command.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = (object?)row.UpdatedByName ?? DBNull.Value;
        if (icons)
        {
            command.Parameters.Add("@icon192", SqlDbType.VarBinary, -1).Value = (object?)row.Icon192 ?? DBNull.Value;
            command.Parameters.Add("@icon512", SqlDbType.VarBinary, -1).Value = (object?)row.Icon512 ?? DBNull.Value;
            command.Parameters.Add("@version", SqlDbType.NVarChar, 32).Value = (object?)row.IconVersion ?? DBNull.Value;
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// جهاز برنامج الفرع يحفظ التصميم في قاعدته؛ الأحدث بينها وبين الإدارة المركزية يُنسخ إلى الأخرى، فما يحفظه
    /// المالك على أي جهاز يصل كل الفروع، ويبقى التصميم مقروءاً والمركز مقطوع. لا يرمي أبداً.
    /// </summary>
    private async Task ReconcileDesignAsync(Guid businessId, CancellationToken cancellationToken)
    {
        if (!membership.RecordsBranchOperations) return;
        try
        {
            var central = await purchases.OpenCentralAsync(cancellationToken);
            if (central is null) return;
            await using (central)
            {
                await using var local = await membership.OpenCentralAsync(cancellationToken);
                if (!await TableExistsAsync(local, cancellationToken) || !await TableExistsAsync(central, cancellationToken)) return;
                var here = await ReadRowAsync(local, businessId, cancellationToken);
                var there = await ReadRowAsync(central, businessId, cancellationToken);
                // قاعدة لم تُرحَّل بعد لأعمدة الأيقونة لا يُنسخ منها ولا إليها ما يُسقط الأيقونة.
                if (here is { Icons: false } || there is { Icons: false }) return;
                if (there is not null && (here is null || there.UpdatedAtUtc > here.UpdatedAtUtc)) await WriteRowAsync(local, businessId, there, cancellationToken);
                else if (here is not null && (there is null || here.UpdatedAtUtc > there.UpdatedAtUtc)) await WriteRowAsync(central, businessId, here, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
        }
    }

    private static async Task<(int Members, int Converted)> LegacyCountsAsync(SqlConnection connection, Guid businessId, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand(
                """
                SELECT COUNT(*), COUNT(card.CustomerID)
                FROM (SELECT DISTINCT CustomerID FROM dbo.CustomerMembershipIdentities
                      WHERE BusinessID = @business AND Status = N'Active' AND Provider IN (N'Google', N'Apple')) AS old
                LEFT JOIN (SELECT DISTINCT CustomerID FROM dbo.CustomerMembershipIdentities
                           WHERE BusinessID = @business AND Status = N'Active' AND Provider = N'Wallet') AS card
                    ON card.CustomerID = old.CustomerID;
                """, connection);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? (reader.GetInt32(0), reader.GetInt32(1)) : (0, 0);
        }
        catch (SqlException)
        {
            return (0, 0);
        }
    }

    /// <summary>رفع أيقونة الشركة (أو حذفها بـ null) من «تصميم بطاقة العضوية».</summary>
    public async Task<MembershipCardDesignView> SaveIconAsync(Guid businessId, MembershipCardIcon? icon, string? userName, CancellationToken cancellationToken)
    {
        await ReconcileDesignAsync(businessId, cancellationToken);
        await using (var connection = await membership.OpenCentralAsync(cancellationToken))
        {
            if (!await TableExistsAsync(connection, cancellationToken) || !await IconColumnsAsync(connection, cancellationToken)) throw new MembershipException("MEMBERSHIP_CARD_DESIGN_MIGRATION");
            await using var command = new SqlCommand(
                """
                UPDATE dbo.MembershipCardDesigns
                SET Icon192 = @icon192, Icon512 = @icon512, IconVersion = @version, UpdatedAt = SYSUTCDATETIME(), UpdatedByName = @by
                WHERE BusinessID = @business;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.MembershipCardDesigns (BusinessID, DesignJson, UpdatedAt, UpdatedByName, Icon192, Icon512, IconVersion)
                    VALUES (@business, @json, SYSUTCDATETIME(), @by, @icon192, @icon512, @version);
                """, connection);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(MembershipCardDesign.Clean(null), Json);
            command.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = (object?)userName ?? DBNull.Value;
            command.Parameters.Add("@icon192", SqlDbType.VarBinary, -1).Value = (object?)icon?.Png192 ?? DBNull.Value;
            command.Parameters.Add("@icon512", SqlDbType.VarBinary, -1).Value = (object?)icon?.Png512 ?? DBNull.Value;
            command.Parameters.Add("@version", SqlDbType.NVarChar, 32).Value = (object?)icon?.Version ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        DesignCache.TryRemove(businessId, out _);
        await ReconcileDesignAsync(businessId, cancellationToken);
        return await ReadDesignAsync(businessId, cancellationToken, reconcile: false, counts: true);
    }

    /// <summary>أيقونة الشركة من قاعدة هذا الجهاز (ليرسلها الفرع للموقع، أو ليعرضها الموقع الذي يملك القاعدة). لا يرمي.</summary>
    public async Task<MembershipCardIcon?> ReadIconAsync(Guid businessId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await membership.OpenCentralAsync(cancellationToken);
            var row = await ReadRowAsync(connection, businessId, cancellationToken);
            return row is { Icon192: not null, Icon512: not null } && MembershipCardIcon.IsVersion(row.IconVersion)
                ? new MembershipCardIcon(row.IconVersion!, row.Icon192, row.Icon512)
                : null;
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>الموقع العام: نسخة أيقونة الشركة كما نشرها فرع، وإلا من قاعدة الموقع نفسها. null = لا أيقونة.</summary>
    public async Task<string?> PublicIconVersionAsync(Guid? businessId, CancellationToken cancellationToken)
    {
        if (businessId is not Guid business || business == Guid.Empty) return null;
        if (icons.Version(business) is string version) return version;
        return (await PublishStateAsync(business, cancellationToken)).IconVersion;
    }

    public async Task<byte[]?> PublicIconAsync(Guid businessId, int size, CancellationToken cancellationToken)
    {
        if (size is not (192 or 512)) return null;
        if (icons.Read(businessId, size) is byte[] stored) return stored;
        var icon = await ReadIconAsync(businessId, cancellationToken);
        return icon is null ? null : size == 192 ? icon.Png192 : icon.Png512;
    }

    public async Task<MembershipCardDesignView> SaveDesignAsync(Guid businessId, MembershipCardDesign? wanted, string? userName, CancellationToken cancellationToken)
    {
        var design = MembershipCardDesign.Clean(wanted);
        await ReconcileDesignAsync(businessId, cancellationToken);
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
        await ReconcileDesignAsync(businessId, cancellationToken);
        return await ReadDesignAsync(businessId, cancellationToken, reconcile: false, counts: true);
    }

    /// <summary>التصميم ليُنشر مع رمز النقطة أو رمز التسجيل. يُحفظ دقيقة في الذاكرة ولا يرمي أبداً.</summary>
    public async Task<MembershipCardDesign?> DesignForPublishAsync(Guid businessId, CancellationToken cancellationToken) =>
        (await PublishStateAsync(businessId, cancellationToken)).Design;

    /// <summary>التصميم ونسخة الأيقونة كما في قاعدة هذا الجهاز (بعد مطابقتها مع المركز). دقيقة في الذاكرة، ولا يرمي.</summary>
    public async Task<(MembershipCardDesign? Design, string? IconVersion)> PublishStateAsync(Guid businessId, CancellationToken cancellationToken)
    {
        var now = Environment.TickCount64;
        if (DesignCache.TryGetValue(businessId, out var cached) && now - cached.ReadAt < 60_000) return (cached.Design, cached.IconVersion);
        MembershipCardDesign? design = null;
        string? icon = null;
        try
        {
            var view = await ReadDesignAsync(businessId, cancellationToken);
            design = view.Stored ? view.Design : null;
            icon = view.IconVersion;
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            design = null;
        }
        DesignCache[businessId] = (design, icon, now);
        return (design, icon);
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

    /// <summary>رمز نقطة يُعرض بختم: هل الختم الممسوح صالح الآن؟ (رموز التسجيل والبرامج الأقدم بلا ختم.)</summary>
    public bool StampOk(MembershipWalletContext context, string token, string? stamp) =>
        !context.Stamped || MembershipCounterStamp.Valid(secrets.Find(context.BusinessId), token, stamp, DateTime.UtcNow);

    /// <summary>البطاقة تصل شاشة البيع عند النقطة صاحبة الرمز كحساب ممسوح (من الموقع مباشرة أو عبر قاعدة الفرع).</summary>
    private async Task<bool> DeliverToCounterAsync(string token, MembershipWalletContext context, string number, string display, CancellationToken cancellationToken, bool newCard = true)
    {
        var delivered = false;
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
        // بطاقة جديدة أُنشئت باسم زبون البيع: رمزه لا يُنشئ بطاقة ثانية. بطاقة قائمة فُتحت بالبصمة لا تستهلكه.
        if (delivered && newCard && context.CustomerName is not null)
        {
            relay.MarkCounterCustomerUsed(token);
            if (context.SaleKey is string saleKey)
            {
                if (UsedSaleCustomers.Count > 2000) UsedSaleCustomers.Clear();
                UsedSaleCustomers[saleKey] = Environment.TickCount64;
            }
        }
        return delivered;
    }

    /// <summary>
    /// ينشئ البطاقة (أو يعيد بطاقة الهاتف المحفوظة في ticket) ويسلّمها: لرمز النقطة تصل شاشة البيع كحساب ممسوح،
    /// ولرمز التسجيل (شاشة إضافة/تعديل زبون) تصل البائع كحساب مثبت يُربط بالزبون عند الحفظ.
    /// </summary>
    public async Task<MembershipWalletIssued> IssueAsync(string token, string? name, string? phone, string? ticket, string? origin, CancellationToken cancellationToken, string? fixedNumber = null, string? stamp = null, bool stampChecked = false)
    {
        var context = await ContextAsync(token, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        if (context.Kind == "Expired" || (!stampChecked && !StampOk(context, token, stamp))) throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        if (context.Kind == "Used") throw new MembershipException("MEMBERSHIP_CARD_USED");
        var saved = MembershipWalletTicket.Unprotect(protection, ticket);
        var cardName = MembershipWalletCard.CleanName(context.CustomerName) ?? MembershipWalletCard.CleanName(name) ?? saved?.Name ?? MembershipWalletCard.GuestName;
        var cardPhone = MembershipWalletCard.CleanPhone(context.CustomerPhone) ?? MembershipWalletCard.CleanPhone(phone) ?? saved?.Phone;
        if (!string.IsNullOrWhiteSpace(phone) && MembershipWalletCard.CleanPhone(phone) is null) throw new MembershipException("MEMBERSHIP_CARD_PHONE");
        var number = fixedNumber ?? saved?.Number ?? MembershipWalletCard.NewNumber();
        var face = MembershipWalletCardFace.From(number, cardName, cardPhone, context.ShopName, context.Card, context.Tier ?? saved?.Tier);
        var display = MembershipWalletCard.Display(number, cardName, cardPhone);
        relay.SaveCard(new MembershipWalletCardInfo(number, MembershipWalletCard.KnownName(cardName), cardPhone), DateTime.UtcNow);

        var delivered = false;
        if (context.Kind == "Counter")
        {
            delivered = await DeliverToCounterAsync(token, context, number, display, cancellationToken);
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

    /// <summary>تحدي تسجيل البصمة لبطاقة تُنشأ من هذا الرمز. يرمي الأخطاء نفسها التي يرميها الإنشاء (رمز منتهٍ أو مستعمل).</summary>
    public async Task<MembershipPasskeyChallenge> PasskeyCreateOptionsAsync(string token, string? name, string? ticket, string origin, CancellationToken cancellationToken, string? stamp = null, bool another = false)
    {
        var context = await ContextAsync(token, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        if (context.Kind == "Expired" || !StampOk(context, token, stamp)) throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        if (context.Kind == "Used") throw new MembershipException("MEMBERSHIP_CARD_USED");
        var saved = MembershipWalletTicket.Unprotect(protection, ticket);
        var cardName = MembershipWalletCard.CleanName(context.CustomerName) ?? MembershipWalletCard.CleanName(name) ?? saved?.Name ?? MembershipWalletCard.GuestName;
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
            // اسم المفتاح في قائمة مفاتيح الهاتف: بلا اسم للزبون يُكتب اسم المحل.
            MembershipWalletCard.KnownName(cardName) ?? face.Title,
            face.Title)
        {
            // رمز التسجيل من شاشة الزبون يُنشئ بطاقة لذلك الزبون دائماً، و«بطاقة جديدة» طلبها الزبون صراحة.
            Known = another || context.Kind != "Counter" ? [] : passkeys.KnownCredentials(context.BusinessId),
        };
    }

    /// <summary>الزبون لمس البصمة: يُتحقق من الرد، تُنشأ البطاقة وتُسلَّم للبائع، ويُحفظ مفتاحها.</summary>
    public async Task<MembershipPasskeyOpened> PasskeyRegisterAsync(
        string token, string? state, string? name, string? phone, byte[]? clientDataJson, byte[]? attestationObject, string origin, CancellationToken cancellationToken,
        MembershipRememberedIdentity? oldAccount = null)
    {
        var known = MembershipPasskeyStates.Unprotect(protection, state, CreatePurpose);
        if (known?.Number is null || known.Token != token) throw new MembershipException("MEMBERSHIP_PASSKEY_EXPIRED");
        var registered = MembershipPasskey.VerifyRegistration(
                clientDataJson, attestationObject, Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(known.Challenge), origin)
            ?? throw new MembershipException("MEMBERSHIP_PASSKEY_INVALID");
        var context = await ContextAsync(token, cancellationToken);
        // «تحويل القدامى» (المالك، 19 ديسمبر 2026): هاتف يحمل حساب Google/Apple قديماً ومسح الرمز الجديد دون أن يُدخل
        // البائع رقمه: بطاقته الجديدة تُربط بزبون حسابه القديم نفسه (الآن إن كانت القاعدة عند الموقع، وإلا عند جهاز الفرع
        // أو عند أول مسح للبطاقة). إن أدخل البائع رقم زبون فالربط به من شاشة البيع كأي بطاقة جديدة.
        var convert = await ConvertOldAccountAsync(context, known.Number, name, phone, oldAccount, cancellationToken);
        // الختم فُحص عند طلب التحدي قبل دقائق (الحالة الموقّعة تثبت ذلك)، والزبون كان يلمس البصمة.
        var issued = await IssueAsync(token, name, phone, null, origin, cancellationToken, known.Number, stampChecked: true);
        var now = DateTime.UtcNow;
        passkeys.Save(registered, issued.Face, now, context?.BusinessId, context?.Tier, convert ? oldAccount!.Provider : null, convert ? oldAccount!.Subject : null);
        return Opened(issued.Face, now, issued, context?.BusinessId) with { IconVersion = await PublicIconVersionAsync(context?.BusinessId, cancellationToken) };
    }

    private async Task<bool> ConvertOldAccountAsync(MembershipWalletContext? context, string number, string? name, string? phone, MembershipRememberedIdentity? oldAccount, CancellationToken cancellationToken)
    {
        var convert = oldAccount is not null && context is { Kind: "Counter", CustomerName: null }
            && oldAccount.Provider != MembershipWalletCard.Provider && !passkeys.HasUpgrade(oldAccount.Provider, oldAccount.Subject);
        if (!convert) return false;
        var upgrade = new MembershipCardUpgrade(number, MembershipWalletCard.CleanName(name) ?? oldAccount!.Display, MembershipWalletCard.CleanPhone(phone), oldAccount!.Provider, oldAccount.Subject);
        if (await LinkUpgradeAsync(upgrade, cancellationToken) is null && context!.BusinessId is Guid business) upgrades.Queue(business, upgrade, DateTime.UtcNow);
        upgrades.MarkCard(oldAccount.Provider, oldAccount.Subject);
        return true;
    }

    /// <summary>
    /// «التفعيل بكلمة السر» (المالك، 19 ديسمبر 2026): هاتف بصمته معطلة أو متصفحه يرفضها. تُنشأ البطاقة وتُسلَّم للبائع
    /// كما في البصمة، وتُحفظ بكلمة سر يختارها الزبون ومعرّف يبقى في هاتفه. بعدها يفتحها بكلمة السر من الهاتف نفسه.
    /// </summary>
    public async Task<MembershipPasskeyOpened> PasswordRegisterAsync(
        string token, string? name, string? phone, string? ticket, string? password, string origin, CancellationToken cancellationToken,
        string? stamp = null, MembershipRememberedIdentity? oldAccount = null)
    {
        if (!MembershipPasskeyStore.PasswordAcceptable(password)) throw new MembershipException("MEMBERSHIP_PASSWORD_WEAK");
        var context = await ContextAsync(token, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        var saved = MembershipWalletTicket.Unprotect(protection, ticket);
        // كما في البصمة: بطاقة الهاتف المحفوظة تبقى برقمها ما لم تكن مفعّلة من قبل.
        var number = saved is not null && !passkeys.HasPasskey(saved.Number) ? saved.Number : MembershipWalletCard.NewNumber();
        // الإصدار يفحص الرمز وختمه والاسم قبل أي حفظ أو ربط.
        var issued = await IssueAsync(token, MembershipWalletCard.CleanName(name) ?? saved?.Name, phone, null, origin, cancellationToken, number, stamp);
        var convert = await ConvertOldAccountAsync(context, number, name, phone, oldAccount, cancellationToken);
        var now = DateTime.UtcNow;
        var id = passkeys.SavePassword(password!, issued.Face, now, context.BusinessId, context.Tier, convert ? oldAccount!.Provider : null, convert ? oldAccount!.Subject : null);
        return Opened(issued.Face, now, issued, context.BusinessId) with { IconVersion = await PublicIconVersionAsync(context.BusinessId, cancellationToken), PasswordId = id };
    }

    /// <summary>فتح بطاقة مفعّلة بكلمة سر: معرّفها من الهاتف وكلمة السر. مثل فتحها بالبصمة في كل ما بعد ذلك.</summary>
    public async Task<MembershipPasskeyOpened> PasswordOpenAsync(string? id, string? password, CancellationToken cancellationToken, string? counterToken = null, string? stamp = null)
    {
        var now = DateTime.UtcNow;
        var passkey = passkeys.CheckPassword(id, password, now, out var locked)
            ?? throw new MembershipException(locked ? "MEMBERSHIP_PASSWORD_LOCKED" : "MEMBERSHIP_PASSWORD_WRONG");
        return await OpenCardAsync(passkey, now, counterToken, stamp, cancellationToken) with { PasswordId = passkey.CredentialId };
    }

    /// <summary>تحدي فتح البطاقة من الأيقونة المثبتة: بلا رمز ولا اسم، الهاتف يختار مفتاحه بنفسه.</summary>
    public MembershipPasskeyChallenge PasskeyOpenOptions(string origin)
    {
        var encoded = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var state = MembershipPasskeyStates.Protect(protection, new MembershipPasskeyState(OpenPurpose, encoded, null, null), ChallengeLifetime);
        return new MembershipPasskeyChallenge(encoded, MembershipPasskey.RpId(origin), state, null, null, null);
    }

    /// <summary>
    /// فتح البطاقة ببصمة صاحبها. counterToken = رمز النقطة الذي مسحه من شاشة الزبون (19 ديسمبر 2026): تصل بطاقته
    /// شاشة البيع عند ذلك الكاشير تلقائياً، بلا مسح من الكاشير ولا OTP.
    /// </summary>
    public async Task<MembershipPasskeyOpened> PasskeyOpenAsync(string? state, string? credentialId, byte[]? clientDataJson, byte[]? authenticatorData, byte[]? signature, string origin, CancellationToken cancellationToken, string? counterToken = null, string? stamp = null)
    {
        var known = MembershipPasskeyStates.Unprotect(protection, state, OpenPurpose) ?? throw new MembershipException("MEMBERSHIP_PASSKEY_EXPIRED");
        var passkey = passkeys.Find(credentialId) ?? throw new MembershipException("MEMBERSHIP_PASSKEY_UNKNOWN");
        var count = MembershipPasskey.VerifyAssertion(
                clientDataJson, authenticatorData, signature, passkey.PublicKey, Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(known.Challenge), origin)
            ?? throw new MembershipException("MEMBERSHIP_PASSKEY_INVALID");
        var now = DateTime.UtcNow;
        passkeys.Used(passkey.CredentialId, count, now);
        return await OpenCardAsync(passkey, now, counterToken, stamp, cancellationToken);
    }

    /// <summary>بطاقة ثبت أن فاتحها صاحبها (بصمة أو كلمة سر): رمزها الجديد، وتسليمها لنقطة مسح رمزها إن وُجدت.</summary>
    private async Task<MembershipPasskeyOpened> OpenCardAsync(MembershipPasskeyStore.Passkey passkey, DateTime now, string? counterToken, string? stamp, CancellationToken cancellationToken)
    {
        var face = await CurrentFaceAsync(passkey, cancellationToken);
        MembershipWalletIssued? issued = null;
        if (!string.IsNullOrWhiteSpace(counterToken) && await ContextAsync(counterToken, cancellationToken) is { Kind: "Counter" or "Used" } context)
        {
            // بطاقة شركة أخرى لا تُسلَّم لهذه النقطة.
            var own = passkey.BusinessId is null || context.BusinessId is null || passkey.BusinessId == context.BusinessId;
            var display = MembershipWalletCard.Display(face.Number, face.Name, face.Phone);
            relay.SaveCard(new MembershipWalletCardInfo(face.Number, MembershipWalletCard.KnownName(face.Name), face.Phone), now);
            var delivered = own && StampOk(context, counterToken, stamp) && await DeliverToCounterAsync(counterToken, context, face.Number, display, cancellationToken, newCard: false);
            issued = new MembershipWalletIssued(face, MembershipWalletTicket.Protect(protection, face), null, false, delivered, context.Kind);
        }
        return Opened(face, now, issued, passkey.BusinessId) with { IconVersion = await PublicIconVersionAsync(passkey.BusinessId, cancellationToken) };
    }

    /// <summary>
    /// زر «مسح الرمز» داخل البطاقة المفتوحة (المالك، 19 ديسمبر 2026): صاحبها مسح رمز شاشة الزبون بكاميرا البطاقة،
    /// فتصل بطاقته ذلك الكاشير بجلسته التي فتحها ببصمته للتو، بلا بصمة ثانية.
    /// </summary>
    public async Task<bool?> PasskeyDeliverAsync(string? session, string? counterToken, string? stamp, CancellationToken cancellationToken)
    {
        var known = MembershipPasskeyStates.Unprotect(protection, session, SessionPurpose);
        if (known?.Number is null) return null;
        if (string.IsNullOrWhiteSpace(counterToken) || await ContextAsync(counterToken, cancellationToken) is not { Kind: "Counter" or "Used" } context) return false;
        Guid? business = Guid.TryParse(known.Token, out var parsed) ? parsed : null;
        if (business is not null && context.BusinessId is not null && business != context.BusinessId) return false;
        if (!StampOk(context, counterToken, stamp)) return false;
        var info = passkeys.CardInfo(known.Number);
        var display = MembershipWalletCard.Display(known.Number, info?.Name, info?.Phone);
        relay.SaveCard(info ?? new MembershipWalletCardInfo(known.Number, null, null), DateTime.UtcNow);
        return await DeliverToCounterAsync(counterToken, context, known.Number, display, cancellationToken, newCard: false);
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
        var now = DateTime.UtcNow;
        Guid? business = Guid.TryParse(known.Token, out var parsed) ? parsed : null;
        var code = passkeys.NewCode(known.Number, now, business);
        return (MembershipSignedCode.Create(known.Number, now, secrets.Signing(business, now)) ?? code.Code, code.Short, (int)MembershipLiveCode.Lifetime.TotalSeconds);
    }

    private MembershipPasskeyOpened Opened(MembershipWalletCardFace face, DateTime utcNow, MembershipWalletIssued? issued, Guid? businessId)
    {
        var code = passkeys.NewCode(face.Number, utcNow, businessId);
        return new MembershipPasskeyOpened(
            face,
            MembershipWalletTicket.Protect(protection, face),
            // الجلسة تحمل الشركة (في خانة Token) ليبقى للرمز المجدَّد رقمه القصير.
            MembershipPasskeyStates.Protect(protection, new MembershipPasskeyState(SessionPurpose, "", face.Number, businessId?.ToString("N")), SessionLifetime),
            // أجهزة الشركة محدَّثة: الرمز موقّع فيتحقق منه جهاز الفرع بلا شبكة. وإلا الرمز العادي عند الموقع.
            MembershipSignedCode.Create(face.Number, utcNow, secrets.Signing(businessId, utcNow)) ?? code.Code,
            code.Short,
            (int)MembershipLiveCode.Lifetime.TotalSeconds,
            issued)
        {
            BusinessId = businessId,
            OfflineKey = MembershipSignedCode.CardKey(secrets.GetOrCreate(businessId), face.Number) is { } key
                ? Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_')
                : null,
        };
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
        Func<string, Task<MembershipWalletCardInfo?>>? redeem = null, bool otp = false,
        Func<string, Task<(bool Reached, MembershipWalletCardInfo? Info)>>? burn = null)
    {
        var number = MembershipWalletCard.Normalize(scanned);
        MembershipWalletCardInfo? redeemed = null;
        if (!otp && number is null && MembershipSignedCode.Normalize(scanned) is string signed)
        {
            // الرمز الموقّع: يتحقق منه هذا الجهاز بمفتاح الشركة المحفوظ عنده، فيعمل والإنترنت مقطوع.
            var now = DateTime.UtcNow;
            var secret = secrets.Find(businessId);
            // 9947: رمز ولّده هاتف الزبون بلا إنترنت بمفتاح بطاقته، ووقته من ساعة الهاتف.
            var online = MembershipSignedCode.Read(signed, secret);
            var read = online ?? MembershipSignedCode.ReadOffline(signed, secret);
            if (read is not null)
            {
                // مع الموقع المهلة دقيقة بساعة الموقع. بلا شبكة (أو رمز من ساعة الهاتف) تُقبل 5 دقائق لفرق الساعات، والرمز لمسح واحد.
                var window = burn is null && online is not null ? MembershipLiveCode.Lifetime + TimeSpan.FromSeconds(15) : MembershipSignedCode.OfflineWindow;
                var age = now - read.Value.IssuedAtUtc;
                if (age > window || age < -window || !secrets.Use(signed, now)) return ("Expired", null, null);
                if (burn is not null)
                {
                    var answer = await burn(signed);
                    if (answer.Reached && answer.Info is null) return ("Expired", null, null);
                    redeemed = answer.Info;
                }
                number = read.Value.Number;
            }
            else if (secret is null && burn is not null)
            {
                // هذا الجهاز لم يستلم مفتاح الشركة بعد: الموقع يتحقق من الرمز.
                redeemed = (await burn(signed)).Info;
                number = MembershipWalletCard.Normalize(redeemed?.Number);
            }
            if (number is null) return ("Expired", null, null);
        }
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
        // بطاقة ترقية لعضو قديم: تُربط بزبون حسابه القديم عند أول مسح، بلا خطوة من البائع.
        if (info is { ViaProvider: not null, ViaSubject: not null }
            && await LinkUpgradeAsync(new MembershipCardUpgrade(number, info.Name, info.Phone, info.ViaProvider, info.ViaSubject), cancellationToken) is Guid upgraded)
        {
            return ("Verified", upgraded, null);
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

    // ---------------------------------------------------------------- ترقية أعضاء Google/Apple القدامى إلى البطاقة

    private const string UpgradePurpose = "upgrade";

    /// <summary>
    /// يربط بطاقة الترقية بزبون الحساب القديم (في قاعدة العضوية عند هذا الجهاز، ويُرحَّل كباقي الربط).
    /// يعيد الزبون، أو null إن لم يكن الحساب القديم مربوطاً هنا. لا يرمي.
    /// </summary>
    public async Task<Guid?> LinkUpgradeAsync(MembershipCardUpgrade upgrade, CancellationToken cancellationToken)
    {
        if (!MembershipWalletCard.IsNumber(upgrade.Number) || upgrade.ViaProvider == MembershipWalletCard.Provider) return null;
        try
        {
            await using var connection = await membership.OpenCentralAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            Guid? customer = null;
            Guid business = Guid.Empty;
            await using (var owner = new SqlCommand(
                """
                SELECT TOP (1) CustomerID, BusinessID FROM dbo.CustomerMembershipIdentities WITH (UPDLOCK, HOLDLOCK)
                WHERE Provider = @provider AND ProviderSubject = @subject AND Status = N'Active';
                """, connection, transaction))
            {
                owner.Parameters.AddWithValue("@provider", upgrade.ViaProvider);
                owner.Parameters.AddWithValue("@subject", upgrade.ViaSubject);
                await using var reader = await owner.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    customer = reader.GetGuid(0);
                    business = reader.GetGuid(1);
                }
            }
            if (customer is null) return null;
            await using (var existing = new SqlCommand(
                "SELECT TOP (1) CustomerID FROM dbo.CustomerMembershipIdentities WHERE Provider = @provider AND ProviderSubject = @subject AND Status = N'Active';",
                connection, transaction))
            {
                existing.Parameters.AddWithValue("@provider", MembershipWalletCard.Provider);
                existing.Parameters.AddWithValue("@subject", upgrade.Number);
                if (await existing.ExecuteScalarAsync(cancellationToken) is Guid linked) return linked;
            }
            var identityId = Guid.NewGuid();
            var display = MembershipWalletCard.Display(upgrade.Number, upgrade.Name, upgrade.Phone);
            await using (var insert = new SqlCommand(
                """
                INSERT INTO dbo.CustomerMembershipIdentities
                    (IdentityID, BusinessID, CustomerID, Provider, ProviderSubject, ProviderAccountDisplay, ProviderEmail, LinkedAt, LastAuthenticatedAt, Status, CreatedAt, UpdatedAt)
                VALUES
                    (@id, @business, @customer, @provider, @subject, @display, @display, SYSUTCDATETIME(), SYSUTCDATETIME(), N'Active', SYSUTCDATETIME(), SYSUTCDATETIME());
                """, connection, transaction))
            {
                insert.Parameters.AddWithValue("@id", identityId);
                insert.Parameters.AddWithValue("@business", business);
                insert.Parameters.AddWithValue("@customer", customer.Value);
                insert.Parameters.AddWithValue("@provider", MembershipWalletCard.Provider);
                insert.Parameters.AddWithValue("@subject", upgrade.Number);
                insert.Parameters.AddWithValue("@display", display);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            if (membership.RecordsBranchOperations)
            {
                await MembershipReplica.EnqueueAsync(connection, transaction, MembershipReplica.IdentityOperation, identityId, Guid.Empty, "ترقية عضوية إلى بطاقة بصمة", cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return customer;
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// جهاز الفرع: عضو تحقق للتو بحسابه القديم. يعيد ما يُنشر للموقع (اسمه وتصنيفه وهل له بطاقة)، أو null. لا يرمي.
    /// </summary>
    public async Task<MembershipMemberFace?> MemberFaceAsync(Guid businessId, Guid customerId, string? provider, string? subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(subject) || provider == MembershipWalletCard.Provider) return null;
        try
        {
            var hasCard = false;
            await using (var connection = await membership.OpenCentralAsync(cancellationToken))
            {
                await using var command = new SqlCommand(
                    """
                    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.CustomerMembershipIdentities
                                             WHERE CustomerID = @customer AND Provider = N'Wallet' AND Status = N'Active') THEN 1 ELSE 0 END
                    WHERE EXISTS (SELECT 1 FROM dbo.CustomerMembershipIdentities
                                  WHERE CustomerID = @customer AND Provider = @provider AND ProviderSubject = @subject AND Status = N'Active');
                    """, connection);
                command.Parameters.AddWithValue("@customer", customerId);
                command.Parameters.AddWithValue("@provider", provider);
                command.Parameters.AddWithValue("@subject", subject);
                if (await command.ExecuteScalarAsync(cancellationToken) is not int flag) return null;
                hasCard = flag == 1;
            }
            var face = await CustomerFaceAsync(businessId, customerId, cancellationToken);
            return face.Name is null ? null : new MembershipMemberFace(businessId, provider, subject, face.Name, face.Phone, face.Tier, hasCard);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>الموقع العام: هل يُعرض على هذا الحساب (المحفوظ على هاتفه) تفعيل البصمة؟ من ما نشره فرع، وإلا من قاعدة الموقع.</summary>
    public async Task<MembershipUpgradeOffer?> UpgradeOfferAsync(MembershipRememberedIdentity? identity, CancellationToken cancellationToken)
    {
        if (identity is null || identity.Provider == MembershipWalletCard.Provider) return null;
        var member = upgrades.Find(identity.Provider, identity.Subject, DateTime.UtcNow) ?? await DirectMemberAsync(identity, cancellationToken);
        if (member is null || member.HasCard || MembershipWalletCard.CleanName(member.Name) is not string name) return null;
        if (passkeys.HasUpgrade(identity.Provider, identity.Subject)) return null;
        var (shop, design) = await BusinessDesignAsync(member.BusinessId, cancellationToken);
        return new MembershipUpgradeOffer(member, MembershipWalletCardFace.From("", name, null, shop, design, member.Tier));
    }

    private async Task<(string? Shop, MembershipCardDesign? Design)> BusinessDesignAsync(Guid businessId, CancellationToken cancellationToken)
    {
        var relayed = relay.ReadDesign(businessId);
        if (relayed is not null) return (relayed.Value.ShopName, relayed.Value.Card);
        try
        {
            var view = await ReadDesignAsync(businessId, cancellationToken);
            return (view.ShopName.Length == 0 ? null : view.ShopName, view.Stored ? view.Design : null);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    /// <summary>المسار المباشر (الموقع يملك القاعدة): العضو من جدول الحسابات نفسه.</summary>
    private async Task<MembershipMemberFace?> DirectMemberAsync(MembershipRememberedIdentity identity, CancellationToken cancellationToken)
    {
        try
        {
            Guid customer;
            Guid business;
            await using (var connection = await membership.OpenCentralAsync(cancellationToken))
            {
                await using var command = new SqlCommand(
                    """
                    SELECT TOP (1) CustomerID, BusinessID FROM dbo.CustomerMembershipIdentities
                    WHERE Provider = @provider AND ProviderSubject = @subject AND Status = N'Active';
                    """, connection);
                command.Parameters.AddWithValue("@provider", identity.Provider);
                command.Parameters.AddWithValue("@subject", identity.Subject);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                customer = reader.GetGuid(0);
                business = reader.GetGuid(1);
            }
            return await MemberFaceAsync(business, customer, identity.Provider, identity.Subject, cancellationToken);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string UpgradeKey(MembershipRememberedIdentity identity) => identity.Provider + "|" + identity.Subject;

    public async Task<MembershipPasskeyChallenge> UpgradeCreateOptionsAsync(MembershipRememberedIdentity? identity, string origin, CancellationToken cancellationToken)
    {
        var offer = await UpgradeOfferAsync(identity, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_UPGRADE_UNAVAILABLE");
        var number = MembershipWalletCard.NewNumber();
        var encoded = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var state = MembershipPasskeyStates.Protect(protection, new MembershipPasskeyState(UpgradePurpose, encoded, number, UpgradeKey(identity!)), ChallengeLifetime);
        return new MembershipPasskeyChallenge(
            encoded,
            MembershipPasskey.RpId(origin),
            state,
            Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Text.Encoding.ASCII.GetBytes(number)),
            offer.Preview.Name,
            offer.Preview.Title);
    }

    /// <summary>العضو القديم لمس البصمة: تُنشأ بطاقته باسمه وتصنيفه وتُربط بزبونه عبر حسابه القديم، بلا تدخل البائع.</summary>
    public async Task<MembershipPasskeyOpened> UpgradeRegisterAsync(
        MembershipRememberedIdentity? identity, string? state, byte[]? clientDataJson, byte[]? attestationObject, string origin, CancellationToken cancellationToken)
    {
        var known = MembershipPasskeyStates.Unprotect(protection, state, UpgradePurpose);
        if (identity is null || known?.Number is null || known.Token != UpgradeKey(identity)) throw new MembershipException("MEMBERSHIP_PASSKEY_EXPIRED");
        var offer = await UpgradeOfferAsync(identity, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_UPGRADE_UNAVAILABLE");
        var registered = MembershipPasskey.VerifyRegistration(
                clientDataJson, attestationObject, Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(known.Challenge), origin)
            ?? throw new MembershipException("MEMBERSHIP_PASSKEY_INVALID");
        var member = offer.Member;
        var (shop, design) = await BusinessDesignAsync(member.BusinessId, cancellationToken);
        var face = MembershipWalletCardFace.From(known.Number, offer.Preview.Name, MembershipWalletCard.CleanPhone(member.Phone), shop, design, member.Tier);
        var now = DateTime.UtcNow;
        relay.SaveCard(new MembershipWalletCardInfo(face.Number, MembershipWalletCard.KnownName(face.Name), face.Phone), now);
        passkeys.Save(registered, face, now, member.BusinessId, member.Tier, identity.Provider, identity.Subject);
        upgrades.MarkCard(identity.Provider, identity.Subject);
        var upgrade = new MembershipCardUpgrade(face.Number, face.Name, face.Phone, identity.Provider, identity.Subject);
        // الموقع يملك القاعدة: الربط الآن. وإلا يستلمه أول جهاز فرع يسأل، أو يُربط عند أول مسح للبطاقة.
        if (await LinkUpgradeAsync(upgrade, cancellationToken) is null) upgrades.Queue(member.BusinessId, upgrade, now);
        return Opened(face, now, null, member.BusinessId) with { IconVersion = await PublicIconVersionAsync(member.BusinessId, cancellationToken) };
    }
}
