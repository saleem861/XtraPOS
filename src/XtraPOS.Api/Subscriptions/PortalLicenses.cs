using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Data;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Subscriptions;

public sealed record SubscriptionView(
    Guid SubscriptionId, string CompanyName, string Kind, string Status, DateOnly? ExpiresAt, int? DaysLeft,
    int MaxBranches, int MaxDevices, int UsedBranches, int UsedDevices, Guid? PlanId, string? PlanNameAr, string? PlanNameEn, bool Activated);

public sealed record ActivationCode(string Code, DateTime ExpiresAt);

/// <summary>قاعدة مركز خاصة لكل مشترك مركزي، بحساب SQL خاص بها وحدها.</summary>
public sealed partial class CentralHosting(IOptions<SubscriptionOptions> options, CentralDatabaseService centrals)
{
    public static string DatabaseFor(Guid orderId) => CentralDatabase.CustomerNamePrefix + orderId.ToString("N")[..12].ToUpperInvariant();

    public static string NewPassword() => "Vp1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    [GeneratedRegex("^Vp1![0-9A-F]{48}$")]
    private static partial Regex SafePassword();

    /// <summary>
    /// آمن للإعادة. الحساب المولّد يصل إلى قاعدته فقط. حساب الموقع يكفيه dbcreator وALTER ANY LOGIN؛
    /// نقل الملكية وإخفاء أسماء القواعد الأخرى يحتاجان sysadmin، فيُطبقان إن كان كذلك فقط (الأسماء بلا اسم شركة).
    /// </summary>
    public async Task EnsureAsync(string database, string password, CancellationToken cancellationToken)
    {
        var hosting = options.Value.CentralHosting;
        if (!hosting.IsConfigured) throw new InvalidOperationException("Subscriptions:CentralHosting is not configured.");
        // الاسمان يدخلان نص الأمر (لا تُقبل معاملات في CREATE LOGIN)، فلا يُقبل إلا الشكل المولّد هنا.
        if (!CentralDatabase.IsCustomerName(database) || !SafePassword().IsMatch(password)) throw new InvalidOperationException("Unexpected central name.");
        var admin = new SqlEndpointSettings(DatabaseRole.Central, SqlEndpointSettings.Remote, hosting.Server!, null, hosting.Port, database,
            SqlEndpointSettings.SqlLogin, hosting.User, hosting.Password, true, true);
        await centrals.CreateIfMissingAsync(admin, cancellationToken);
        await using var master = new SqlConnection(admin.BuildConnectionString("master"));
        await master.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(master, null,
            $"""
            IF SUSER_ID(N'{database}') IS NULL
                CREATE LOGIN [{database}] WITH PASSWORD = N'{password}', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [{database}];
            ELSE
                ALTER LOGIN [{database}] WITH PASSWORD = N'{password}';
            IF IS_SRVROLEMEMBER(N'sysadmin') = 1
            BEGIN
                DENY VIEW ANY DATABASE TO [{database}];
                IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE name = N'{database}' AND owner_sid = SUSER_SID(N'{database}'))
                    ALTER AUTHORIZATION ON DATABASE::[{database}] TO [{database}];
            END;
            """,
            cancellationToken);
        await using var customer = new SqlConnection(admin.BuildConnectionString(database));
        await customer.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(customer, null,
            $"""
            IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND owner_sid = SUSER_SID(N'{database}'))
            BEGIN
                IF USER_ID(N'{database}') IS NULL CREATE USER [{database}] FOR LOGIN [{database}];
                ALTER ROLE db_owner ADD MEMBER [{database}];
            END;
            """,
            cancellationToken);
    }
}

