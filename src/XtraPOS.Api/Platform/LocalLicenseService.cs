using System.Data;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Setup;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Platform;

/// <summary>
/// موقع الترخيص: app.vellpos.com دائماً، أياً كان الموقع الذي ثُبّت منه برنامج الفرع (قد يكون موقع التجربة،
/// ولا تراخيص فيه). يُغيَّر فقط بإعداد صريح Platform:SiteOrigin لموقع معروف.
/// </summary>
public sealed record LicenseSite(string Origin)
{
    public static LicenseSite Resolve(string? configured) =>
        new(HostedSiteOrigins.KnownOrigin(configured) ?? HostedSiteOrigins.RealOrigin);

    /// <summary>
    /// ترخيص فُعِّل على العنوان السابق (app.xtrapos.uk) يتصل الآن بالعنوان الجديد؛ الخادم والقاعدة نفسهما.
    /// </summary>
    public static string Upgrade(string? stored) =>
        string.Equals(stored?.TrimEnd('/'), HostedSiteOrigins.LegacyRealOrigin, StringComparison.OrdinalIgnoreCase)
            ? HostedSiteOrigins.RealOrigin
            : stored ?? "";
}

public sealed record LocalLicenseView(
    bool Activated,
    bool Offline,
    string SiteOrigin,
    CompanyLicenseView? Company,
    string? Message);

/// <summary>الشركة والفرع والجهاز الذي يُفعَّل منه الترخيص.</summary>
public sealed record ActivationSource(Guid BusinessId, Guid BranchId, Guid DeviceId, string? BusinessName, string? BranchName, string? DeviceName);

public sealed class LocalLicenseFile
{
    public Guid CompanyId { get; set; }
    public string CompanyName { get; set; } = "";
    public string Kind { get; set; } = "";
    public string SiteOrigin { get; set; } = "";
    public string CompanyKeyProtected { get; set; } = "";
    public DateTime ActivatedAt { get; set; }

    /// <summary>آخر حالة ردّها الموقع (Active/Suspended/Expired/Revoked).</summary>
    public string? LastStatus { get; set; }

    public DateOnly? ExpiresAt { get; set; }

    /// <summary>آخر فحص ناجح على الموقع (UTC). بعد 7 أيام بلا فحص يتوقف البرنامج حتى يتصل.</summary>
    public DateTime? LastVerifiedAt { get; set; }

    /// <summary>الحاسوب الذي فُعِّل منه الترخيص (يُرسل مع بصمته ليوقّع الموقع حالته).</summary>
    public Guid? DeviceId { get; set; }
}

