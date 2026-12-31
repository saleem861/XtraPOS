using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Cloud;

public sealed record CloudOrderView(Guid OrderId, int Number, string Kind, int Points, int Devices, decimal Amount);

/// <summary>خدمة مدفوعة فُعّلت على الثقة (المالك 30 ديسمبر 2026): المحل يعمل، ومعه 24 ساعة للتحويل، وصاحب الموقع لم يفحص الحوالة بعد.</summary>
public sealed record CloudClaimView(Guid OrderId, int Number, string Kind, decimal Amount, DateTime ClaimedAt);

/// <param name="Trusted">يُفعَّل الطلب فوراً قبل وصول المبلغ. false: حوالة سابقة لهذا الرقم لم تصل، أو حوالة ما زالت تُفحص.</param>
/// <param name="State">Creating، Trial، Active، Expired، Suspended.</param>
public sealed record CloudAccountView(
    string ShopName,
    string State,
    DateOnly? Until,
    int? DaysLeft,
    bool Cancelled,
    int Points,
    int Devices,
    int UsedDevices,
    CloudOrderView? Order,
    CloudClaimView? Claim,
    bool Trusted);

public sealed record CloudAccount(
    Guid AccountId,
    string Phone,
    string PhoneE164,
    string Status,
    string CentralDatabase,
    Guid OwnerUserId,
    Guid? CompanyId,
    bool InsideWindow,
    bool Paid,
    CloudAccountView View);

public sealed record CloudVendorRow(Guid AccountId, string Phone, DateTime CreatedAt, int UsedPoints, DateTime? LastSeenAt, DateOnly? StartsOn, bool Paid, CloudAccountView Shop);

/// <summary>ما يكتبه صاحب الموقع بيده لمحل. StartsOn للعرض فقط؛ المحل يعمل حتى نهاية يوم Until.</summary>
public sealed record CloudShopEdit(string? ShopName, bool Paid, DateOnly? StartsOn, DateOnly? Until, int Points, int Devices);

/// <summary>محل أو شركة سُجّل فيها هذا الرقم. Account فارغ: شركة قديمة ليست محلاً سحابياً، ومعرّفها ShopId هو CompanyID.</summary>
/// <param name="Owner">صاحب الشركة القديمة: رسالته تكفي بلا كلمة مرور، كصاحب المحل السحابي.</param>
/// <param name="PointNumber">نقطة هاتف صاحب الشركة القديمة: يعود إليها وحده.</param>
public sealed record CloudWorkplace(Guid ShopId, Guid CompanyId, string ShopName, Guid UserId, bool Owner, CloudAccount? Account, int? PointNumber = null);

