using System.Collections.Concurrent;
using System.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Platform;

/// <summary>شركة الجهاز التابع ومركزها، كما في المنصّة (الترخيص يحمل اتصال المركز مشفّراً).</summary>
public sealed record CompanyCentral(Guid CompanyId, string CompanyName, int MaxDevices, SqlEndpointSettings Central);

/// <summary>
/// الخطوة 3: على الموقع العام كل موبايل يعمل على مركز شركته، لا على مركز ثابت للموقع.
/// الجهاز المربوط ← CompanyDevices ← Companies ← Licenses. موبايل جديد ← رمز الشركة ← نفس السلسلة.
/// الترخيص المنتهي أو الموقوف، والجهاز الذي أوقفه البائع، يُرفضون فوراً.
/// </summary>
public sealed class CompanyCentralResolver(PlatformDatabase platform, IDataProtectionProvider protection)
{
    public const string LicenseStopped = "انتهى الترخيص. تواصل مع مزوّد الخدمة.";
    public const string CloudStopped = "توقف المحل: انتهى اشتراكه، أو لم تصل حوالته. فعّله من app.vellpos.com/start، وبياناتك محفوظة.";
    public const string DeviceStopped = "أوقف مزوّد الخدمة هذا الجهاز. تواصل معه.";
    public const string NotCentral = "ترخيص هذه الشركة «فرع مستقل»، ولا يشمل الموبايل.";
    public const string UnknownJoinCode = "رمز الشركة غير صحيح أو جُدِّد. اطلب الرمز الحالي من مدير الشركة.";
    public const string LimitReached = "تم بلوغ حد الترخيص. تواصل مع مزوّد الخدمة.";

    public const string DeviceLimitReached = "اكتمل عدد الأجهزة في الترخيص. افصل جهازاً لا تستعمله من «أجهزة الشركة» في شاشة الترخيص، أو تواصل مع مزوّد الخدمة.";

    private static readonly TimeSpan SyncEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(8);
    private static readonly ConcurrentDictionary<Guid, DateTime> SlotsSyncedAt = new();

    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<Guid, (CompanyCentral? Company, string? Problem, DateTime ExpiresAt)> DeviceCache = new();

    /// <summary>بعد تأكيد الدفع: الجهاز الذي رُفض لانتهاء الاشتراك يعود فوراً، لا بعد دقيقة.</summary>
    public static void ForgetDevices() => DeviceCache.Clear();

    public bool Enabled => platform.IsConfigured;

    /// <summary>جهاز مربوط: شركته ومركزها. null = غير مسجّل في المنصّة (موبايل قديم قبل التفعيل).</summary>
    public async Task<CompanyCentral?> ForDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        if (DeviceCache.TryGetValue(deviceId, out var cached) && cached.ExpiresAt > now)
        {
            if (cached.Problem is not null) throw new CentralHostException(cached.Problem, StatusCodes.Status403Forbidden);
            return cached.Company;
        }