/// <summary>إصدار الترخيص وتجديده بعد الدفع، وما يراه العميل من اشتراكاته. الترخيص هو نفسه في نظام التراخيص الحالي.</summary>
public sealed class PortalLicenseService(
    PlatformDatabase platform,
    CentralHosting hosting,
    IOptions<SubscriptionOptions> options,
    IDataProtectionProvider protection)
{
    public const int CodeDays = 7;
    public const int ClaimDays = 7;

    private readonly IDataProtector codes = protection.CreateProtector("VellPOS.Portal.ActivationCode.v1");
    private readonly IDataProtector centralPasswords = protection.CreateProtector(VendorService.CentralPasswordPurpose);

    private sealed record PaidOrder(Guid AccountId, string Type, string Status, Guid? SubscriptionId, Guid PlanId, string Company, string Kind, int Branches, int Devices, int Months, long Number, long Amount, string Currency, string? CentralDatabase, string? CentralPassword);

    private static Task<PaidOrder?> OrderAsync(SqlConnection connection, SqlTransaction? transaction, Guid orderId, CancellationToken cancellationToken) =>
        PortalSql.FirstAsync(connection, transaction,
            """
            SELECT AccountID, OrderType, Status, SubscriptionID, PlanID, CompanyName, Kind, Branches, Devices, Months, OrderNumber, AmountMinor, Currency, CentralDatabase, CentralPasswordProtected
            FROM dbo.SubscriptionOrders WHERE OrderID = @id;
            """,
            row => new PaidOrder(row.GetGuid(0), row.GetString(1), row.GetString(2), row.Id(3), row.GetGuid(4), row.GetString(5), row.GetString(6), row.GetInt32(7), row.GetInt32(8), row.GetInt32(9), row.GetInt64(10), row.GetInt64(11), row.GetString(12), row.Text(13), row.Text(14)),
            cancellationToken, ("id", orderId));

    /// <summary>
    /// ينفذ طلباً مدفوعاً مرة واحدة مهما تكرر الاستدعاء: القفل وحالة الطلب والترخيص والسجل في معاملة واحدة.
    /// أي فشل يُحفظ في الطلب وتُعاد المهمة تلقائياً، والعميل لا يُطلب منه الدفع ثانية.
    /// </summary>
    public async Task FulfillAsync(Guid orderId, CancellationToken cancellationToken)
    {
        try
        {
            await FulfillOnceAsync(orderId, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            await using var connection = await platform.OpenAsync(cancellationToken);
            await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.SubscriptionOrders SET FulfillmentError = @error WHERE OrderID = @id AND Status = N'Paid';",
                cancellationToken, ("error", PortalSql.Clip($"{exception.GetType().Name}: {exception.Message}", 500)), ("id", orderId));
            throw;
        }
    }

    private async Task FulfillOnceAsync(Guid orderId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var order = await OrderAsync(connection, null, orderId, cancellationToken);
        if (order is not { Status: "Paid" }) return;
        var central = order.Type == PricingRules.New && order.Kind == PlatformRules.KindCentral;
        string? centralPassword = null;
        if (central)
        {
            // اسم القاعدة وكلمة مرورها يُحفظان قبل الإنشاء، فالإعادة بعد انقطاع تكمل القاعدة نفسها.
            await PortalSql.ExecuteAsync(connection, null,
                "UPDATE dbo.SubscriptionOrders SET CentralDatabase = @database, CentralUser = @database, CentralPasswordProtected = @password WHERE OrderID = @id AND CentralDatabase IS NULL;",
                cancellationToken, ("database", CentralHosting.DatabaseFor(orderId)), ("password", centralPasswords.Protect(CentralHosting.NewPassword())), ("id", orderId));
            order = (await OrderAsync(connection, null, orderId, cancellationToken))!;
            centralPassword = centralPasswords.Unprotect(order.CentralPassword!);
            await hosting.EnsureAsync(order.CentralDatabase!, centralPassword, cancellationToken);
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await PortalSql.LockAsync(connection, transaction, $"portal-order:{orderId}", cancellationToken);
        order = (await OrderAsync(connection, transaction, orderId, cancellationToken))!;
        if (order.Status != "Paid") return;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Guid licenseId, subscriptionId;
        DateOnly? expires;
        if (order.Type == PricingRules.New)
        {
            licenseId = Guid.NewGuid();
            subscriptionId = Guid.NewGuid();
            expires = PricingRules.Extend(null, order.Months, today);
            var code = PlatformRules.NewLicenseCode();
            var server = options.Value.CentralHosting;
            await VendorService.InsertLicenseAsync(connection, transaction, licenseId, code, DateTime.UtcNow.AddDays(CodeDays),
                new NewLicenseInput(order.Company, order.Kind, order.Branches, order.Devices, expires, $"طلب {order.Number} من بوابة الاشتراك",
                    server.Server, server.Port, order.CentralDatabase, order.CentralDatabase, null),
                central ? order.CentralPassword : null, Guid.Empty, cancellationToken);
            await PortalSql.ExecuteAsync(connection, transaction,
                "INSERT INTO dbo.Subscriptions (SubscriptionID, AccountID, LicenseID, PlanID, CodeProtected) VALUES (@id, @account, @license, @plan, @code);",
                cancellationToken, ("id", subscriptionId), ("account", order.AccountId), ("license", licenseId), ("plan", order.PlanId), ("code", codes.Protect(code)));
        }
        else
        {
            subscriptionId = order.SubscriptionId!.Value;
            var license = await PortalSql.FirstAsync(connection, transaction,
                """
                SELECT license.LicenseID, license.ExpiresAt, license.MaxBranches, license.MaxDevices
                FROM dbo.Licenses AS license WITH (UPDLOCK, HOLDLOCK) JOIN dbo.Subscriptions AS item ON item.LicenseID = license.LicenseID WHERE item.SubscriptionID = @id;
                """,
                row => new { Id = row.GetGuid(0), Expires = row.Day(1), Branches = row.GetInt32(2), Devices = row.GetInt32(3) }, cancellationToken, ("id", subscriptionId))
                ?? throw new InvalidOperationException("The subscription of a paid order is missing.");
            licenseId = license.Id;
            var renewal = order.Type == PricingRules.Renewal;
            // بلا تاريخ انتهاء (جعله المالك دائماً بعد الطلب): لا يُقصَّر بالتجديد.
            expires = !renewal ? license.Expires : license.Expires is null ? null : PricingRules.Extend(license.Expires, order.Months, today);
            var branches = renewal ? order.Branches : Math.Max(license.Branches, order.Branches);
            var devices = renewal ? order.Devices : Math.Max(license.Devices, order.Devices);
            await PortalSql.ExecuteAsync(connection, transaction,
                """
                UPDATE dbo.Licenses SET ExpiresAt = @expires, MaxBranches = @branches, MaxDevices = @devices, UpdatedAt = SYSUTCDATETIME() WHERE LicenseID = @id;
                UPDATE dbo.Subscriptions SET PlanID = @plan WHERE SubscriptionID = @subscription;
                """,
                cancellationToken, ("expires", expires), ("branches", branches), ("devices", devices), ("id", licenseId), ("plan", order.PlanId), ("subscription", subscriptionId));
        }

        await PortalSql.ExecuteAsync(connection, transaction,
            """
            UPDATE dbo.SubscriptionOrders SET Status = N'Fulfilled', FulfilledAt = SYSUTCDATETIME(), FulfillmentError = NULL, SubscriptionID = @subscription WHERE OrderID = @id;
            INSERT INTO dbo.LicenseEvents (LicenseID, EventType, Detail) VALUES (@license, @event, @detail);
            """,
            cancellationToken, ("subscription", subscriptionId), ("id", orderId), ("license", licenseId),
            ("event", "Portal" + order.Type), ("detail", PortalSql.Clip($"{order.Company} — طلب {order.Number}، {order.Branches} فروع، {order.Devices} أجهزة، حتى {expires?.ToString("yyyy-MM-dd") ?? "بلا انتهاء"}", 500)));
        await AdminLog.LedgerAsync(connection, transaction, "OrderFulfilled", orderId, null, order.Amount, order.Currency, "system", $"{order.Type} {licenseId}", cancellationToken);
        await PortalNotifier.AddAsync(connection, transaction, order.AccountId, $"fulfilled:{orderId}",
            order.Type switch { PricingRules.New => PortalNotifier.Subscribed, PricingRules.Renewal => PortalNotifier.Renewed, _ => PortalNotifier.Upgraded }, order.Company, expires, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- ما يراه العميل

    public async Task<IReadOnlyList<SubscriptionView>> ListAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null,
            $"""
            SELECT item.SubscriptionID, license.CompanyName, license.Kind, license.ActivatedAt, license.SuspendedAt, license.ExpiresAt, license.MaxBranches, license.MaxDevices,
                   (SELECT COUNT(*) FROM dbo.CompanyBranches WHERE CompanyID = company.CompanyID),
                   (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = company.CompanyID AND {LicenseSlots.CountedSql}),
                   item.PlanID, plans.NameAr, plans.NameEn
            FROM dbo.Subscriptions AS item
            JOIN dbo.Licenses AS license ON license.LicenseID = item.LicenseID
            LEFT JOIN dbo.Companies AS company ON company.LicenseID = license.LicenseID
            LEFT JOIN dbo.SubscriptionPlans AS plans ON plans.PlanID = item.PlanID
            WHERE item.AccountID = @account ORDER BY item.CreatedAt DESC;
            """,
            row =>
            {
                var expires = row.Day(5);
                return new SubscriptionView(row.GetGuid(0), row.GetString(1), row.GetString(2), PlatformRules.StatusOf(row.TimeOrNull(3), row.TimeOrNull(4), expires, today), expires,
                    expires is DateOnly day ? day.DayNumber - today.DayNumber : null, row.GetInt32(6), row.GetInt32(7), row.GetInt32(8), row.GetInt32(9), row.Id(10), row.Text(11), row.Text(12), !row.IsDBNull(3));
            },
            cancellationToken, ("account", accountId));
    }

    /// <summary>ترخيص هذا الاشتراك إن كان للحساب نفسه، وإلا 404. كل عملية على اشتراك تمر من هنا.</summary>
    public async Task<Guid> OwnedLicenseAsync(Guid accountId, Guid subscriptionId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.ScalarAsync<Guid?>(connection, null, "SELECT LicenseID FROM dbo.Subscriptions WHERE SubscriptionID = @id AND AccountID = @account;", cancellationToken, ("id", subscriptionId), ("account", accountId))
            ?? throw new PortalException("NOT_FOUND", StatusCodes.Status404NotFound);
    }

    /// <summary>رمز التفعيل لمرة واحدة. ينتهي بعد 7 أيام ويصدر بدله من هنا، فيبطل السابق.</summary>
    public async Task<ActivationCode> ActivationCodeAsync(Guid accountId, Guid subscriptionId, CancellationToken cancellationToken)
    {
        var licenseId = await OwnedLicenseAsync(accountId, subscriptionId, cancellationToken);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var state = (await PortalSql.FirstAsync(connection, transaction,
            """
            SELECT license.ActivatedAt, license.SuspendedAt, license.ExpiresAt, license.CodeExpiresAt, item.CodeProtected
            FROM dbo.Licenses AS license WITH (UPDLOCK, HOLDLOCK) JOIN dbo.Subscriptions AS item ON item.LicenseID = license.LicenseID WHERE license.LicenseID = @id;
            """,
            row => new { Activated = !row.IsDBNull(0), Suspended = !row.IsDBNull(1), Expires = row.Day(2), CodeExpires = row.TimeOrNull(3), Code = row.Text(4) }, cancellationToken, ("id", licenseId)))!;
        if (state.Activated)
        {
            await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.Subscriptions SET CodeProtected = NULL WHERE SubscriptionID = @id;", cancellationToken, ("id", subscriptionId));
            await transaction.CommitAsync(cancellationToken);
            throw new PortalException("ALREADY_ACTIVATED", StatusCodes.Status409Conflict);
        }

        if (state.Suspended) throw new PortalException("LICENSE_SUSPENDED", StatusCodes.Status409Conflict);
        if (state.Expires is DateOnly expires && expires < DateOnly.FromDateTime(DateTime.UtcNow)) throw new PortalException("LICENSE_EXPIRED", StatusCodes.Status409Conflict);
        if (state.Code is not null && state.CodeExpires > DateTime.UtcNow.AddHours(1))
        {
            return new ActivationCode(codes.Unprotect(state.Code), state.CodeExpires.Value);
        }

        var code = PlatformRules.NewLicenseCode();
        var until = DateTime.UtcNow.AddDays(CodeDays);
        await PortalSql.ExecuteAsync(connection, transaction,
            """
            UPDATE dbo.Licenses SET CodeHash = @hash, CodeHint = @hint, CodeExpiresAt = @until, UpdatedAt = SYSUTCDATETIME() WHERE LicenseID = @license;
            UPDATE dbo.Subscriptions SET CodeProtected = @code WHERE SubscriptionID = @id;
            """,
            cancellationToken, ("hash", PlatformRules.HashCode(code)), ("hint", PlatformRules.Hint(code)), ("until", until), ("license", licenseId), ("code", codes.Protect(code)), ("id", subscriptionId));
        await transaction.CommitAsync(cancellationToken);
        return new ActivationCode(code, until);
    }

    /// <summary>إيقاف جهاز (ضاع أو لم يعد يعمل) يحرر مكانه؛ واستئنافه يحتاج مكاناً متاحاً. لا تُحذف بيانات.</summary>
    public async Task SetDeviceActiveAsync(Guid accountId, Guid subscriptionId, Guid deviceId, bool active, string? address, CancellationToken cancellationToken)
    {
        var licenseId = await OwnedLicenseAsync(accountId, subscriptionId, cancellationToken);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var company = await PortalSql.FirstAsync(connection, transaction,
            $"""
            SELECT company.CompanyID, license.MaxDevices, (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = company.CompanyID AND {LicenseSlots.CountedSql}), device.SlotState, device.Name, device.IsActive
            FROM dbo.Licenses AS license WITH (UPDLOCK, HOLDLOCK)
            JOIN dbo.Companies AS company ON company.LicenseID = license.LicenseID
            JOIN dbo.CompanyDevices AS device ON device.CompanyID = company.CompanyID
            WHERE license.LicenseID = @license AND device.DeviceID = @device;
            """,
            row => new { Id = row.GetGuid(0), Max = row.GetInt32(1), Used = row.GetInt32(2), Slot = row.GetString(3), Name = row.GetString(4), Active = row.GetBoolean(5) },
            cancellationToken, ("license", licenseId), ("device", deviceId)) ?? throw new PortalException("NOT_FOUND", StatusCodes.Status404NotFound);
        if (company.Active == active) return;
        if (active && company.Slot == LicenseSlots.Used && company.Used >= company.Max) throw new PortalException("DEVICE_LIMIT", StatusCodes.Status409Conflict);
        await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.CompanyDevices SET IsActive = @active WHERE DeviceID = @device;", cancellationToken, ("active", active), ("device", deviceId));
        await transaction.CommitAsync(cancellationToken);
        await VendorService.LogAsync(connection, licenseId, company.Id, active ? "PortalDeviceResumed" : "PortalDeviceStopped", company.Name, address, cancellationToken);
    }

    // ---------------------------------------------------------------- ربط ترخيص قائم ونقل الملكية

    /// <summary>رابط لمرة واحدة. رابط جديد يبطل ما سبقه للترخيص نفسه.</summary>
    public async Task<(string Token, DateTime ExpiresAt)> IssueClaimAsync(Guid licenseId, string issuedBy, Guid? fromAccount, CancellationToken cancellationToken)
    {
        var token = PortalTokens.New();
        var until = DateTime.UtcNow.AddDays(ClaimDays);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        if (await PortalSql.ScalarAsync<int>(connection, transaction, "SELECT COUNT(*) FROM dbo.Licenses WHERE LicenseID = @id;", cancellationToken, ("id", licenseId)) == 0)
        {
            throw new PlatformException("الترخيص غير موجود.", StatusCodes.Status404NotFound);
        }

        await PortalSql.ExecuteAsync(connection, transaction,
            """
            UPDATE dbo.LicenseClaims SET ExpiresAt = SYSUTCDATETIME() WHERE LicenseID = @license AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME();
            INSERT INTO dbo.LicenseClaims (TokenHash, LicenseID, IssuedBy, FromAccountID, ExpiresAt) VALUES (@hash, @license, @by, @from, @until);
            """,
            cancellationToken, ("license", licenseId), ("hash", PortalTokens.Hash(token)), ("by", PortalSql.Clip(issuedBy, 120)), ("from", fromAccount), ("until", until));
        await transaction.CommitAsync(cancellationToken);
        return (token, until);
    }

    public async Task<string> ClaimAsync(Guid accountId, string? token, string? address, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) throw new PortalException("LINK_INVALID");
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var claim = await PortalSql.FirstAsync(connection, transaction,
            """
            UPDATE dbo.LicenseClaims SET UsedAt = SYSUTCDATETIME(), UsedByAccountID = @account
            OUTPUT inserted.LicenseID, inserted.FromAccountID, inserted.IssuedBy
            WHERE TokenHash = @hash AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME();
            """,
            row => new { License = row.GetGuid(0), From = row.Id(1), By = row.GetString(2) }, cancellationToken, ("account", accountId), ("hash", PortalTokens.Hash(token.Trim())))
            ?? throw new PortalException("LINK_INVALID");
        var owner = await PortalSql.ScalarAsync<Guid?>(connection, transaction, "SELECT AccountID FROM dbo.Subscriptions WITH (UPDLOCK, HOLDLOCK) WHERE LicenseID = @license;", cancellationToken, ("license", claim.License));
        // رابط من العميل صالح ما دام الترخيص له. ورابط المالك يستعيد الملكية (حالة دعم موثقة بسببها).
        if (claim.From is Guid from && owner != from) throw new PortalException("LINK_INVALID");
        await PortalSql.ExecuteAsync(connection, transaction,
            owner is null
                ? "INSERT INTO dbo.Subscriptions (SubscriptionID, AccountID, LicenseID) VALUES (NEWID(), @account, @license);"
                : "UPDATE dbo.Subscriptions SET AccountID = @account WHERE LicenseID = @license;",
            cancellationToken, ("account", accountId), ("license", claim.License));
        var name = (await PortalSql.ScalarAsync<string>(connection, transaction, "SELECT CompanyName FROM dbo.Licenses WHERE LicenseID = @license;", cancellationToken, ("license", claim.License)))!;
        await AdminLog.WriteAsync(connection, transaction, new Actor("customer:" + accountId, address), "LicenseClaimed", claim.License.ToString(), "link by " + claim.By, new { AccountId = owner }, new { AccountId = accountId }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return name;
    }
}