/// <summary>
/// حسابات المحلات السحابية: الإنشاء (قاعدة خاصة وترخيص تجربة)، وطلبات الاشتراك، وتأكيد وصول المبلغ، والإلغاء.
/// كل خطوة آمنة للإعادة: انقطاع في منتصف الإنشاء يكمله الضغط مرة أخرى على القاعدة نفسها.
/// </summary>
public sealed class CloudService(
    PlatformDatabase platform,
    CloudHosting hosting,
    VendorService vendors,
    LicenseService licenses,
    PasswordService passwords,
    IDataProtectionProvider protection,
    CloudSender sender,
    CompanyCentralResolver companies,
    ILogger<CloudService> logger)
{
    public const string Unavailable = "التسجيل غير متاح الآن. حاول بعد قليل.";
    private const string TransferKey = "TransferText";

    /// <summary>سقف محلات جديدة في اليوم: لا يملأ أحد خادم قواعد البيانات بمحلات وهمية.</summary>
    public const int MaxNewPerDay = 30;

    /// <summary>محلات لم تُدفع بعد على رقم واحد. من عنده أكثر يشترك بواحد منها أولاً.</summary>
    public const int MaxUnpaidPerPhone = 3;

    private static readonly SemaphoreSlim CreateGate = new(1, 1);
    private IDataProtector CentralPasswords => protection.CreateProtector(VendorService.CentralPasswordPurpose);
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    // ------------------------------------------------------------------
    // القراءة
    // ------------------------------------------------------------------

    private const string AccountSql =
        $"""
        SELECT account.AccountID, account.Phone, account.PhoneE164, account.Status, account.CentralDatabase, account.OwnerUserID, account.CompanyID,
               account.ShopName, account.CancelledAt, account.LastInboundAt, account.CreatedAt,
               license.ExpiresAt, license.SuspendedAt, license.MaxBranches, license.MaxDevices,
               (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = account.CompanyID AND {LicenseSlots.CountedSql}),
               CASE WHEN account.PlanKind = N'Paid' THEN 1
                    WHEN account.PlanKind IS NULL AND EXISTS (SELECT 1 FROM dbo.CloudOrders AS paid WHERE paid.AccountID = account.AccountID AND paid.Status = N'Paid') THEN 1
                    ELSE 0 END,
               waiting.OrderID, waiting.OrderNumber, waiting.Points, waiting.Devices, waiting.Amount,
               (SELECT COUNT(DISTINCT BranchID) FROM dbo.CompanyDevices WHERE CompanyID = account.CompanyID AND {LicenseSlots.CountedSql}),
               (SELECT MAX(LastSeenAt) FROM dbo.CompanyDevices WHERE CompanyID = account.CompanyID),
               waiting.Kind, account.StartsOn,
               claimed.OrderID, claimed.OrderNumber, claimed.Kind, claimed.Amount, claimed.ClaimedAt,
               CASE WHEN EXISTS (SELECT 1 FROM dbo.CloudOrders AS refused JOIN dbo.CloudAccounts AS same ON same.AccountID = refused.AccountID
                                 WHERE same.Phone = account.Phone AND refused.Status = N'Rejected') THEN 1 ELSE 0 END
        FROM dbo.CloudAccounts AS account
        LEFT JOIN dbo.Licenses AS license ON license.LicenseID = account.LicenseID
        LEFT JOIN dbo.CloudOrders AS waiting ON waiting.AccountID = account.AccountID AND waiting.Status = N'Waiting'
        LEFT JOIN dbo.CloudOrders AS claimed ON claimed.AccountID = account.AccountID AND claimed.Status = N'Claimed'
        """;

    /// <summary>كل محلات صاحب الرقم، الأقدم أولاً. ترتيبها هو رقم المحل في أوامر واتساب.</summary>
    public async Task<IReadOnlyList<CloudAccount>> ShopsOfAsync(string phone, CancellationToken cancellationToken) =>
        (await ReadAsync($"{AccountSql} WHERE account.Phone = @key ORDER BY account.CreatedAt, account.AccountID;", cancellationToken, ("@key", phone))).Select(row => row.Account).ToList();

    public async Task<CloudAccount> ByIdAsync(Guid accountId, CancellationToken cancellationToken) =>
        await OneAsync("account.AccountID = @key", accountId, cancellationToken) ?? throw new PlatformException("المحل غير موجود.", StatusCodes.Status404NotFound);

    public Task<CloudAccount?> ByDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
        OneAsync("account.CompanyID = (SELECT CompanyID FROM dbo.CompanyDevices WHERE DeviceID = @key AND IsActive = 1)", deviceId, cancellationToken);

    private async Task<CloudAccount?> OneAsync(string where, object key, CancellationToken cancellationToken) =>
        (await ReadAsync($"{AccountSql} WHERE {where};", cancellationToken, ("@key", key))).Select(row => row.Account).FirstOrDefault();

    public async Task<IReadOnlyList<CloudVendorRow>> AllAsync(CancellationToken cancellationToken) =>
        (await ReadAsync($"{AccountSql} ORDER BY CASE WHEN claimed.OrderID IS NOT NULL THEN 0 WHEN waiting.OrderID IS NOT NULL THEN 1 ELSE 2 END, account.CreatedAt DESC;", cancellationToken))
        .Select(row => new CloudVendorRow(row.Account.AccountId, row.Account.Phone, row.CreatedAt, row.UsedPoints, row.LastSeenAt, row.StartsOn, row.Account.Paid, row.Account.View)).ToList();

    private async Task<List<(CloudAccount Account, DateTime CreatedAt, int UsedPoints, DateTime? LastSeenAt, DateOnly? StartsOn)>> ReadAsync(string sql, CancellationToken cancellationToken, params (string Name, object Value)[] values)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = Command(connection, null, sql, values);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<(CloudAccount, DateTime, int, DateTime?, DateOnly?)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            DateOnly? until = reader.IsDBNull(11) ? null : DateOnly.FromDateTime(reader.GetDateTime(11));
            var paid = reader.GetInt32(16) == 1;
            var ready = reader.GetString(3) == "Ready";
            var state = !ready ? "Creating" : !reader.IsDBNull(12) ? "Suspended" : until < Today ? "Expired" : paid ? "Active" : "Trial";
            var view = new CloudAccountView(
                reader.GetString(7), state, until,
                until is DateOnly end ? Math.Max(0, end.DayNumber - Today.DayNumber) : null,
                !reader.IsDBNull(8),
                reader.IsDBNull(13) ? 1 : reader.GetInt32(13),
                reader.IsDBNull(14) ? 1 : reader.GetInt32(14),
                reader.GetInt32(15),
                reader.IsDBNull(17) ? null : new CloudOrderView(reader.GetGuid(17), reader.GetInt32(18), reader.GetString(24), reader.GetInt32(19), reader.GetInt32(20), reader.GetDecimal(21)),
                reader.IsDBNull(26) ? null : new CloudClaimView(reader.GetGuid(26), reader.GetInt32(27), reader.GetString(28), reader.GetDecimal(29),
                    DateTime.SpecifyKind(reader.GetDateTime(30), DateTimeKind.Utc)),
                reader.IsDBNull(26) && reader.GetInt32(31) == 0);
            found.Add((
                new CloudAccount(
                    reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetGuid(5),
                    reader.IsDBNull(6) ? null : reader.GetGuid(6),
                    !reader.IsDBNull(9) && reader.GetDateTime(9) > DateTime.UtcNow.AddHours(-23.5),
                    paid, view),
                DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc),
                reader.GetInt32(22),
                reader.IsDBNull(23) ? null : DateTime.SpecifyKind(reader.GetDateTime(23), DateTimeKind.Utc),
                reader.IsDBNull(25) ? null : DateOnly.FromDateTime(reader.GetDateTime(25))));
        }

        return found;
    }

    /// <summary>هل هذا الموظف هو صاحب المحل السحابي نفسه برقمه؟ لا كلمة مرور له، فرسالته تكفي.</summary>
    public async Task<bool> IsOwnerAsync(string phone, Guid userId, Guid companyId, CancellationToken cancellationToken) =>
        (await ShopsOfAsync(phone, cancellationToken)).Any(account => account.OwnerUserId == userId && account.CompanyId == companyId)
        || (await OwnedCompaniesAsync(phone, cancellationToken)).ContainsKey(companyId);

    private async Task<Dictionary<Guid, int?>> OwnedCompaniesAsync(string phone, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = Command(connection, null, "SELECT CompanyID, PointNumber FROM dbo.CompanyOwners WHERE Phone = @phone;", ("@phone", phone));
        var owned = new Dictionary<Guid, int?>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) owned[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        return owned;
    }

    /// <summary>كل محل أو شركة لهذا الرقم فيها موظف فعال، غير محلاته السحابية (المالك 31 ديسمبر 2026: يختار أي محل أو شركة بعد التحقق).</summary>
    public async Task<IReadOnlyList<CloudWorkplace>> WorkplacesAsync(string phone, CancellationToken cancellationToken)
    {
        var cloud = StaffOfAsync(phone, cancellationToken);
        var others = CompaniesOfAsync(phone, cancellationToken);
        await Task.WhenAll(cloud, others);
        return
        [
            .. (await others).OrderBy(item => item.ShopName, StringComparer.CurrentCulture),
            .. (await cloud).Select(item => new CloudWorkplace(item.Account.AccountId, item.Account.CompanyId!.Value, item.Account.View.ShopName, item.UserId, false, item.Account)),
        ];
    }

    /// <summary>الشركات التي ليست محلات سحابية. مركزها قد يكون عند صاحبها ومطفأً: لا يمنع غيره من الدخول، فيُتجاوز.</summary>
    private async Task<IReadOnlyList<CloudWorkplace>> CompaniesOfAsync(string phone, CancellationToken cancellationToken)
    {
        var cloud = new HashSet<Guid>();
        var names = new Dictionary<Guid, string>();
        await using (var connection = await platform.OpenAsync(cancellationToken))
        {
            await using var command = Command(connection, null, "SELECT CompanyID FROM dbo.CloudAccounts WHERE CompanyID IS NOT NULL; SELECT CompanyID, DisplayName FROM dbo.Companies WHERE DisplayName <> N'';");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) cloud.Add(reader.GetGuid(0));
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) names[reader.GetGuid(0)] = reader.GetString(1);
        }

        var others = (await companies.CentralCompaniesAsync(cancellationToken)).Where(company => !cloud.Contains(company.CompanyId)).ToList();
        if (others.Count == 0) return [];
        var owned = await OwnedCompaniesAsync(phone, cancellationToken);
        var found = new ConcurrentBag<CloudWorkplace>();
        await Parallel.ForEachAsync(others, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken }, async (company, token) =>
        {
            try
            {
                await using var central = new SqlConnection(
                    new SqlConnectionStringBuilder(company.Central.BuildConnectionString(company.Central.DatabaseName)) { ConnectTimeout = 5 }.ConnectionString);
                await central.OpenAsync(token);
                if (await XtraPOS.Api.CentralHost.StaffPhones.FindAsync(central, phone, token) is not Guid userId) return;
                var owner = owned.TryGetValue(company.CompanyId, out var point)
                    && (await XtraPOS.Api.CentralHost.CentralHostIdentity.PermissionsAsync(central, userId, token)).Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);
                found.Add(new CloudWorkplace(
                    company.CompanyId, company.CompanyId, names.GetValueOrDefault(company.CompanyId) ?? company.CompanyName, userId, owner, null, owner ? point : null));
            }
            catch (SqlException exception)
            {
                logger.LogWarning("Company central did not answer a phone lookup: SQL error {Number}.", exception.Number);
            }
        });
        return found.ToList();
    }

    /// <summary>محلات سحابية سجّل صاحبها هذا الرقم لموظف فعال. تُسأل قواعدها معاً، ومحل تعذر سؤاله يُعاد السؤال عنه لا يُهمل.</summary>
    private async Task<IReadOnlyList<(CloudAccount Account, Guid UserId)>> StaffOfAsync(string phone, CancellationToken cancellationToken)
    {
        var accounts = (await ReadAsync($"{AccountSql} WHERE account.Status = N'Ready' AND account.CompanyID IS NOT NULL AND account.Phone <> @phone;", cancellationToken, ("@phone", phone)))
            .Select(row => row.Account).ToList();
        var found = new System.Collections.Concurrent.ConcurrentBag<(CloudAccount, Guid)>();
        await Parallel.ForEachAsync(accounts, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken }, async (account, token) =>
        {
            await using var central = await hosting.OpenAsync(account.CentralDatabase, token);
            if (await XtraPOS.Api.CentralHost.StaffPhones.FindAsync(central, phone, token) is Guid userId) found.Add((account, userId));
        });
        return found.OrderBy(item => item.Item1.View.ShopName, StringComparer.CurrentCulture).ToList();
    }

    public async Task<bool> TouchInboundAsync(string phone, CancellationToken cancellationToken) =>
        await ExecuteAsync("UPDATE dbo.CloudAccounts SET LastInboundAt = SYSUTCDATETIME() WHERE Phone = @phone;", cancellationToken, ("@phone", phone)) > 0;

    // ------------------------------------------------------------------
    // الإنشاء
    // ------------------------------------------------------------------

    /// <summary>
    /// إعادة الطلب تعيد المحل نفسه أو تكمل إنشاءه. another: محل آخر لصاحب الرقم، بقاعدته وتجربته واشتراكه؛
    /// والاسم نفسه مرتين محل واحد، فضغطة مكررة لا تفتح محلين.
    /// </summary>
    public async Task<CloudAccount> CreateAsync(string phone, string phoneE164, string? shopName, string? address, CancellationToken cancellationToken, bool another = false)
    {
        CloudAccount? Same(IReadOnlyList<CloudAccount> shops, string? name) =>
            shops.FirstOrDefault(shop => shop.Status == "Ready" && (!another || shop.View.ShopName == name));

        var name = CloudRules.ShopName(shopName);
        if (Same(await ShopsOfAsync(phone, cancellationToken), name) is { } existing) return existing;
        if (name is null) throw new PlatformException("اكتب اسم المحل (حرفان على الأقل).");
        if (!await hosting.AvailableAsync(cancellationToken)) throw new PlatformException(Unavailable, StatusCodes.Status503ServiceUnavailable);
        await CreateGate.WaitAsync(cancellationToken);
        try
        {
            var shops = await ShopsOfAsync(phone, cancellationToken);
            if (Same(shops, name) is { } ready) return ready;
            var unfinished = shops.FirstOrDefault(shop => shop.Status != "Ready");
            if (unfinished is null && shops.Count(shop => !shop.Paid) >= MaxUnpaidPerPhone)
            {
                throw new PlatformException($"على رقمك {MaxUnpaidPerPhone} محلات لم تشترك بعد. فعّل اشتراك واحد منها، ثم افتح محلاً جديداً.", StatusCodes.Status409Conflict);
            }

            // من هنا يكمل الإنشاء حتى لو أُغلقت الصفحة.
            var id = await BuildAsync(unfinished?.AccountId, phone, phoneE164, name, address, CancellationToken.None);
            return await ByIdAsync(id, CancellationToken.None);
        }
        finally
        {
            CreateGate.Release();
        }
    }

    private sealed record Pending(Guid AccountId, string ShopName, string Database, string Password, Guid OwnerUserId);

    private async Task<Guid> BuildAsync(Guid? unfinished, string phone, string phoneE164, string name, string? address, CancellationToken cancellationToken)
    {
        var id = unfinished ?? Guid.NewGuid();
        if (unfinished is null)
        {
            var added = await ExecuteAsync(
                """
                INSERT INTO dbo.CloudAccounts (AccountID, Phone, PhoneE164, ShopName, CentralDatabase, CentralPasswordProtected, OwnerUserID, LastInboundAt)
                SELECT @id, @phone, @e164, @name, @database, @password, @owner, SYSUTCDATETIME()
                WHERE (SELECT COUNT(*) FROM dbo.CloudAccounts WHERE CreatedAt > DATEADD(DAY, -1, SYSUTCDATETIME())) < @cap;
                """,
                cancellationToken,
                ("@id", id), ("@phone", phone), ("@e164", phoneE164), ("@name", name), ("@database", CloudHosting.DatabaseFor(id)),
                ("@password", CentralPasswords.Protect(CloudHosting.NewPassword())), ("@owner", Guid.NewGuid()), ("@cap", MaxNewPerDay));
            if (added == 0) throw new PlatformException("سُجّل عدد كبير من المحلات اليوم. حاول غداً أو راسلنا على واتساب.", StatusCodes.Status429TooManyRequests);
        }

        var account = await PendingAsync(id, cancellationToken);
        var password = CentralPasswords.Unprotect(account.Password);
        await hosting.EnsureAsync(account.Database, password, cancellationToken);
        await using var central = await hosting.OpenAsync(account.Database, cancellationToken);
        var branches = await PrepareShopAsync(central, account, phone, cancellationToken);

        // انقطاع بين التفعيل وحفظه هنا: الشركة موجودة بمعرّف الحساب، فتُؤخذ هي.
        var (companyId, licenseId) = await CompanyAsync(account.AccountId, cancellationToken) ?? default;
        if (companyId == Guid.Empty)
        {
            var (server, port) = hosting.Address;
            var issued = await vendors.IssueAsync(
                Guid.Empty,
                new NewLicenseInput(account.ShopName, PlatformRules.KindCentral, 1, 1, Today.AddDays(CloudRules.TrialDays), "محل سحابي (تجربة)",
                    server, port, account.Database, account.Database, password),
                address,
                cancellationToken);
            await licenses.ActivateAsync(
                new ActivationRequest(issued.Code, account.AccountId, account.ShopName, server, port, account.Database, account.AccountId, branches, []),
                address,
                cancellationToken);
            (companyId, licenseId) = await CompanyAsync(account.AccountId, cancellationToken)
                ?? throw new PlatformException(Unavailable, StatusCodes.Status503ServiceUnavailable);
        }

        await ExecuteAsync(
            "UPDATE dbo.CloudAccounts SET Status = N'Ready', LicenseID = @license, CompanyID = @company, ReadyAt = SYSUTCDATETIME() WHERE AccountID = @id;",
            cancellationToken, ("@license", licenseId), ("@company", companyId), ("@id", account.AccountId));
        return id;
    }

    private async Task<Pending> PendingAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = Command(connection, null,
            "SELECT AccountID, ShopName, CentralDatabase, CentralPasswordProtected, OwnerUserID FROM dbo.CloudAccounts WHERE AccountID = @id;", ("@id", accountId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new Pending(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetGuid(4));
    }

    private async Task<(Guid CompanyId, Guid LicenseId)?> CompanyAsync(Guid businessId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = Command(connection, null, "SELECT CompanyID, LicenseID FROM dbo.Companies WHERE BusinessID = @id;", ("@id", businessId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetGuid(1)) : null;
    }

    /// <summary>المنشأة وفرعها الأول وصاحبها مديراً (الرقم 1، ودخوله برسالة واتساب من رقمه).</summary>
    private async Task<IReadOnlyList<ActivationBranch>> PrepareShopAsync(SqlConnection central, Pending account, string phone, CancellationToken cancellationToken)
    {
        var hash = passwords.Hash(new AppUser { UserId = account.OwnerUserId, Username = "1" }, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken))
        {
            await using var command = Command(central, transaction,
                """
                SET XACT_ABORT ON;
                IF NOT EXISTS (SELECT 1 FROM dbo.Businesses WHERE BusinessID = @business)
                BEGIN
                    INSERT INTO dbo.Businesses (BusinessID, BusinessName, IsActive, CreatedAt) VALUES (@business, @name, 1, SYSUTCDATETIME());
                    -- أسماء وجدول جرد تخص محلات المالك الأول، تأتي مع ترحيلات المركز: لا مكان لها في محل جديد.
                    DELETE FROM dbo.CashExpenseDestinations
                    WHERE Name LIKE N'ايجار%' OR Name LIKE N'%شاربل%'
                       OR Name IN (N'انترنت حضارة', N'مسحوبات الدكتور', N'صيانة اراجيل', N'الشقة');
                    INSERT INTO dbo.CashExpenseDestinations (DestinationID, Name, SortOrder) VALUES (NEWID(), N'ايجار', 100);
                    DELETE FROM dbo.CashBudgetDestinations WHERE Name = N'الشقة';
                    UPDATE dbo.InventorySchedule SET IsEnabled = 0;
                END;
                IF NOT EXISTS (SELECT 1 FROM dbo.Users WHERE UserID = @owner)
                BEGIN
                    INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, EmployeeNumber, PasswordHash, IsActive, MustChangePassword, CreatedAt)
                    VALUES (@owner, N'1', N'1', N'المدير', N'1', @hash, 1, 0, SYSUTCDATETIME());
                    INSERT INTO dbo.UserRoles (UserID, RoleID, AssignedAt) SELECT @owner, RoleID, SYSUTCDATETIME() FROM dbo.Roles WHERE RoleCode = N'Admin';
                    INSERT INTO dbo.UserMobilePhones (UserID, Phone, UpdatedByID) VALUES (@owner, @phone, @owner);
                END;
                """,
                ("@business", account.AccountId), ("@name", account.ShopName), ("@owner", account.OwnerUserId), ("@hash", hash), ("@phone", phone));
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return await EnsurePointsAsync(central, account.AccountId, account.OwnerUserId, 1, cancellationToken);
    }

    /// <summary>كل نقطة بيع أو توزيع فرع في المحل. يضيف الناقص فقط، ولا يحذف فرعاً.</summary>
    private static async Task<IReadOnlyList<ActivationBranch>> EnsurePointsAsync(SqlConnection central, Guid business, Guid owner, int points, CancellationToken cancellationToken)
    {
        await using var command = Command(central, null,
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @have int = (SELECT COUNT(*) FROM dbo.Branches WITH (UPDLOCK, HOLDLOCK) WHERE BusinessID = @business AND IsActive = 1);
            DECLARE @number int = (SELECT COUNT(*) FROM dbo.Branches WHERE BusinessID = @business);
            WHILE @have < @points
            BEGIN
                SET @number += 1;
                IF EXISTS (SELECT 1 FROM dbo.Branches WHERE BusinessID = @business AND BranchCode = RIGHT(N'0' + CAST(@number AS nvarchar(5)), 2)) CONTINUE;
                INSERT INTO dbo.Branches (BranchID, BusinessID, BranchCode, BranchName, BranchType, IsActive, CreatedAt)
                VALUES (NEWID(), @business, RIGHT(N'0' + CAST(@number AS nvarchar(5)), 2),
                        CASE WHEN @number = 1 THEN N'الفرع الرئيسي' ELSE N'فرع ' + CAST(@number AS nvarchar(5)) END, N'Retail', 1, SYSUTCDATETIME());
                SET @have += 1;
            END;
            INSERT INTO dbo.UserBranchAccess (UserID, BranchID, IsActive, GrantedAt)
            SELECT @owner, branch.BranchID, 1, SYSUTCDATETIME() FROM dbo.Branches AS branch
            WHERE branch.BusinessID = @business AND NOT EXISTS (SELECT 1 FROM dbo.UserBranchAccess AS access WHERE access.UserID = @owner AND access.BranchID = branch.BranchID);
            COMMIT;
            SELECT BranchID, BranchName FROM dbo.Branches WHERE BusinessID = @business AND IsActive = 1 ORDER BY BranchCode;
            """,
            ("@business", business), ("@owner", owner), ("@points", points));
        var branches = new List<ActivationBranch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) branches.Add(new ActivationBranch(reader.GetGuid(0), reader.GetString(1)));
        return branches;
    }

    // ------------------------------------------------------------------
    // الاشتراك والإلغاء
    // ------------------------------------------------------------------

    /// <summary>طلب اشتراك أو تجديد بانتظار وصول المبلغ. طلب مفتوح واحد لكل محل، ويُلغى معه إلغاء سابق.</summary>
    public async Task<CloudAccount> OrderAsync(CloudAccount account, int? points, int? devices, string? address, CancellationToken cancellationToken, bool add = false)
    {
        if (account.CompanyId is not Guid companyId) throw new PlatformException("المحل لم يكتمل إنشاؤه بعد.", StatusCodes.Status409Conflict);
        if (account.View.State == "Suspended") throw new PlatformException("هذا الاشتراك موقوف. راسلنا على واتساب.", StatusCodes.Status403Forbidden);
        var wantedPoints = points ?? account.View.Order?.Points ?? account.View.Points;
        var wantedDevices = devices ?? account.View.Order?.Devices ?? account.View.Devices;
        if (CloudRules.CountsProblem(wantedPoints, wantedDevices) is { } problem) throw new PlatformException(problem);
        if (account.Paid && wantedPoints < account.View.Points)
        {
            throw new PlatformException($"محلك فيه {account.View.Points} فروع. لتقليلها راسلنا على واتساب.", StatusCodes.Status409Conflict);
        }

        if (wantedDevices < account.View.UsedDevices)
        {
            throw new PlatformException($"يعمل عندك {account.View.UsedDevices} أجهزة. افصل ما لا تستعمله من «أجهزة الشركة» أولاً.", StatusCodes.Status409Conflict);
        }

        if (account is { Paid: true, View: { State: "Active", Until: null } })
        {
            if (wantedDevices > account.View.Devices) throw new PlatformException("اشتراكك دائم. لإضافة جهاز راسلنا على واتساب.", StatusCodes.Status409Conflict);
            if (wantedPoints <= account.View.Points) throw new PlatformException("اشتراكك دائم ولا يحتاج تجديداً.", StatusCodes.Status409Conflict);
            await RaisePointsAsync(account, wantedPoints, address, cancellationToken);
            return await ByIdAsync(account.AccountId, cancellationToken);
        }

        // الإضافة لاشتراك يعمل فقط؛ التجربة والمنتهي يطلبان شهراً كاملاً بالأعداد الجديدة.
        // حوالة ما زالت تُفحص: إعادة الطلب لا تزيد شهراً ثانياً.
        add = (add || account.View.Claim is not null) && account.View is { State: "Active", DaysLeft: not null };
        var added = wantedDevices - account.View.Devices;
        if (add && added < 0) throw new PlatformException("تقليل الأجهزة يكون عند التجديد.");
        if (add && added == 0)
        {
            // فرع جديد على أجهزة مدفوعة: النقاط بلا رسوم، فيُفتح فوراً.
            if (wantedPoints > account.View.Points) await RaisePointsAsync(account, wantedPoints, address, cancellationToken);
            return await ByIdAsync(account.AccountId, cancellationToken);
        }

        var amount = add ? CloudRules.AddAmount(added, account.View.DaysLeft!.Value) : CloudRules.Amount(wantedDevices);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using (var command = Command(connection, null,
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE dbo.CloudAccounts SET CancelledAt = NULL WHERE AccountID = @account;
            UPDATE dbo.CloudOrders SET Kind = @kind, Points = @points, Devices = @devices, Amount = @amount WHERE AccountID = @account AND Status = N'Waiting';
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.CloudOrders (OrderID, AccountID, Kind, Points, Devices, Amount) VALUES (NEWID(), @account, @kind, @points, @devices, @amount);
            COMMIT;
            """,
            ("@account", account.AccountId), ("@points", wantedPoints), ("@devices", wantedDevices), ("@amount", amount), ("@kind", add ? "Add" : "Month")))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await VendorService.LogAsync(connection, null, companyId, "CloudOrder", $"{account.View.ShopName} — {wantedPoints} فروع، {wantedDevices} أجهزة", address, cancellationToken);
        var ordered = await ByIdAsync(account.AccountId, cancellationToken);
        if (!ordered.View.Trusted || ordered.View.Order is not { } order) return ordered;
        await ApplyAsync(order.OrderId, null, address, cancellationToken);
        return await ByIdAsync(account.AccountId, cancellationToken);
    }

    private async Task RaisePointsAsync(CloudAccount account, int points, string? address, CancellationToken cancellationToken)
    {
        await ExecuteAsync(
            "UPDATE dbo.Licenses SET MaxBranches = @points, UpdatedAt = SYSUTCDATETIME() WHERE LicenseID = (SELECT LicenseID FROM dbo.CloudAccounts WHERE AccountID = @account) AND MaxBranches < @points;",
            cancellationToken, ("@points", points), ("@account", account.AccountId));
        await using (var connection = await platform.OpenAsync(cancellationToken))
        {
            await VendorService.LogAsync(connection, null, account.CompanyId, "CloudPointAdded", $"{account.View.ShopName} — {points} فروع", address, cancellationToken);
        }

        await SyncPointsAsync(await ByIdAsync(account.AccountId, cancellationToken), cancellationToken);
    }

    /// <summary>فروع المحل بأسمائها، ليسمّيها صاحبها.</summary>
    public async Task<IReadOnlyList<ActivationBranch>> PointsAsync(CloudAccount account, CancellationToken cancellationToken)
    {
        await using var central = await hosting.OpenAsync(account.CentralDatabase, cancellationToken);
        return await EnsurePointsAsync(central, account.AccountId, account.OwnerUserId, 1, cancellationToken);
    }

    /// <summary>
    /// أسماء النقاط من شاشة التسجيل (المالك 30 ديسمبر 2026: المشتري يكتب اسم نقطة البيع بنفسه). المحل صار جاهزاً، فاسم لم يُقبل
    /// لا يُفشل التسجيل: يبقى الاسم الافتراضي ويُعدَّل من «أسماء الفروع». المرور الثاني لاسم كان محجوزاً باسم افتراضي.
    /// </summary>
    public async Task NamePointsAsync(CloudAccount account, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var points = await PointsAsync(account, cancellationToken);
            foreach (var (point, name) in points.Zip(names).Where(pair => pair.First.Name != CloudRules.ShopName(pair.Second)))
            {
                try
                {
                    await RenamePointAsync(account, point.BranchId, name, cancellationToken);
                }
                catch (PlatformException exception) when (exception.Status == StatusCodes.Status409Conflict)
                {
                }
            }
        }
    }

    /// <summary>«اسم الفرع» من داخل البرنامج: فرع الجهاز نفسه.</summary>
    public async Task RenameBranchOfDeviceAsync(CloudAccount account, Guid deviceId, string? name, CancellationToken cancellationToken)
    {
        Guid branch;
        await using (var central = await hosting.OpenAsync(account.CentralDatabase, cancellationToken))
        {
            await using var command = Command(central, null, "SELECT BranchID FROM dbo.CentralMobileDevices WHERE DeviceID = @device;", ("@device", deviceId));
            branch = await command.ExecuteScalarAsync(cancellationToken) as Guid? ?? throw new PlatformException("هذا الجهاز ليس لمحل سحابي.", StatusCodes.Status404NotFound);
        }

        await RenamePointAsync(account, branch, name, cancellationToken);
    }

    public async Task RenamePointAsync(CloudAccount account, Guid branchId, string? name, CancellationToken cancellationToken)
    {
        var clean = CloudRules.ShopName(name) ?? throw new PlatformException("اكتب اسم الفرع (حرفان على الأقل).");
        await using var central = await hosting.OpenAsync(account.CentralDatabase, cancellationToken);
        // الفروع المكررة الاسم تظهر مرة واحدة في اختيار الفرع، فالاسم لا يتكرر.
        await using (var command = Command(central, null,
            """
            UPDATE dbo.Branches SET BranchName = @name, UpdatedAt = SYSUTCDATETIME()
            WHERE BranchID = @branch AND BusinessID = @business
              AND NOT EXISTS (SELECT 1 FROM dbo.Branches AS other WHERE other.BusinessID = @business AND other.BranchID <> @branch AND other.BranchName = @name);
            """,
            ("@name", clean), ("@branch", branchId), ("@business", account.AccountId)))
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw new PlatformException("هذا الاسم مستعمل لفرع آخر.", StatusCodes.Status409Conflict);
        }

        await ExecuteAsync("UPDATE dbo.CompanyBranches SET Name = @name WHERE CompanyID = @company AND BranchID = @branch;", cancellationToken,
            ("@name", clean), ("@company", account.CompanyId!.Value), ("@branch", branchId));
    }

    /// <summary>الإلغاء يوقف التجديد، ويبقى المحل يعمل حتى نهاية المدة. لا تُحذف أي بيانات.</summary>
    public async Task<CloudAccount> CancelAsync(CloudAccount account, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using (var command = Command(connection, null,
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE dbo.CloudAccounts SET CancelledAt = ISNULL(CancelledAt, SYSUTCDATETIME()) WHERE AccountID = @account;
            UPDATE dbo.CloudOrders SET Status = N'Cancelled', ClosedAt = SYSUTCDATETIME() WHERE AccountID = @account AND Status = N'Waiting';
            COMMIT;
            """,
            ("@account", account.AccountId)))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await VendorService.LogAsync(connection, null, account.CompanyId, "CloudCancelled", account.View.ShopName, null, cancellationToken);
        return await ByIdAsync(account.AccountId, cancellationToken);
    }

    /// <summary>
    /// «وصل المبلغ» من صفحة البائع: طلب منتظر يمدد الترخيص شهراً بالأعداد المطلوبة؛ وطلب فُعّل على الثقة يعمل أصلاً، فيُثبَّت فقط.
    /// ضغطة ثانية على الطلب نفسه لا تمدد مرتين.
    /// </summary>
    public async Task<CloudAccount> ConfirmPaidAsync(Guid orderId, Guid vendorId, string? address, CancellationToken cancellationToken)
    {
        var settled = await ExecuteAsync(
            "UPDATE dbo.CloudOrders SET Status = N'Paid', ClosedAt = SYSUTCDATETIME(), ConfirmedByVendorUserID = @vendor WHERE OrderID = @order AND Status = N'Claimed';",
            cancellationToken, ("@vendor", vendorId), ("@order", orderId)) == 1;
        if (!settled) await ApplyAsync(orderId, vendorId, address, cancellationToken);
        var account = await OneAsync("account.AccountID = (SELECT AccountID FROM dbo.CloudOrders WHERE OrderID = @key)", orderId, cancellationToken)
            ?? throw new PlatformException("المحل غير موجود.", StatusCodes.Status404NotFound);
        if (settled) await LogAsync(account, "CloudPaid", $"وصلت الحوالة. {account.View.ShopName}", address, cancellationToken);
        if (account.InsideWindow && account.View.Until is DateOnly until)
        {
            await sender.SendAsync(account.PhoneE164,
                $"وصل المبلغ، شكراً لك. اشتراك {account.View.ShopName} يعمل حتى {CloudRules.Day(until)}.", cancellationToken);
        }

        return account;
    }

    /// <summary>
    /// «لم تصل» على طلب فُعّل على الثقة: يتوقف المحل. اشتراك كان مدفوعاً وفي مدته يرجع إلى ما كان عليه. لا تُحذف أي بيانات.
    /// </summary>
    public async Task<CloudAccount> RejectClaimAsync(Guid orderId, Guid vendorId, string? address, CancellationToken cancellationToken)
    {
        await using (var connection = await platform.OpenAsync(cancellationToken))
        {
            await using var command = Command(connection, null,
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @account uniqueidentifier, @expires date, @points int, @devices int, @paid bit;
                SELECT @account = AccountID, @expires = PreviousExpiresAt, @points = PreviousPoints, @devices = PreviousDevices, @paid = PreviousPaid
                FROM dbo.CloudOrders WITH (UPDLOCK, HOLDLOCK) WHERE OrderID = @order AND Status = N'Claimed';
                IF @account IS NOT NULL
                BEGIN
                    UPDATE dbo.CloudOrders SET Status = N'Rejected', ClosedAt = SYSUTCDATETIME(), ConfirmedByVendorUserID = @vendor WHERE OrderID = @order;
                    UPDATE dbo.CloudOrders SET Status = N'Cancelled', ClosedAt = SYSUTCDATETIME() WHERE AccountID = @account AND Status = N'Waiting';
                    UPDATE dbo.Licenses
                    SET ExpiresAt = CASE WHEN @paid = 1 AND @expires >= @today THEN @expires ELSE DATEADD(DAY, -1, @today) END,
                        MaxBranches = @points, MaxDevices = @devices, UpdatedAt = SYSUTCDATETIME()
                    WHERE LicenseID = (SELECT LicenseID FROM dbo.CloudAccounts WHERE AccountID = @account);
                    UPDATE dbo.CloudAccounts SET PlanKind = CASE WHEN @paid = 1 THEN N'Paid' ELSE N'Trial' END, RemindedFor = NULL WHERE AccountID = @account;
                END;
                COMMIT;
                SELECT @account;
                """,
                ("@order", orderId), ("@vendor", vendorId), ("@today", Today.ToDateTime(TimeOnly.MinValue)));
            if (await command.ExecuteScalarAsync(cancellationToken) is not Guid) throw new PlatformException("هذه الحوالة فُحصت من قبل.", StatusCodes.Status409Conflict);
        }

        CompanyCentralResolver.ForgetDevices();
        var account = (await OneAsync("account.AccountID = (SELECT AccountID FROM dbo.CloudOrders WHERE OrderID = @key)", orderId, cancellationToken))!;
        await LogAsync(account, "CloudClaimRejected", $"لم تصل الحوالة. {account.View.ShopName}", address, cancellationToken);
        if (account.InsideWindow)
        {
            await sender.SendAsync(account.PhoneE164,
                $"لم تصلنا حوالة اشتراك {account.View.ShopName}. أرسل لنا صورة الإشعار هنا، ويعود المحل فور وصولها. بياناتك محفوظة.", cancellationToken);
        }

        return account;
    }

    private async Task LogAsync(CloudAccount account, string action, string detail, string? address, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await VendorService.LogAsync(connection, null, account.CompanyId, action, detail, address, cancellationToken);
    }

    /// <summary>يطبق طلباً منتظراً على الترخيص. vendorId فارغ: على الثقة، بانتظار فحص الحوالة.</summary>
    private async Task ApplyAsync(Guid orderId, Guid? vendorId, string? address, CancellationToken cancellationToken)
    {
        Guid accountId;
        await using (var connection = await platform.OpenAsync(cancellationToken))
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            Guid licenseId, companyId;
            int points, devices, oldPoints, oldDevices;
            bool add, paid;
            DateOnly? expires;
            await using (var read = Command(connection, transaction,
                """
                SELECT account.AccountID, account.LicenseID, account.CompanyID, orders.Points, orders.Devices, license.ExpiresAt, orders.Kind, license.MaxBranches, license.MaxDevices,
                       CASE WHEN account.PlanKind = N'Paid' OR (account.PlanKind IS NULL AND EXISTS (SELECT 1 FROM dbo.CloudOrders AS old WHERE old.AccountID = account.AccountID AND old.Status = N'Paid')) THEN 1 ELSE 0 END
                FROM dbo.CloudOrders AS orders WITH (UPDLOCK, HOLDLOCK)
                JOIN dbo.CloudAccounts AS account ON account.AccountID = orders.AccountID
                JOIN dbo.Licenses AS license WITH (UPDLOCK) ON license.LicenseID = account.LicenseID
                WHERE orders.OrderID = @order AND orders.Status = N'Waiting';
                """,
                ("@order", orderId)))
            {
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) throw new PlatformException("هذا الطلب مؤكد أو ملغى من قبل.", StatusCodes.Status409Conflict);
                accountId = reader.GetGuid(0);
                licenseId = reader.GetGuid(1);
                companyId = reader.GetGuid(2);
                points = reader.GetInt32(3);
                devices = reader.GetInt32(4);
                expires = reader.IsDBNull(5) ? null : DateOnly.FromDateTime(reader.GetDateTime(5));
                add = reader.GetString(6) == "Add";
                oldPoints = reader.GetInt32(7);
                oldDevices = reader.GetInt32(8);
                paid = reader.GetInt32(9) == 1;
                if (add)
                {
                    points = Math.Max(points, oldPoints);
                    devices = Math.Max(devices, oldDevices);
                }
            }

            // نسخة دائمة لا يقصّرها طلب قديم. وإضافة تأخر مبلغها حتى انتهى الاشتراك تُحسب شهراً جديداً، فلا يدفع بلا مقابل.
            DateOnly? until = paid && expires is null ? null : add && expires is DateOnly current && current >= Today ? current : CloudRules.Extend(expires, Today);
            await using (var update = Command(connection, transaction,
                """
                UPDATE dbo.CloudOrders
                SET Status = CASE WHEN @vendor IS NULL THEN N'Claimed' ELSE N'Paid' END, PaidUntil = @until, ConfirmedByVendorUserID = @vendor,
                    ClosedAt = CASE WHEN @vendor IS NULL THEN NULL ELSE SYSUTCDATETIME() END,
                    ClaimedAt = CASE WHEN @vendor IS NULL THEN SYSUTCDATETIME() END,
                    PreviousExpiresAt = @expires, PreviousPoints = @oldPoints, PreviousDevices = @oldDevices, PreviousPaid = @paid
                WHERE OrderID = @order;
                UPDATE dbo.Licenses SET ExpiresAt = @until, MaxBranches = @points, MaxDevices = @devices, Note = N'محل سحابي (اشتراك)', UpdatedAt = SYSUTCDATETIME() WHERE LicenseID = @license;
                UPDATE dbo.CloudAccounts
                SET CancelledAt = NULL, RemindedFor = NULL, StartsOn = CASE WHEN PlanKind = N'Paid' AND StartsOn IS NOT NULL THEN StartsOn ELSE @today END, PlanKind = N'Paid'
                WHERE LicenseID = @license;
                """,
                ("@today", Today.ToDateTime(TimeOnly.MinValue)), ("@until", Date(until)), ("@expires", Date(expires)),
                ("@order", orderId), ("@points", points), ("@devices", devices), ("@oldPoints", oldPoints), ("@oldDevices", oldDevices), ("@paid", paid), ("@license", licenseId)))
            {
                update.Parameters.Add("@vendor", SqlDbType.UniqueIdentifier).Value = (object?)vendorId ?? DBNull.Value;
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            await VendorService.LogAsync(connection, licenseId, companyId, vendorId is null ? "CloudClaimed" : "CloudPaid",
                $"{(vendorId is null ? "على الثقة، " : "")}{points} فروع، {devices} أجهزة، {(until is DateOnly day ? $"حتى {CloudRules.Day(day)}" : "دائماً")}",
                address, cancellationToken);
        }

        CompanyCentralResolver.ForgetDevices();
        await SyncPointsAsync(await ByIdAsync(accountId, cancellationToken), cancellationToken);
    }

    private static object Date(DateOnly? date) => date is DateOnly day ? day.ToDateTime(TimeOnly.MinValue) : DBNull.Value;

    /// <summary>
    /// صاحب الموقع يعدّل المحل بيده (المالك 30 ديسمبر 2026): الاسم، وتجربة أو مدفوع، والتواريخ، والأعداد.
    /// التحويل إلى مدفوع يغلق الطلب المنتظر، فلا يُمدَّد مرة ثانية بمبلغ وصل فعلاً.
    /// </summary>
    public async Task<CloudAccount> EditAsync(Guid accountId, CloudShopEdit edit, string? address, CancellationToken cancellationToken)
    {
        if (await OneAsync("account.AccountID = @key", accountId, cancellationToken) is not { CompanyId: Guid companyId } account)
        {
            throw new PlatformException("المحل غير موجود أو لم يكتمل إنشاؤه.", StatusCodes.Status404NotFound);
        }

        var name = CloudRules.ShopName(edit.ShopName) ?? throw new PlatformException("اكتب اسم المحل (حرفان على الأقل).");
        if (CloudRules.EditProblem(edit, account.View.Points, account.View.UsedDevices) is { } problem) throw new PlatformException(problem);
        var until = edit.Until;
        var lasts = until is DateOnly end ? $"حتى {CloudRules.Day(end)}" : "دائماً";
        if (name != account.View.ShopName)
        {
            // قاعدة المحل أولاً: إن تعذرت بقي الاسم القديم في كل مكان.
            await using var central = await hosting.OpenAsync(account.CentralDatabase, cancellationToken);
            await using var rename = Command(central, null, "UPDATE dbo.Businesses SET BusinessName = @name WHERE BusinessID = @business;", ("@name", name), ("@business", account.AccountId));
            await rename.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var connection = await platform.OpenAsync(cancellationToken))
        {
            await using var update = Command(connection, null,
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @license uniqueidentifier = (SELECT LicenseID FROM dbo.CloudAccounts WITH (UPDLOCK, HOLDLOCK) WHERE AccountID = @account);
                UPDATE dbo.CloudAccounts
                SET ShopName = @name, PlanKind = @plan, StartsOn = @starts, RemindedFor = NULL,
                    CancelledAt = CASE WHEN @renewed = 1 THEN NULL ELSE CancelledAt END
                WHERE AccountID = @account;
                UPDATE dbo.Licenses
                SET CompanyName = @name, ExpiresAt = @until, MaxBranches = @points, MaxDevices = @devices, Note = @note, UpdatedAt = SYSUTCDATETIME()
                WHERE LicenseID = @license;
                UPDATE dbo.Companies SET Name = @name WHERE CompanyID = @company;
                IF @becamePaid = 1
                    UPDATE dbo.CloudOrders SET Status = N'Cancelled', ClosedAt = SYSUTCDATETIME() WHERE AccountID = @account AND Status = N'Waiting';
                COMMIT;
                """,
                ("@account", accountId), ("@company", companyId), ("@name", name), ("@plan", edit.Paid ? "Paid" : "Trial"),
                ("@starts", edit.StartsOn is DateOnly starts ? starts.ToDateTime(TimeOnly.MinValue) : DBNull.Value), ("@until", until is DateOnly last ? last.ToDateTime(TimeOnly.MinValue) : DBNull.Value),
                ("@points", edit.Points), ("@devices", edit.Devices), ("@note", edit.Paid ? "محل سحابي (اشتراك)" : "محل سحابي (تجربة)"),
                ("@becamePaid", edit.Paid && !account.Paid), ("@renewed", (edit.Paid && !account.Paid) || until is null || until > account.View.Until));
            await update.ExecuteNonQueryAsync(cancellationToken);
            await VendorService.LogAsync(connection, null, companyId, "CloudEdited",
                $"{name} — {(edit.Paid ? "مدفوع" : "تجربة")}، {edit.Points} فروع، {edit.Devices} أجهزة، {lasts}", address, cancellationToken);
        }

        CompanyCentralResolver.ForgetDevices();
        var saved = await ByIdAsync(accountId, cancellationToken);
        await SyncPointsAsync(saved, cancellationToken);
        if (saved.View.State == "Active" && !account.Paid && saved.InsideWindow)
        {
            await sender.SendAsync(saved.PhoneE164, $"اشتراك {name} مفعّل {lasts}. شكراً لك.", cancellationToken);
        }

        return saved;
    }

    public async Task DropOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        if (await ExecuteAsync("UPDATE dbo.CloudOrders SET Status = N'Cancelled', ClosedAt = SYSUTCDATETIME() WHERE OrderID = @id AND Status = N'Waiting';", cancellationToken, ("@id", orderId)) == 0)
        {
            throw new PlatformException("هذا الطلب مؤكد أو ملغى من قبل.", StatusCodes.Status409Conflict);
        }
    }

    /// <summary>النقاط المدفوعة موجودة في قاعدة المحل. تعذّرها بعد الدفع يُصلحه الفتح التالي.</summary>
    public async Task SyncPointsAsync(CloudAccount account, CancellationToken cancellationToken)
    {
        await using var central = await hosting.OpenAsync(account.CentralDatabase, cancellationToken);
        await EnsurePointsAsync(central, account.AccountId, account.OwnerUserId, account.View.Points, cancellationToken);
    }

    // ------------------------------------------------------------------
    // إعدادات البائع والأعمال الدورية
    // ------------------------------------------------------------------

    public async Task<string?> TransferTextAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = Command(connection, null, "SELECT SettingValue FROM dbo.CloudSettings WHERE SettingKey = @key;", ("@key", TransferKey));
        return await command.ExecuteScalarAsync(cancellationToken) as string is { Length: > 0 } text ? text : null;
    }

    public async Task SaveTransferTextAsync(string? text, CancellationToken cancellationToken)
    {
        var value = (text ?? "").Trim();
        if (value.Length > 600) throw new PlatformException("النص أطول من 600 حرف.");
        await ExecuteAsync(
            """
            UPDATE dbo.CloudSettings SET SettingValue = @value, UpdatedAt = SYSUTCDATETIME() WHERE SettingKey = @key;
            IF @@ROWCOUNT = 0 INSERT INTO dbo.CloudSettings (SettingKey, SettingValue) VALUES (@key, @value);
            """,
            cancellationToken, ("@key", TransferKey), ("@value", value));
    }

    public async Task<IReadOnlyList<string>> DatabasesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = Command(connection, null, "SELECT CentralDatabase FROM dbo.CloudAccounts WHERE Status = N'Ready' ORDER BY CreatedAt;");
        var found = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) found.Add(reader.GetString(0));
        return found;
    }

    /// <summary>تذكير واحد قبل الانتهاء بيوم. من ألغى لا يُذكَّر.</summary>
    public async Task RemindAsync(CancellationToken cancellationToken)
    {
        if (!sender.IsConfigured) return;
        var due = await ReadAsync(
            $"""
            {AccountSql}
            WHERE account.Status = N'Ready' AND account.CancelledAt IS NULL AND license.SuspendedAt IS NULL
              AND license.ExpiresAt BETWEEN @today AND DATEADD(DAY, 1, @today)
              AND (account.RemindedFor IS NULL OR account.RemindedFor <> license.ExpiresAt);
            """,
            cancellationToken, ("@today", Today.ToDateTime(TimeOnly.MinValue)));
        foreach (var (account, _, _, _, _) in due)
        {
            var day = CloudRules.Day(account.View.Until!.Value);
            var sent = account.InsideWindow
                ? await sender.SendAsync(account.PhoneE164,
                    $"{(account.Paid ? "ينتهي اشتراك" : "تنتهي تجربة")} {account.View.ShopName} يوم {day}. للاستمرار أرسل كلمة «{CloudRules.SubscribeText}».", cancellationToken, CloudRules.SubscribeText)
                : sender.ReminderTemplate is not null && await sender.SendReminderAsync(account.PhoneE164, account.View.ShopName, day, cancellationToken);
            // خارج 24 ساعة وبلا قالب معتمد: يبقى التنبيه داخل البرنامج.
            if (!sent && (account.InsideWindow || sender.ReminderTemplate is not null)) continue;
            await ExecuteAsync("UPDATE dbo.CloudAccounts SET RemindedFor = @until WHERE AccountID = @id;", cancellationToken,
                ("@until", account.View.Until!.Value.ToDateTime(TimeOnly.MinValue)), ("@id", account.AccountId));
        }
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object Value)[] values)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = Command(connection, null, sql, values);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string sql, params (string Name, object Value)[] values)
    {
        var command = new SqlCommand(sql, connection, transaction);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