        CompanyCentral? company = null;
        string? problem = null;
        try
        {
            await using var connection = await platform.OpenAsync(cancellationToken);
            (company, problem) = await ReadAsync(
                connection,
                """
                SELECT company.CompanyID, company.Name, license.Kind, license.MaxDevices, license.ExpiresAt, license.SuspendedAt,
                       license.CentralServer, license.CentralPort, license.CentralDatabase, license.CentralUser, license.CentralPasswordProtected,
                       device.IsActive
                FROM dbo.CompanyDevices AS device
                JOIN dbo.Companies AS company ON company.CompanyID = device.CompanyID
                JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
                WHERE device.DeviceID = @key;
                """,
                command => command.Parameters.Add("@key", SqlDbType.UniqueIdentifier).Value = deviceId,
                cancellationToken);
        }
        catch (PlatformException exception)
        {
            throw new CentralHostException(exception.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (SqlException)
        {
            throw new CentralHostException(PlatformDatabase.Unavailable, StatusCodes.Status503ServiceUnavailable);
        }

        DeviceCache[deviceId] = (company, problem, now + CacheFor);
        if (DeviceCache.Count > 20000)
        {
            foreach (var stale in DeviceCache.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToList())
            {
                DeviceCache.TryRemove(stale, out _);
            }
        }

        if (problem is not null) throw new CentralHostException(problem, StatusCodes.Status403Forbidden);
        return company;
    }

    /// <summary>موبايل جديد: الشركة من رمزها. رمز خاطئ أو قديم ← 404.</summary>
    /// <remarks>
    /// يقبل أيضاً («فرع تابع» على الحاسوب): رمز الترخيص XL- لشركة مفعّلة، وتذكرة قصيرة XT- تصدر بعد إدخال المركز يدوياً.
    /// </remarks>
    public async Task<CompanyCentral> ForJoinCodeAsync(string? joinCode, CancellationToken cancellationToken)
    {
        if (FollowerTicketCompany(joinCode) is Guid ticketCompany)
        {
            return await ForCompanyAsync(ticketCompany, cancellationToken);
        }

        var normalized = PlatformRules.NormalizeJoinCode(joinCode);
        var license = normalized is null ? PlatformRules.NormalizeLicenseCode(joinCode) : null;
        if (normalized is null && license is null)
        {
            throw new CentralHostException(UnknownJoinCode, StatusCodes.Status404NotFound);
        }

        try
        {
            await using var connection = await platform.OpenAsync(cancellationToken);
            var (company, problem) = await ReadAsync(
                connection,
                $"""
                SELECT TOP (1) company.CompanyID, company.Name, license.Kind, license.MaxDevices, license.ExpiresAt, license.SuspendedAt,
                       license.CentralServer, license.CentralPort, license.CentralDatabase, license.CentralUser, license.CentralPasswordProtected,
                       CAST(1 AS bit)
                FROM dbo.Companies AS company
                JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
                WHERE {(license is null ? "company.JoinCodeHash" : "license.CodeHash")} = @key
                ORDER BY company.CreatedAt DESC;
                """,
                command => command.Parameters.Add("@key", SqlDbType.VarBinary, 32).Value = license is null
                    ? PlatformRules.HashSecret(normalized!)
                    : PlatformRules.HashCode(license),
                cancellationToken);
            if (problem is not null) throw new CentralHostException(problem, StatusCodes.Status403Forbidden);
            return company ?? throw new CentralHostException(UnknownJoinCode, StatusCodes.Status404NotFound);
        }
        catch (PlatformException exception)
        {
            throw new CentralHostException(exception.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (SqlException)
        {
            throw new CentralHostException(PlatformDatabase.Unavailable, StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// تذاكر «فرع تابع» بعد إدخال المركز يدوياً: XT-… ← الشركة، لمدة 30 دقيقة.
    /// وتذاكر QR ربط الجهاز من صفحة البائع: XQ-… ← الشركة، لمدة 10 دقائق، ويُفتح بها ربط جهاز واحد فقط
    /// بلا اسم مدير ولا كلمة مرور (طلب المالك 14 ديسمبر 2026).
    /// </summary>
    private static readonly ConcurrentDictionary<string, (Guid CompanyId, DateTime ExpiresAt)> FollowerTickets = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> ClaimedLinkTickets = new(StringComparer.Ordinal);
    public const string FollowerTicketPrefix = "XT-";
    public const string LinkTicketPrefix = "XQ-";
    public const int LinkTicketMinutes = 10;
    public const string LinkTicketExpired = "انتهت صلاحية رمز QR أو استُعمل لجهاز آخر. اطلب رمزاً جديداً.";
    public const string UnknownCentral = "هذا المركز غير مسجّل بترخيص مركزي في VellPOS. استعمل رمز الترخيص أو رمز الشركة.";

    public static string IssueFollowerTicket(Guid companyId) => IssueTicket(FollowerTicketPrefix, companyId, TimeSpan.FromMinutes(30));

    /// <summary>QR ربط جهاز (صفحة البائع): تذكرة قصيرة لجهاز واحد.</summary>
    public static (string Ticket, DateTime ExpiresAt) IssueLinkTicket(Guid companyId)
    {
        var ticket = IssueTicket(LinkTicketPrefix, companyId, TimeSpan.FromMinutes(LinkTicketMinutes));
        return (ticket, FollowerTickets[ticket].ExpiresAt);
    }

    public static bool IsLinkTicket(string? value) =>
        (value ?? "").Trim().StartsWith(LinkTicketPrefix, StringComparison.Ordinal);

    /// <summary>
    /// يُستعمل QR مرة واحدة: أول جهاز يمسحه يأخذه، وأي مسح بعده يُرفض. تبقى التذكرة تعرّف الشركة
    /// حتى انتهاء مهلتها ليُكمل الجهاز نفسه تسجيله.
    /// </summary>
    public static bool ClaimLinkTicket(string? value)
    {
        var text = (value ?? "").Trim();
        if (!IsLinkTicket(text)) return false;
        if (!FollowerTickets.TryGetValue(text, out var entry) || entry.ExpiresAt <= DateTime.UtcNow) return false;
        return ClaimedLinkTickets.TryAdd(text, 0);
    }

    private static string IssueTicket(string prefix, Guid companyId, TimeSpan life)
    {
        var now = DateTime.UtcNow;
        foreach (var stale in FollowerTickets.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToList())
        {
            FollowerTickets.TryRemove(stale, out _);
            ClaimedLinkTickets.TryRemove(stale, out _);
        }

        var ticket = prefix + XtraPOS.Api.CentralHost.CentralHostRules.NewToken(24);
        FollowerTickets[ticket] = (companyId, now + life);
        return ticket;
    }

    private static Guid? FollowerTicketCompany(string? value)
    {
        var text = (value ?? "").Trim();
        var link = text.StartsWith(LinkTicketPrefix, StringComparison.Ordinal);
        if (!link && !text.StartsWith(FollowerTicketPrefix, StringComparison.Ordinal)) return null;
        if (!FollowerTickets.TryGetValue(text, out var entry) || entry.ExpiresAt <= DateTime.UtcNow)
        {
            throw new CentralHostException(
                link ? LinkTicketExpired : "انتهت مهلة الربط. أدخل المركز من جديد.",
                StatusCodes.Status401Unauthorized);
        }

        return entry.CompanyId;
    }

    public async Task<CompanyCentral> ForCompanyAsync(Guid companyId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await platform.OpenAsync(cancellationToken);
            var (company, problem) = await ReadAsync(
                connection,
                """
                SELECT company.CompanyID, company.Name, license.Kind, license.MaxDevices, license.ExpiresAt, license.SuspendedAt,
                       license.CentralServer, license.CentralPort, license.CentralDatabase, license.CentralUser, license.CentralPasswordProtected,
                       CAST(1 AS bit)
                FROM dbo.Companies AS company
                JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
                WHERE company.CompanyID = @key;
                """,
                command => command.Parameters.Add("@key", SqlDbType.UniqueIdentifier).Value = companyId,
                cancellationToken);
            if (problem is not null) throw new CentralHostException(problem, StatusCodes.Status403Forbidden);
            return company ?? throw new CentralHostException(UnknownCentral, StatusCodes.Status404NotFound);
        }
        catch (PlatformException exception)
        {
            throw new CentralHostException(exception.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (SqlException)
        {
            throw new CentralHostException(PlatformDatabase.Unavailable, StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// «فرع تابع» بإدخال المركز يدوياً: الشركة التي يحدد ترخيصُها المركزي نفسَ الخادم والمنفذ والقاعدة.
    /// المتصل أثبت معرفته بالمركز بفتح اتصال بحسابه قبل هذا.
    /// </summary>
    public async Task<CompanyCentral> ForCentralAsync(string? server, int? port, string? database, CancellationToken cancellationToken)
    {
        var candidates = new List<(Guid CompanyId, string? Server, int? Port, string? Database)>();
        try
        {
            await using var connection = await platform.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT company.CompanyID, license.CentralServer, license.CentralPort, license.CentralDatabase
                FROM dbo.Companies AS company
                JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
                WHERE license.Kind = N'Central' AND license.CentralServer IS NOT NULL
                ORDER BY company.CreatedAt DESC;
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add((
                    reader.GetGuid(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            }
        }
        catch (PlatformException exception)
        {
            throw new CentralHostException(exception.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (SqlException)
        {
            throw new CentralHostException(PlatformDatabase.Unavailable, StatusCodes.Status503ServiceUnavailable);
        }

        var match = candidates.FirstOrDefault(item => PlatformRules.SameCentral(item.Server, item.Port, item.Database, server, port, database));
        if (match.CompanyId == Guid.Empty) throw new CentralHostException(UnknownCentral, StatusCodes.Status404NotFound);
        return await ForCompanyAsync(match.CompanyId, cancellationToken);
    }

    /// <summary>كل الشركات العاملة، كل مركز مرة واحدة (أحدث شركة عليه)، للبحث عن موظف أثبت رقم موبايله.</summary>
    public async Task<IReadOnlyList<CompanyCentral>> CentralCompaniesAsync(CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        try
        {
            await using var connection = await platform.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT company.CompanyID
                FROM dbo.Companies AS company
                JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
                WHERE license.Kind = N'Central' AND license.CentralServer IS NOT NULL
                ORDER BY company.CreatedAt DESC;
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        }
        catch (PlatformException exception)
        {
            throw new CentralHostException(exception.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (SqlException)
        {
            throw new CentralHostException(PlatformDatabase.Unavailable, StatusCodes.Status503ServiceUnavailable);
        }

        var companies = new List<CompanyCentral>();
        foreach (var id in ids)
        {
            try
            {
                var company = await ForCompanyAsync(id, cancellationToken);
                if (!companies.Any(other => PlatformRules.SameCentral(
                        other.Central.Server, other.Central.Port, other.Central.DatabaseName,
                        company.Central.Server, company.Central.Port, company.Central.DatabaseName)))
                {
                    companies.Add(company);
                }
            }
            catch (CentralHostException exception) when (exception.Status != StatusCodes.Status503ServiceUnavailable)
            {
                // ترخيص منتهٍ أو موقوف: لا دخول لشركته.
            }
        }

        return companies;
    }

    /// <summary>قبل ربط موبايل جديد: هل بقي مكان في حد الأجهزة؟</summary>
    /// <param name="returning">جهاز يعود إلى نقطته السابقة: إن كان محسوباً من قبل فلا يحتاج مكاناً جديداً.</param>
    public async Task EnsureDeviceRoomAsync(CompanyCentral company, CancellationToken cancellationToken, Guid? returning = null)
    {
        if (returning is Guid counted && await IsCountedAsync(company.CompanyId, counted, cancellationToken)) return;
        if (await UsedDevicesAsync(company.CompanyId, cancellationToken) < company.MaxDevices) return;
        await SyncSlotsAsync(company.CompanyId, cancellationToken, force: true);
        if (await UsedDevicesAsync(company.CompanyId, cancellationToken) >= company.MaxDevices)
        {
            throw new CentralHostException(DeviceLimitReached, StatusCodes.Status409Conflict);
        }
    }

    private async Task<bool> IsCountedAsync(Guid companyId, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = @company AND DeviceID = @device AND {LicenseSlots.CountedSql};",
            connection);
        command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }

    private async Task<int> UsedDevicesAsync(Guid companyId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = @company AND {LicenseSlots.CountedSql};",
            connection);
        command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>
    /// دخول موظف على جهاز تابع: هنا يكتمل إعداده ويأخذ مكانه في الترخيص. جهاز محسوب من قبل يدخل بلا فحص.
    /// لا مكان ← 409 قبل فتح الجلسة. تعذّر المنصّة لا يمنع العمل (يُعاد الفحص في الدخول التالي).
    /// </summary>
    public async Task ClaimSlotAsync(Guid deviceId, string? address, CancellationToken cancellationToken)
    {
        try
        {
            var claim = await TryClaimSlotAsync(deviceId, cancellationToken);
            if (claim is { Claimed: false } full)
            {
                await SyncSlotsAsync(full.CompanyId, cancellationToken, force: true);
                claim = await TryClaimSlotAsync(deviceId, cancellationToken);
            }

            if (claim is not { Claimed: false } refused) return;
            await using var connection = await platform.OpenAsync(cancellationToken);
            await VendorService.LogAsync(connection, null, refused.CompanyId, "LimitReached", refused.Name, address, cancellationToken);
        }
        catch (Exception exception) when (exception is SqlException or PlatformException)
        {
            return;
        }

        throw new CentralHostException(DeviceLimitReached, StatusCodes.Status409Conflict);
    }

    /// <summary>null = لا حاجة (غير مسجّل في المنصّة أو محسوب). قفل سطر الترخيص يمنع جهازين من أخذ آخر مكان.</summary>
    private async Task<(bool Claimed, Guid CompanyId, string Name)?> TryClaimSlotAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        Guid companyId;
        string name;
        await using (var read = new SqlCommand("SELECT CompanyID, Name, SlotState FROM dbo.CompanyDevices WHERE DeviceID = @device;", connection))
        {
            read.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.GetString(2) == LicenseSlots.Used) return null;
            companyId = reader.GetGuid(0);
            name = reader.GetString(1);
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var claim = new SqlCommand(
            $"""
            DECLARE @max int = (
                SELECT license.MaxDevices
                FROM dbo.Licenses AS license WITH (UPDLOCK, HOLDLOCK)
                JOIN dbo.Companies AS company ON company.LicenseID = license.LicenseID
                WHERE company.CompanyID = @company);
            UPDATE dbo.CompanyDevices SET SlotState = N'Used', LastSeenAt = SYSUTCDATETIME()
            WHERE DeviceID = @device
              AND (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = @company AND {LicenseSlots.CountedSql}) < @max;
            SELECT @@ROWCOUNT;
            """,
            connection,
            transaction);
        claim.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
        claim.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        var claimed = Convert.ToInt32(await claim.ExecuteScalarAsync(cancellationToken)) > 0;
        await transaction.CommitAsync(cancellationToken);
        return (claimed, companyId, name);
    }

    /// <summary>
    /// يطابق أجهزة الترخيص مع مركز الشركة: المفصول والملغى ربطه لا يُحسبان، والمعاد تشغيله يُحسب.
    /// «فصل» يُكتب على المركز من أي جهاز (حتى حاسوب فرع لا يصل المنصّة)، فالمركز هو المرجع.
    /// تعذّر المركز ← تبقى الحالة المحفوظة. ترجع true إن تغيّر شيء.
    /// </summary>
    public async Task<bool> SyncSlotsAsync(Guid companyId, CancellationToken cancellationToken, bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && SlotsSyncedAt.TryGetValue(companyId, out var last) && now - last < SyncEvery) return false;
        SlotsSyncedAt[companyId] = now;
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(SyncTimeout);
        try
        {
            var company = await ForCompanyAsync(companyId, limited.Token);
            var devices = new List<(Guid DeviceId, string State)>();
            await using var connection = await platform.OpenAsync(limited.Token);
            await using (var read = new SqlCommand("SELECT DeviceID, SlotState FROM dbo.CompanyDevices WHERE CompanyID = @company AND IsActive = 1;", connection))
            {
                read.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
                await using var reader = await read.ExecuteReaderAsync(limited.Token);
                while (await reader.ReadAsync(limited.Token)) devices.Add((reader.GetGuid(0), reader.GetString(1)));
            }

            var central = await CentralSlotsAsync(company, limited.Token);
            var changed = false;
            foreach (var (deviceId, state) in devices)
            {
                var next = LicenseSlots.Next(state, central.GetValueOrDefault(deviceId) ?? new CentralSlotFacts(null, null, false, false));
                if (next == state) continue;
                await using var update = new SqlCommand(
                    "UPDATE dbo.CompanyDevices SET SlotState = @next WHERE DeviceID = @device AND SlotState = @state;",
                    connection);
                update.Parameters.Add("@next", SqlDbType.NVarChar, 20).Value = next;
                update.Parameters.Add("@state", SqlDbType.NVarChar, 20).Value = state;
                update.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
                changed |= await update.ExecuteNonQueryAsync(limited.Token) > 0;
            }

            return changed;
        }
        catch (Exception exception) when (exception is SqlException or PlatformException or CentralHostException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    private static async Task<Dictionary<Guid, CentralSlotFacts>> CentralSlotsAsync(CompanyCentral company, CancellationToken cancellationToken)
    {
        var facts = new Dictionary<Guid, CentralSlotFacts>();
        await using var central = new SqlConnection(company.Central.BuildConnectionString(company.Central.DatabaseName));
        await central.OpenAsync(cancellationToken);
        var hasLogin = false;
        await using (var check = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.CentralMobileDevices', N'LastLoginAt') IS NULL THEN 0 ELSE 1 END;", central))
        {
            hasLogin = Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) == 1;
        }

        await using var command = new SqlCommand(
            $"""
            SELECT DeviceID FROM dbo.Devices;
            SELECT DeviceID, IsActive, {(hasLogin ? "CASE WHEN LastLoginAt IS NULL THEN 0 ELSE 1 END" : "1")} FROM dbo.CentralMobileDevices;
            SELECT DeviceID, Status FROM dbo.CentralPosRegistry WHERE DeviceID IS NOT NULL;
            """,
            central);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            facts[reader.GetGuid(0)] = new CentralSlotFacts(null, null, true, true);
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            facts[reader.GetGuid(0)] = new CentralSlotFacts(null, reader.GetBoolean(1), reader.GetInt32(2) == 1, true);
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var known = facts.GetValueOrDefault(reader.GetGuid(0)) ?? new CentralSlotFacts(null, null, true, true);
            facts[reader.GetGuid(0)] = known with { RegistryStatus = reader.GetString(1) };
        }

        return facts;
    }

    /// <summary>
    /// بعد ربط الموبايل على مركز شركته: يُسجَّل في المنصّة ليعرف الموقع مركزه، ولا يُحسب من الحد
    /// حتى يدخل عليه موظف (ClaimSlotAsync).
    /// </summary>
    public async Task RegisterPhoneAsync(CompanyCentral company, HostDevice device, string? address, CancellationToken cancellationToken, string kind = "Phone")
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using (var command = new SqlCommand(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.CompanyDevices WHERE DeviceID = @device)
                INSERT INTO dbo.CompanyDevices (DeviceID, CompanyID, BranchID, Kind, PosNumber, Name, LastSeenAt, LastSeenIp, SlotState)
                VALUES (@device, @company, @branch, @kind, @pos, @name, SYSUTCDATETIME(), @address, N'Pending');
            ELSE
                -- عاد إلى نقطته السابقة (FollowerRelink): ما كان ملغى يُحسب من جديد عند أول دخول.
                UPDATE dbo.CompanyDevices
                SET IsActive = 1, LastSeenAt = SYSUTCDATETIME(), LastSeenIp = @address,
                    SlotState = CASE WHEN IsActive = 1 AND SlotState = N'Used' THEN SlotState ELSE N'Pending' END
                WHERE DeviceID = @device AND CompanyID = @company;
            IF NOT EXISTS (SELECT 1 FROM dbo.CompanyBranches WHERE CompanyID = @company AND BranchID = @branch)
                INSERT INTO dbo.CompanyBranches (CompanyID, BranchID, Name) VALUES (@company, @branch, @branchName);
            """,
            connection))
        {
            command.Parameters.Add("@kind", SqlDbType.NVarChar, 20).Value = kind == "Computer" ? "Computer" : "Phone";
            command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = device.DeviceId;
            command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = company.CompanyId;
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = device.BranchId;
            command.Parameters.Add("@pos", SqlDbType.Int).Value = device.PosNumber;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = Clip(device.DeviceName, 150) ?? "موبايل";
            command.Parameters.Add("@branchName", SqlDbType.NVarChar, 200).Value = Clip(device.BranchName, 200) ?? "فرع";
            command.Parameters.Add("@address", SqlDbType.NVarChar, 64).Value = (object?)Clip(address, 64) ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await VendorService.LogAsync(connection, null, company.CompanyId, kind == "Computer" ? "ComputerRegistered" : "PhoneRegistered", $"{device.DeviceName} — {device.BranchName}", address, cancellationToken);
        DeviceCache.TryRemove(device.DeviceId, out _);
    }

    /// <summary>نقطة تابعة أُلغي ربطها: لا تُحسب بعد الآن من حد أجهزة الترخيص.</summary>
    public async Task DeactivateDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("UPDATE dbo.CompanyDevices SET IsActive = 0 WHERE DeviceID = @device;", connection);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        await command.ExecuteNonQueryAsync(cancellationToken);
        DeviceCache.TryRemove(deviceId, out _);
    }

    /// <summary>
    /// حاسوب غير مسجّل في المنصّة يسأل عن ترخيصه: إن كان نقطة بيع فعّالة في مركز شركة مفعّلة (ترخيص مركزي)،
    /// يُسجَّل تلقائياً ضمن حد الأجهزة والفروع. هكذا تُسجَّل نقاط الشركة التي أُعدّت بعد التفعيل، وكل حاسوب ينضم لاحقاً.
    /// null = ليس نقطة فعّالة في مركز شركة مفعّلة. الحد ممتلئ ← استثناء 409.
    /// </summary>
    public async Task<Guid?> RegisterComputerFromCentralAsync(Guid businessId, Guid deviceId, string? address, CancellationToken cancellationToken)
    {
        if (businessId == Guid.Empty || deviceId == Guid.Empty) return null;
        await using var connection = await platform.OpenAsync(cancellationToken);
        var (company, problem) = await ReadAsync(
            connection,
            """
            SELECT TOP (1) company.CompanyID, company.Name, license.Kind, license.MaxDevices, license.ExpiresAt, license.SuspendedAt,
                   license.CentralServer, license.CentralPort, license.CentralDatabase, license.CentralUser, license.CentralPasswordProtected,
                   CAST(1 AS bit)
            FROM dbo.Companies AS company
            JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
            WHERE company.BusinessID = @key AND license.Kind = N'Central'
            ORDER BY company.CreatedAt DESC;
            """,
            command => command.Parameters.Add("@key", SqlDbType.UniqueIdentifier).Value = businessId,
            cancellationToken);
        if (company is null || problem is not null) return null;

        Guid branchId;
        int posNumber;
        string posName, branchName;
        try
        {
            await using var central = new SqlConnection(company.Central.BuildConnectionString(company.Central.DatabaseName));
            await central.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT TOP (1) pos.BranchID, pos.PosNumber, pos.PosName, branch.BranchName
                FROM dbo.CentralPosRegistry AS pos
                JOIN dbo.Branches AS branch ON branch.BranchID = pos.BranchID
                WHERE pos.DeviceID = @device AND pos.Status = N'Active'
                  AND branch.BusinessID = @business AND branch.IsActive = 1
                  AND (OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NULL
                       OR pos.DeviceID NOT IN (SELECT DeviceID FROM dbo.CentralMobileDevices));
                """,
                central);
            command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            branchId = reader.GetGuid(0);
            posNumber = reader.GetInt32(1);
            posName = reader.GetString(2);
            branchName = reader.GetString(3);
        }
        catch (SqlException)
        {
            throw new PlatformException("تعذر الوصول إلى مركز الشركة للتحقق من هذا الحاسوب. أعد المحاولة لاحقاً.", StatusCodes.Status503ServiceUnavailable);
        }

        await SyncSlotsAsync(company.CompanyId, cancellationToken);
        int maxBranches, usedDevices, usedBranches;
        bool knownBranch;
        await using (var counts = new SqlCommand(
            $"""
            SELECT license.MaxBranches,
                   (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = @company AND {LicenseSlots.CountedSql}),
                   (SELECT COUNT(*) FROM dbo.CompanyBranches WHERE CompanyID = @company),
                   CASE WHEN EXISTS (SELECT 1 FROM dbo.CompanyBranches WHERE CompanyID = @company AND BranchID = @branch) THEN 1 ELSE 0 END
            FROM dbo.Companies AS company
            JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
            WHERE company.CompanyID = @company;
            """,
            connection))
        {
            counts.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = company.CompanyId;
            counts.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
            await using var reader = await counts.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            maxBranches = reader.GetInt32(0);
            usedDevices = reader.GetInt32(1);
            usedBranches = reader.GetInt32(2);
            knownBranch = reader.GetInt32(3) == 1;
        }

        if (usedDevices >= company.MaxDevices || (!knownBranch && usedBranches >= maxBranches))
        {
            await VendorService.LogAsync(connection, null, company.CompanyId, "LimitReached", $"{posName} — {branchName}", address, cancellationToken);
            throw new PlatformException(usedDevices >= company.MaxDevices ? DeviceLimitReached : LimitReached, StatusCodes.Status409Conflict);
        }

        await using (var insert = new SqlCommand(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.CompanyDevices WHERE DeviceID = @device)
                INSERT INTO dbo.CompanyDevices (DeviceID, CompanyID, BranchID, Kind, PosNumber, Name, LastSeenAt, LastSeenIp)
                VALUES (@device, @company, @branch, N'Computer', @pos, @name, SYSUTCDATETIME(), @address);
            IF NOT EXISTS (SELECT 1 FROM dbo.CompanyBranches WHERE CompanyID = @company AND BranchID = @branch)
                INSERT INTO dbo.CompanyBranches (CompanyID, BranchID, Name) VALUES (@company, @branch, @branchName);
            """,
            connection))
        {
            insert.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
            insert.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = company.CompanyId;
            insert.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
            insert.Parameters.Add("@pos", SqlDbType.Int).Value = posNumber;
            insert.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = Clip(posName, 150) ?? $"نقطة {posNumber}";
            insert.Parameters.Add("@branchName", SqlDbType.NVarChar, 200).Value = Clip(branchName, 200) ?? "فرع";
            insert.Parameters.Add("@address", SqlDbType.NVarChar, 64).Value = (object?)Clip(address, 64) ?? DBNull.Value;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await VendorService.LogAsync(connection, null, company.CompanyId, "ComputerRegistered", $"{posName} — {branchName}", address, cancellationToken);
        DeviceCache.TryRemove(deviceId, out _);
        return company.CompanyId;
    }

    private async Task<(CompanyCentral? Company, string? Problem)> ReadAsync(
        SqlConnection connection,
        string sql,
        Action<SqlCommand> bind,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection);
        bind(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (null, null);

        var kind = reader.GetString(2);
        DateOnly? expires = reader.IsDBNull(4) ? null : DateOnly.FromDateTime(reader.GetDateTime(4));
        var suspended = !reader.IsDBNull(5);
        if (suspended || (expires is DateOnly date && date < DateOnly.FromDateTime(DateTime.UtcNow))) 
        {
            var database = reader.IsDBNull(8) ? null : reader.GetString(8);
            return (null, CentralDatabase.IsCustomerName(database) ? CloudStopped : LicenseStopped);
        }
        if (!reader.GetBoolean(11)) return (null, DeviceStopped);
        if (kind != PlatformRules.KindCentral || reader.IsDBNull(6) || reader.IsDBNull(8)) return (null, NotCentral);

        string? password = null;
        if (!reader.IsDBNull(10))
        {
            try
            {
                password = protection.CreateProtector(VendorService.CentralPasswordPurpose).Unprotect(reader.GetString(10));
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return (null, "تعذر قراءة اتصال مركز الشركة من الترخيص. تواصل مع مزوّد الخدمة.");
            }
        }

        var central = new SqlEndpointSettings(
            DatabaseRole.Central,
            SqlEndpointSettings.Remote,
            reader.GetString(6),
            null,
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.GetString(8),
            SqlEndpointSettings.SqlLogin,
            reader.IsDBNull(9) ? null : reader.GetString(9),
            password,
            true,
            true);
        return (new CompanyCentral(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(3), central), null);
    }

    private static string? Clip(string? value, int max)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