/// <summary>
/// المسار 2 على حاسوب الشركة: «ترخيص XtraPOS» في الإعدادات. المدير يُدخل الرمز مرة واحدة،
/// فيجمع الحاسوب الشركة وفروعها الفعالة ونقاطها من قاعدة المركز (قراءة فقط) ويرسلها للموقع.
/// مفتاح الشركة يُحفظ في App_Data/license.json مشفّراً (DataProtection لهذا الحاسوب).
/// </summary>
public sealed class LocalLicenseService(
    LicenseSite site,
    SyncEndpointStore endpoints,
    IHttpClientFactory httpClients,
    IDataProtectionProvider protection,
    LocalLicenseFileStore files,
    LicenseGateMonitor gate,
    LocalPosSessionStore sessions,
    XtraPOS.Api.Devices.LocalDeviceRecovery recovery,
    ILogger<LocalLicenseService> logger)
{
    public const string HttpClientName = "XtraPOSPlatform";
    public const string KeyPurpose = "XtraPOS.License.CompanyKey.v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private IDataProtector Protector => protection.CreateProtector(KeyPurpose);

    public async Task<LocalLicenseView> StatusAsync(CancellationToken cancellationToken)
    {
        var file = await ReadFileAsync(cancellationToken);
        if (file is null) return new LocalLicenseView(false, false, site.Origin, null, null);
        try
        {
            var company = await PostAsync<CompanyLicenseView>(LicenseSite.Upgrade(file.SiteOrigin), "api/license/company", Auth(file), cancellationToken);
            await RecordAsync(file, company, cancellationToken);
            return new LocalLicenseView(true, false, LicenseSite.Upgrade(file.SiteOrigin), company, null);
        }
        catch (PlatformException exception) when (exception.Status == StatusCodes.Status503ServiceUnavailable)
        {
            return new LocalLicenseView(true, true, LicenseSite.Upgrade(file.SiteOrigin), Cached(file), exception.Message);
        }
        catch (PlatformException exception) when (exception.Status == StatusCodes.Status401Unauthorized)
        {
            await RecordRevokedAsync(file, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// فحص البوابة الدوري: يسأل الموقع عن حالة الترخيص ويحفظها في ملف الترخيص.
    /// تعذر الاتصال لا يغيّر شيئاً (تبدأ مهلة الأيام السبعة من آخر فحص ناجح).
    /// </summary>
    public async Task<LicenseRefreshOutcome> RefreshAsync(CancellationToken cancellationToken)
    {
        var file = await ReadFileAsync(cancellationToken);
        if (file is null) return await RefreshDeviceAsync(cancellationToken);
        CompanyAuthRequest auth;
        try
        {
            auth = Auth(file);
        }
        catch (PlatformException)
        {
            // مفتاح لا يُفك على هذا الحاسوب: البوابة ترفضه، ولا معنى لسؤال الموقع.
            return LicenseRefreshOutcome.Updated;
        }

        try
        {
            var company = await PostAsync<CompanyLicenseView>(LicenseSite.Upgrade(file.SiteOrigin), "api/license/company", auth, cancellationToken);
            await RecordAsync(file, company, cancellationToken);
            return LicenseRefreshOutcome.Updated;
        }
        catch (PlatformException exception) when (exception.Status == StatusCodes.Status401Unauthorized)
        {
            await RecordRevokedAsync(file, cancellationToken);
            return LicenseRefreshOutcome.Updated;
        }
        catch (PlatformException exception)
        {
            logger.LogWarning("License status check failed: {Message}", exception.Message);
            return LicenseRefreshOutcome.Offline;
        }
    }

    /// <summary>
    /// حاسوب بلا ملف ترخيص (جهاز قديم أو منضم لمركز شركة مفعّلة): الموقع يعرفه من سجل أجهزة الشركة ويوقّع حالته.
    /// </summary>
    private async Task<LicenseRefreshOutcome> RefreshDeviceAsync(CancellationToken cancellationToken)
    {
        if (!gate.SigningEnabled) return LicenseRefreshOutcome.NoLicense;
        var device = sessions.Read();
        if (device is null || device.DeviceId == Guid.Empty)
        {
            // بلا جلسة محفوظة: نفس طريق «فتح البرنامج على هذا الحاسوب» يعرف الجهاز من قاعدة الفرع.
            device = await recovery.TryIssueLocalBrowserSessionAsync(cancellationToken);
            if (device is not null) sessions.Save(device);
        }

        if (device is null || device.DeviceId == Guid.Empty) return LicenseRefreshOutcome.NoLicense;

        try
        {
            var view = await PostAsync<DeviceLicenseView>(site.Origin, "api/license/device", new DeviceStatusRequest(device.DeviceId, MachineFingerprint.Current, device.BusinessId), cancellationToken);
            await RecordSignedAsync(view.Signed, view.CompanyName, cancellationToken);
            return LicenseRefreshOutcome.Updated;
        }
        catch (PlatformException exception) when (exception.Status is StatusCodes.Status404NotFound or StatusCodes.Status409Conflict)
        {
            // غير مسجّل أو حد الأجهزة ممتلئ: لا حالة موقّعة، فتبقى البوابة مغلقة.
            return LicenseRefreshOutcome.Updated;
        }
        catch (PlatformException exception)
        {
            logger.LogWarning("Device license check failed: {Message}", exception.Message);
            return LicenseRefreshOutcome.Offline;
        }
    }

    private async Task RecordSignedAsync(SignedLicenseStatus? signed, string? companyName, CancellationToken cancellationToken)
    {
        if (signed is null) return;
        await files.WriteStatusAsync(new LicenseStatusFile { Payload = signed.Payload, Signature = signed.Signature, CompanyName = companyName }, cancellationToken);
        await gate.ReloadAsync(cancellationToken);
    }

    private async Task RecordAsync(LocalLicenseFile file, CompanyLicenseView company, CancellationToken cancellationToken)
    {
        await RecordSignedAsync(company.Signed, company.CompanyName, cancellationToken);
        file.LastStatus = company.Status;
        file.ExpiresAt = company.ExpiresAt;
        file.LastVerifiedAt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(company.CompanyName)) file.CompanyName = company.CompanyName;
        await WriteFileAsync(file, cancellationToken);
    }

    private async Task RecordRevokedAsync(LocalLicenseFile file, CancellationToken cancellationToken)
    {
        file.LastStatus = LicenseGateRules.SiteStatusRevoked;
        await WriteFileAsync(file, cancellationToken);
    }

    public async Task<LicensePreview> PreviewAsync(string? code, CancellationToken cancellationToken) =>
        await PostAsync<LicensePreview>(site.Origin, "api/license/check", new LicenseCodeRequest(code), cancellationToken);

    public Task<LocalLicenseView> ActivateAsync(string? code, PosDeviceContext device, CurrentUserResponse user, CancellationToken cancellationToken) =>
        ActivateCoreAsync(
            code,
            new ActivationSource(device.BusinessId, device.BranchId, device.DeviceId, user.BusinessName, user.BranchName, user.DeviceName),
            cancellationToken);

    /// <summary>
    /// شركة جديدة: بعد اكتمال الإعداد على هذا الحاسوب (عبر برنامج الفرع) يُفعَّل الرمز نفسه الذي بدأ به الإعداد،
    /// فتُسجَّل الشركة وفرعها الأول وهذا الحاسوب على الموقع.
    /// </summary>
    public Task<LocalLicenseView> ActivateAfterSetupAsync(string code, DeviceRegistrationResponse device, CancellationToken cancellationToken) =>
        ActivateCoreAsync(
            code,
            new ActivationSource(device.BusinessId, device.BranchId, device.DeviceId, device.BusinessName, device.BranchName, device.DeviceName),
            cancellationToken);

    private async Task<LocalLicenseView> ActivateCoreAsync(string? code, ActivationSource device, CancellationToken cancellationToken)
    {
        if (await ReadFileAsync(cancellationToken) is not null)
        {
            throw new PlatformException("هذا الحاسوب مفعّل بترخيص من قبل.", StatusCodes.Status409Conflict);
        }

        var request = await BuildRequestAsync(code, device, cancellationToken);
        var result = await PostAsync<ActivationResult>(site.Origin, "api/license/activate", request, cancellationToken);
        var file = new LocalLicenseFile
        {
            CompanyId = result.Company.CompanyId,
            CompanyName = result.Company.CompanyName,
            Kind = result.Company.Kind,
            SiteOrigin = site.Origin,
            CompanyKeyProtected = ProtectKey(Protector, result.CompanyKey),
            DeviceId = device.DeviceId,
            ActivatedAt = DateTime.UtcNow,
            LastStatus = result.Company.Status,
            ExpiresAt = result.Company.ExpiresAt,
            LastVerifiedAt = DateTime.UtcNow,
        };
        await WriteFileAsync(file, cancellationToken);
        await RecordSignedAsync(result.Company.Signed, result.Company.CompanyName, cancellationToken);
        logger.LogInformation("License activated for company {Company}.", result.Company.CompanyId);
        return new LocalLicenseView(true, false, site.Origin, result.Company, null);
    }

    public async Task<LocalLicenseView> RenewJoinCodeAsync(CancellationToken cancellationToken)
    {
        var file = await ReadFileAsync(cancellationToken)
            ?? throw new PlatformException("هذا الحاسوب غير مفعّل بترخيص.", StatusCodes.Status409Conflict);
        var company = await PostAsync<CompanyLicenseView>(LicenseSite.Upgrade(file.SiteOrigin), "api/license/company/renew-join-code", Auth(file), cancellationToken);
        return new LocalLicenseView(true, false, LicenseSite.Upgrade(file.SiteOrigin), company, null);
    }

    /// <summary>«إضافة موبايل جديد» في «أجهزة الشركة»: تذكرة QR من موقع الترخيص بمفتاح الشركة.</summary>
    public async Task<DeviceLinkQr> LinkQrAsync(CancellationToken cancellationToken)
    {
        var file = await ReadFileAsync(cancellationToken)
            ?? throw new PlatformException("فعّل ترخيص VellPOS على هذا الحاسوب أولاً، ثم أضف الموبايلات.", StatusCodes.Status409Conflict);
        return await PostAsync<DeviceLinkQr>(LicenseSite.Upgrade(file.SiteOrigin), "api/license/company/link-qr", Auth(file), cancellationToken);
    }

    /// <summary>الشركة من قاعدة المركز (إن كان الحاسوب مربوطاً بمركز)، وإلا فهذا الفرع وهذا الجهاز فقط.</summary>
    private async Task<ActivationRequest> BuildRequestAsync(string? code, ActivationSource device, CancellationToken cancellationToken)
    {
        SqlEndpointSettings? central = null;
        try
        {
            central = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Central settings could not be read for license activation.");
        }

        if (central is null || string.IsNullOrEmpty(central.DatabaseName))
        {
            return new ActivationRequest(
                code,
                device.BusinessId,
                device.BusinessName,
                null,
                null,
                null,
                device.DeviceId,
                [new ActivationBranch(device.BranchId, device.BranchName)],
                [new ActivationDevice(device.DeviceId, device.BranchId, "Computer", null, device.DeviceName)],
                MachineFingerprint.Current);
        }

        var branches = new List<ActivationBranch>();
        var devices = new List<ActivationDevice>();
        var businessName = device.BusinessName;
        try
        {
            await using var connection = new SqlConnection(central.BuildConnectionString(central.DatabaseName));
            await connection.OpenAsync(cancellationToken);
            await using (var business = new SqlCommand("SELECT BusinessName FROM dbo.Businesses WHERE BusinessID = @business;", connection))
            {
                business.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = device.BusinessId;
                if (await business.ExecuteScalarAsync(cancellationToken) is string name && !string.IsNullOrWhiteSpace(name))
                {
                    businessName = name;
                }
            }

            await using (var command = new SqlCommand(
                "SELECT BranchID, BranchName FROM dbo.Branches WHERE BusinessID = @business AND IsActive = 1;",
                connection))
            {
                command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = device.BusinessId;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    branches.Add(new ActivationBranch(reader.GetGuid(0), reader.GetString(1)));
                }
            }

            // الحواسيب: نقاط البيع الفعالة في سجل النقاط المركزي. الموبايل: الأجهزة التابعة الفعالة (ترحيل 048).
            await using (var command = new SqlCommand(
                """
                SELECT pos.DeviceID, pos.BranchID, N'Computer', pos.PosNumber, pos.PosName
                FROM dbo.CentralPosRegistry AS pos
                JOIN dbo.Branches AS branch ON branch.BranchID = pos.BranchID
                WHERE pos.Status = N'Active' AND pos.DeviceID IS NOT NULL
                  AND branch.BusinessID = @business AND branch.IsActive = 1
                  AND (OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NULL
                       OR pos.DeviceID NOT IN (SELECT DeviceID FROM dbo.CentralMobileDevices));
                """,
                connection))
            {
                command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = device.BusinessId;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    devices.Add(new ActivationDevice(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
                }
            }

            await using (var exists = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NULL THEN 0 ELSE 1 END;", connection))
            {
                if (Convert.ToInt32(await exists.ExecuteScalarAsync(cancellationToken)) == 1)
                {
                    await using var command = new SqlCommand(
                        """
                        SELECT mobile.DeviceID, mobile.BranchID, N'Phone', mobile.PosNumber, mobile.DeviceName
                        FROM dbo.CentralMobileDevices AS mobile
                        JOIN dbo.Branches AS branch ON branch.BranchID = mobile.BranchID
                        WHERE mobile.IsActive = 1 AND mobile.BusinessID = @business AND branch.IsActive = 1;
                        """,
                        connection);
                    command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = device.BusinessId;
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        devices.Add(new ActivationDevice(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
                    }
                }
            }
        }
        catch (SqlException exception)
        {
            throw new PlatformException("تعذر قراءة الشركة من قاعدة المركز: " + SqlEndpointSettings.DescribeConnectionFailure(exception), StatusCodes.Status503ServiceUnavailable);
        }

        if (branches.All(branch => branch.BranchId != device.BranchId))
        {
            branches.Add(new ActivationBranch(device.BranchId, device.BranchName));
        }

        if (devices.All(item => item.DeviceId != device.DeviceId))
        {
            devices.Add(new ActivationDevice(device.DeviceId, device.BranchId, "Computer", null, device.DeviceName));
        }

        var server = string.IsNullOrWhiteSpace(central.InstanceName) ? central.Server : $"{central.Server}\\{central.InstanceName}";
        return new ActivationRequest(code, device.BusinessId, businessName, server, central.Port, central.DatabaseName, device.DeviceId, branches, devices, MachineFingerprint.Current);
    }

    private async Task<T> PostAsync<T>(string origin, string path, object body, CancellationToken cancellationToken)
    {
        var client = httpClients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(30);
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync(new Uri(new Uri(origin.TrimEnd('/') + "/"), path), body, Json, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "License site {Origin} is not reachable.", origin);
            throw new PlatformException("تعذر الوصول إلى موقع الترخيص. تأكد من الإنترنت ثم أعد المحاولة.", StatusCodes.Status503ServiceUnavailable);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                    ?? throw new PlatformException("رد غير متوقع من موقع الترخيص.", StatusCodes.Status502BadGateway);
            }

            string? message = null;
            try
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("message", out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    message = value.GetString();
                }
            }
            catch (JsonException)
            {
                message = null;
            }

            var status = (int)response.StatusCode;
            throw new PlatformException(
                string.IsNullOrWhiteSpace(message) ? RefusedMessage(origin, status) : message,
                status >= 500 ? StatusCodes.Status503ServiceUnavailable : status);
        }
    }

    /// <summary>رد بلا رسالة: اسم الموقع ورقم الرد، ليتضح السبب (موقع قديم، أو ليس موقع الترخيص).</summary>
    public static string RefusedMessage(string origin, int status)
    {
        var host = Uri.TryCreate(origin, UriKind.Absolute, out var uri) ? uri.Host : origin;
        return status == StatusCodes.Status404NotFound
            ? $"موقع الترخيص {host} لا يعرف هذا الطلب (404). قد يكون الموقع بنسخة قديمة."
            : $"رفض موقع الترخيص {host} الطلب ({status}).";
    }

    private CompanyAuthRequest Auth(LocalLicenseFile file)
    {
        if (!TryUnprotectKey(Protector, file.CompanyKeyProtected, out var key))
        {
            throw new PlatformException("ملف الترخيص على هذا الحاسوب غير صالح.", StatusCodes.Status409Conflict);
        }

        var deviceId = file.DeviceId ?? sessions.Read()?.DeviceId;
        return new CompanyAuthRequest(file.CompanyId, key, deviceId, MachineFingerprint.Current);
    }

    private const string DpapiPrefix = "dpapi:";
    private static readonly byte[] DpapiEntropy = System.Text.Encoding.UTF8.GetBytes("VellPOS.License.CompanyKey.v1");

    /// <summary>
    /// مفتاح الشركة مشفّر مرتين: DataProtection، ثم على ويندوز DPAPI لهذا الحاسوب (LocalMachine).
    /// نسخ الملف ومجلد المفاتيح إلى حاسوب آخر لا يكفي لفكّه.
    /// </summary>
    public static string ProtectKey(IDataProtector protector, string key)
    {
        var protectedKey = protector.Protect(key);
        if (!OperatingSystem.IsWindows()) return protectedKey;
        var bound = System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes(protectedKey), DpapiEntropy, System.Security.Cryptography.DataProtectionScope.LocalMachine);
        return DpapiPrefix + Convert.ToBase64String(bound);
    }

    public static bool TryUnprotectKey(IDataProtector protector, string value, out string key)
    {
        key = "";
        try
        {
            var inner = value;
            if (value.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows()) return false;
                inner = System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                    Convert.FromBase64String(value[DpapiPrefix.Length..]), DpapiEntropy, System.Security.Cryptography.DataProtectionScope.LocalMachine));
            }

            key = protector.Unprotect(inner);
            return true;
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return false;
        }
    }

    private static CompanyLicenseView Cached(LocalLicenseFile file) =>
        new(file.CompanyId, file.CompanyName, file.Kind, "", 0, 0, 0, 0, null, file.ActivatedAt, null);

    private Task<LocalLicenseFile?> ReadFileAsync(CancellationToken cancellationToken) => files.ReadAsync(cancellationToken);

    private async Task WriteFileAsync(LocalLicenseFile file, CancellationToken cancellationToken)
    {
        await files.WriteAsync(file, cancellationToken);
        await gate.ReloadAsync(cancellationToken);
    }
}
