using System.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// نقاط خادم المركز (الملاحظة 21):
/// - الإعداد الأول: عنوان خادم SQL ومنفذه واسم قاعدة المركز وحسابها والعنوان العام. يحميه رمز إعداد لمرة واحدة
///   (يطبعه سكربت التفعيل)، وتغييره لاحقاً بدخول مدير من المركز.
/// - ربط الموبايل: دخول مدير ← الفرع الأصيل ← رقم نقطة جديد واسم جديد. بلا نسخ.
/// - دخول الموظف على الموبايل، ثم الجرد والنواقص على المركز مباشرة عبر نفس نقاط /api/inventory و/api/shortages.
/// </summary>
public static partial class CentralHostEndpoints
{
    /// <param name="centralHostOnly">
    /// true: خادم مركز مستقل (بلا قاعدة فرع، وله شاشة إعداد القاعدة).
    /// false: داخل الموقع العام app.vellpos.com؛ قاعدة المركز هي التي رُبط بها الموقع في معالج الإعداد.
    /// </param>
    public static void MapCentralHostEndpoints(this WebApplication app, bool centralHostOnly)
    {
        var group = app.MapGroup("/api/central-host");
        if (centralHostOnly)
        {
            // الواجهة تسأل /api/setup/status أولاً: هنا تعرف أنها على خادم المركز.
            app.MapGet("/api/setup/status", () => Results.Ok(new { status = "CentralHost" }));
            group.MapPost("/setup", SetupAsync);
        }

        group.MapGet("/status", StatusAsync);
        group.MapPost("/company", CompanyAsync);
        group.MapPost("/company/manual", ManualCentralAsync);
        group.MapPost("/pairing", PairAsync);
        group.MapPost("/pairing/link", PairByLinkAsync);
        group.MapPost("/devices", RegisterAsync);
        group.MapPost("/counter-database", CounterDatabaseAsync);
        group.MapGet("/devices/current", CurrentDeviceAsync);
        group.MapPost("/devices/restore", RestoreDeviceAsync);
        group.MapPost("/devices/current/release", ReleaseCurrentDeviceAsync);
        group.MapPost("/devices/current/install-ticket", InstallTicketAsync);
        group.MapPost("/install/{code}", RedeemInstallTicket);
        group.MapGet("/install/{code}/app.webmanifest", InstallManifest);
        group.MapPost("/auth/login", LoginAsync);
        MapStaffPhoneEntry(group);
        group.MapGet("/auth/me", MeAsync);
        group.MapPost("/auth/logout", LogoutAsync);
        group.MapPost("/passkey/register/options", PasskeyRegisterOptionsAsync);
        group.MapPost("/passkey/register", PasskeyRegisterAsync);
        group.MapPost("/passkey/login/options", PasskeyLoginOptionsAsync);
        group.MapPost("/passkey/login", PasskeyLoginAsync);
    }

    private static async Task<IResult> StatusAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken)
    {
        SqlEndpointSettings? central;
        try
        {
            central = await identity.ReadSettingsAsync(cancellationToken);
        }
        catch (Exception)
        {
            central = null;
        }

        var settings = http.RequestServices.GetService<CentralHostSettingsStore>();
        return Results.Ok(new
        {
            mode = settings is null ? "PublicSite" : CentralHostMode.ModeName,
            // الموقع العام مع منصّة: المركز من شركة الجهاز، فالموقع جاهز لربط الموبايل برمز الشركة.
            configured = central is not null || identity.RequiresJoinCode,
            companyJoin = identity.RequiresJoinCode,
            staffEntry = StaffEntryAvailable(http),
            publicOrigin = settings is null
                ? CentralHostRules.NormalizeOrigin($"{http.Request.Scheme}://{http.Request.Host}")
                : await settings.ReadPublicOriginAsync(cancellationToken),
            databaseName = central?.DatabaseName,
            setupTokenPending = settings?.HasToken ?? false,
        });
    }

    public sealed class CompanyBody
    {
        public string? JoinCode { get; set; }
    }

    /// <summary>موبايل جديد: رمز الشركة (أو QR) ← اسم الشركة، قبل دخول المدير. حد للمحاولات الخاطئة.</summary>
    private static async Task<IResult> CompanyAsync(
        CompanyBody? body,
        HttpContext http,
        CentralHostThrottle throttle,
        CancellationToken cancellationToken)
    {
        // خادم مركز مستقل لا يسجّل المنصّة: تُقرأ من الخدمات بدل معامل (فلا يُفهم المعامل كجسم الطلب).
        var companies = http.RequestServices.GetService<XtraPOS.Api.Platform.CompanyCentralResolver>();
        if (companies is not { Enabled: true }) return Problem("ربط الموبايل برمز الشركة غير متاح على هذا الموقع.", StatusCodes.Status404NotFound);
        var key = CentralHostThrottle.Key("join-code", http.Connection.RemoteIpAddress?.ToString());
        var now = DateTime.UtcNow;
        if (throttle.IsBlocked(key, now)) return Problem(AuthService.LockedMessage, StatusCodes.Status429TooManyRequests);
        return await GuardAsync(async () =>
        {
            try
            {
                var company = await companies.ForJoinCodeAsync(body?.JoinCode, cancellationToken);
                throttle.Succeed(key);
                return Results.Ok(new { companyName = company.CompanyName });
            }
            catch (CentralHostException exception) when (exception.Status == StatusCodes.Status404NotFound)
            {
                throttle.Fail(key, now);
                throw;
            }
        });
    }

    public sealed class ManualCentralBody
    {
        public string? Server { get; set; }
        public int? Port { get; set; }
        public string? DatabaseName { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
    }

    /// <summary>
    /// «فرع تابع» بإدخال المركز يدوياً: يُتحقق من الاتصال بحساب SQL المدخل، ثم تُعرف الشركة من الترخيص المركزي
    /// الذي يحدد نفس الخادم والقاعدة. الرد تذكرة قصيرة (XT-) تُستعمل مكان رمز الشركة في الخطوات التالية.
    /// </summary>
    private static async Task<IResult> ManualCentralAsync(
        ManualCentralBody? body,
        HttpContext http,
        CentralHostThrottle throttle,
        CancellationToken cancellationToken)
    {
        var companies = http.RequestServices.GetService<XtraPOS.Api.Platform.CompanyCentralResolver>();
        if (companies is not { Enabled: true }) return Problem("إدخال المركز يدوياً غير متاح على هذا الموقع.", StatusCodes.Status404NotFound);
        var server = (body?.Server ?? "").Trim();
        var database = (body?.DatabaseName ?? "").Trim();
        var username = (body?.Username ?? "").Trim();
        if (server.Length == 0 || database.Length == 0 || username.Length == 0 || string.IsNullOrEmpty(body?.Password))
        {
            return Problem("أدخل عنوان خادم المركز واسم القاعدة وحساب SQL وكلمة المرور.");
        }

        if (body.Port is <= 0 or > 65535) return Problem("المنفذ غير صحيح.");
        if (!XtraPOS.Api.Platform.PlatformRules.IsSafeDatabaseName(database)) return Problem("اسم قاعدة المركز غير صالح.");
        var key = CentralHostThrottle.Key("manual-central:" + server, http.Connection.RemoteIpAddress?.ToString());
        var now = DateTime.UtcNow;
        if (throttle.IsBlocked(key, now)) return Problem(AuthService.LockedMessage, StatusCodes.Status429TooManyRequests);
        return await GuardAsync(async () =>
        {
            var entered = new SqlEndpointSettings(
                DatabaseRole.Central, SqlEndpointSettings.Remote, server, null, body.Port, database,
                SqlEndpointSettings.SqlLogin, username, body.Password, true, true);
            try
            {
                await using var connection = new SqlConnection(entered.BuildConnectionString(database));
                await connection.OpenAsync(cancellationToken);
                if (!await CentralHostIdentity.TableExistsAsync(connection, "dbo.CentralPosRegistry", cancellationToken))
                {
                    throttle.Fail(key, now);
                    return Problem("هذه القاعدة ليست قاعدة مركز VellPOS.");
                }
            }
            catch (SqlException)
            {
                throttle.Fail(key, now);
                return Problem("تعذر الاتصال بقاعدة المركز بهذه البيانات. تحقق من العنوان والمنفذ والحساب.", StatusCodes.Status400BadRequest);
            }

            var company = await companies.ForCentralAsync(server, body.Port, database, cancellationToken);
            throttle.Succeed(key);
            return Results.Ok(new
            {
                companyName = company.CompanyName,
                joinCode = XtraPOS.Api.Platform.CompanyCentralResolver.IssueFollowerTicket(company.CompanyId),
            });
        });
    }

    public sealed class SetupBody
    {
        public string? SetupToken { get; set; }
        public string? AdminUsername { get; set; }
        public string? AdminPassword { get; set; }
        public string? Server { get; set; }
        public int? Port { get; set; }
        public string? InstanceName { get; set; }
        public string? DatabaseName { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
        public bool? Encrypt { get; set; }
        public bool? TrustServerCertificate { get; set; }
        public string? PublicOrigin { get; set; }
    }

    private static async Task<IResult> SetupAsync(
        SetupBody? body,
        HttpContext http,
        CentralConnectionFileStore centrals,
        CentralHostSettingsStore settings,
        CentralHostIdentity identity,
        CentralMigrationRunner migrations,
        CentralHostThrottle throttle,
        ILogger<CentralHostMode> logger,
        CancellationToken cancellationToken)
    {
        if (body is null) return Problem("الطلب فارغ.");
        var now = DateTime.UtcNow;
        var throttleKey = CentralHostThrottle.Key("setup", http.Connection.RemoteIpAddress?.ToString());
        if (throttle.IsBlocked(throttleKey, now)) return Problem("محاولات كثيرة. انتظر 5 دقائق.", StatusCodes.Status429TooManyRequests);

        // من يملك حق الإعداد: رمز الإعداد من سكربت التفعيل، أو مدير مركز (System.Administer) إن كان الخادم مُعدّاً.
        var allowed = settings.TokenMatches(body.SetupToken);
        if (!allowed && await centrals.ReadAsync(cancellationToken) is not null
            && !string.IsNullOrWhiteSpace(body.AdminUsername) && !string.IsNullOrEmpty(body.AdminPassword))
        {
            try
            {
                await using var current = await identity.OpenAsync(cancellationToken);
                var admin = await identity.VerifyAsync(current, body.AdminUsername, body.AdminPassword, cancellationToken);
                allowed = admin is not null
                    && (await CentralHostIdentity.PermissionsAsync(current, admin.UserId, cancellationToken)).Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);
            }
            catch (CentralHostException)
            {
                // القاعدة الحالية لا تُفتح: يبقى رمز الإعداد هو الطريق.
            }
        }

        if (!allowed)
        {
            throttle.Fail(throttleKey, now);
            return Problem("رمز الإعداد أو بيانات مدير المركز غير صحيحة.", StatusCodes.Status401Unauthorized);
        }

        var server = body.Server?.Trim() ?? "";
        var database = body.DatabaseName?.Trim() ?? "";
        var username = body.Username?.Trim() ?? "";
        // الموقع ثابت (app.vellpos.com خلف nginx)، فالعنوان العام هو عنوان الطلب نفسه، إلا إذا أُرسل صراحة.
        var origin = CentralHostRules.NormalizeOrigin(
            string.IsNullOrWhiteSpace(body.PublicOrigin) ? $"{http.Request.Scheme}://{http.Request.Host}" : body.PublicOrigin);
        if (server.Length == 0) return Problem("يرجى إدخال عنوان خادم قاعدة البيانات.");
        if (body.Port is <= 0 or > 65535) return Problem("المنفذ غير صالح.");
        if (!CentralHostRules.IsAcceptableDatabaseName(database)) return Problem("اسم قاعدة المركز غير صالح.");
        if (username.Length == 0 || string.IsNullOrEmpty(body.Password)) return Problem("يرجى إدخال مستخدم قاعدة البيانات وكلمة مروره.");
        if (origin is null) return Problem("افتح الإعداد من عنوان الموقع الآمن، مثل https://app.vellpos.com");

        var endpoint = new SqlEndpointSettings(
            DatabaseRole.Central,
            SqlEndpointSettings.Remote,
            server,
            string.IsNullOrWhiteSpace(body.InstanceName) ? null : body.InstanceName.Trim(),
            body.Port,
            database,
            SqlEndpointSettings.SqlLogin,
            username,
            body.Password,
            body.Encrypt ?? true,
            body.TrustServerCertificate ?? true);

        try
        {
            await using (var test = new SqlConnection(endpoint.BuildConnectionString(database)))
            {
                await test.OpenAsync(cancellationToken);
                await using var check = new SqlCommand(
                    """
                    SELECT CASE
                        WHEN OBJECT_ID(N'dbo.Branches', N'U') IS NULL OR OBJECT_ID(N'dbo.Users', N'U') IS NULL
                          OR OBJECT_ID(N'dbo.BranchStockSnapshots', N'U') IS NULL OR OBJECT_ID(N'dbo.CentralPosRegistry', N'U') IS NULL
                          OR OBJECT_ID(N'dbo.SystemSettings', N'U') IS NULL THEN 0
                        WHEN NOT EXISTS (SELECT 1 FROM dbo.SystemSettings WHERE SettingKey = N'DatabaseRole' AND SettingValue = N'Central') THEN -1
                        ELSE 1 END;
                    """,
                    test);
                switch (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)))
                {
                    case -1: return Problem($"«{database}» قاعدة فرع، وليست قاعدة مركز.");
                    case 0: return Problem($"«{database}» ليست قاعدة مركز VellPOS (لا توجد جداول المركز).");
                }
            }

            // الترحيلات إضافية وآمنة للتكرار (048 يضيف جدول الموبايلات فقط).
            await migrations.ApplyAsync(endpoint.BuildConnectionString(database), cancellationToken);
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Central host setup could not open the database.");
            return Problem("تعذر الاتصال بقاعدة المركز: " + SqlEndpointSettings.DescribeConnectionFailure(exception));
        }

        await centrals.SaveAsync(endpoint, cancellationToken);
        await settings.SavePublicOriginAsync(origin, cancellationToken);
        settings.ConsumeToken();
        throttle.Succeed(throttleKey);
        logger.LogInformation("Central host configured for database {Database} at {Origin}.", database, origin);
        return Results.Ok(new { configured = true, publicOrigin = origin, databaseName = database });
    }

    public sealed class CredentialsBody
    {
        public string? Username { get; set; }
        public string? Password { get; set; }
    }

    /// <summary>دخول مدير لربط موبايل: يرجع الفروع والرقم التالي ورمز ربط لعشر دقائق.</summary>
    private static async Task<IResult> PairAsync(
        CredentialsBody? body,
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostPairings pairings,
        CentralHostThrottle throttle,
        CancellationToken cancellationToken)
    {
        var key = CentralHostThrottle.Key(body?.Username, http.Connection.RemoteIpAddress?.ToString());
        var now = DateTime.UtcNow;
        if (throttle.IsBlocked(key, now)) return Problem(AuthService.LockedMessage, StatusCodes.Status429TooManyRequests);
        return await GuardAsync(async () =>
        {
            var company = await identity.CurrentCompanyAsync(cancellationToken);
            if (identity.RequiresJoinCode && company is null) return Problem(JoinCodeFirst, StatusCodes.Status400BadRequest);
            await using var central = await identity.OpenAsync(cancellationToken);
            var user = await identity.VerifyAsync(central, body?.Username, body?.Password, cancellationToken);
            if (user is null)
            {
                throttle.Fail(key, now);
                return Problem(CentralHostIdentity.InvalidCredentials, StatusCodes.Status401Unauthorized);
            }

            throttle.Succeed(key);
            var permissions = await CentralHostIdentity.PermissionsAsync(central, user.UserId, cancellationToken);
            var admin = permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);
            if (!admin && !permissions.Contains(PermissionCodes.DevicesManageAll, StringComparer.Ordinal))
            {
                return Problem("ربط جهاز يحتاج مدير المركز (صلاحية إدارة الأجهزة).", StatusCodes.Status403Forbidden);
            }

            var branches = await CentralHostIdentity.BranchesForAsync(central, user.UserId, admin, cancellationToken);
            if (branches.Count == 0) return Problem("لا توجد فروع فعالة متاحة لهذا المدير.", StatusCodes.Status409Conflict);
            var nextPosNumber = await CentralHostIdentity.SuggestPosNumberAsync(central, cancellationToken);
            return Results.Ok(new
            {
                pairingToken = pairings.Issue(user.UserId, admin, company?.CompanyId),
                nextPosNumber,
                previous = FollowerRelink.View(await FollowerRelink.ListAsync(central, branches, user.UserId, false, cancellationToken)),
                branches = branches.Select(branch => new
                {
                    branchId = branch.BranchId,
                    branchName = branch.BranchName,
                    businessName = branch.BusinessDisplayName ?? branch.BusinessName,
                }),
            });
        });
    }

    /// <summary>
    /// QR ربط الجهاز (طلب المالك 14 ديسمبر 2026): صفحة البائع تُصدر تذكرة XQ- لشركة الترخيص (10 دقائق، جهاز واحد).
    /// الجهاز الذي يمسحها يرسلها في رأس رمز الشركة، فيأخذ رمز ربط كمدير المركز بلا اسم ولا كلمة مرور،
    /// ثم يختار المستخدم الفرع فقط. المسح الثاني للتذكرة نفسها يُرفض.
    /// </summary>
    private static async Task<IResult> PairByLinkAsync(
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostPairings pairings,
        CentralHostThrottle throttle,
        CancellationToken cancellationToken)
    {
        var ticket = http.Request.Headers[CentralHostIdentity.CompanyJoinHeader].ToString().Trim();
        var key = CentralHostThrottle.Key("link-qr", http.Connection.RemoteIpAddress?.ToString());
        var now = DateTime.UtcNow;
        if (throttle.IsBlocked(key, now)) return Problem(AuthService.LockedMessage, StatusCodes.Status429TooManyRequests);
        if (!identity.RequiresJoinCode || !XtraPOS.Api.Platform.CompanyCentralResolver.IsLinkTicket(ticket))
        {
            return Problem("رمز QR غير صالح.", StatusCodes.Status404NotFound);
        }

        if (!XtraPOS.Api.Platform.CompanyCentralResolver.ClaimLinkTicket(ticket))
        {
            throttle.Fail(key, now);
            return Problem(XtraPOS.Api.Platform.CompanyCentralResolver.LinkTicketExpired, StatusCodes.Status401Unauthorized);
        }

        throttle.Succeed(key);
        return await GuardAsync(async () =>
        {
            var company = await identity.CurrentCompanyAsync(cancellationToken);
            if (company is null) return Problem(JoinCodeFirst, StatusCodes.Status400BadRequest);
            await using var central = await identity.OpenAsync(cancellationToken);
            var branches = await CentralHostIdentity.BranchesForAsync(central, Guid.Empty, true, cancellationToken);
            if (branches.Count == 0) return Problem("لا توجد فروع فعالة في هذه الشركة.", StatusCodes.Status409Conflict);
            var nextPosNumber = await CentralHostIdentity.SuggestPosNumberAsync(central, cancellationToken);
            return Results.Ok(new
            {
                companyName = company.CompanyName,
                pairingToken = pairings.Issue(Guid.Empty, true, company.CompanyId),
                nextPosNumber,
                previous = FollowerRelink.View(await FollowerRelink.ListAsync(central, branches, Guid.Empty, false, cancellationToken)),
                branches = branches.Select(branch => new
                {
                    branchId = branch.BranchId,
                    branchName = branch.BranchName,
                    businessName = branch.BusinessDisplayName ?? branch.BusinessName,
                }),
            });
        });
    }

    public sealed class RegisterBody
    {
        public string? PairingToken { get; set; }
        public Guid BranchId { get; set; }
        public string? DeviceName { get; set; }
        public string? Platform { get; set; }
        /// <summary>«فرع تابع» على الحاسوب: رقم النقطة الذي اختاره المدير (فارغ = أول رقم متاح).</summary>
        public int? PosNumber { get; set; }
        /// <summary>النقطة السابقة التي يعود إليها هذا الجهاز برقمها واسمها (FollowerRelink)، بدل نقطة جديدة.</summary>
        public Guid? PreviousDeviceId { get; set; }
    }

    private static async Task<IResult> RegisterAsync(
        RegisterBody? body,
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostPairings pairings,
        CancellationToken cancellationToken)
    {
        var companies = http.RequestServices.GetService<XtraPOS.Api.Platform.CompanyCentralResolver>();
        var grant = pairings.Peek(body?.PairingToken);
        if (grant is null) return Problem("انتهت مهلة الربط. سجّل دخول المدير من جديد.", StatusCodes.Status401Unauthorized);
        var previous = body!.PreviousDeviceId;
        if (previous is null && body.BranchId == Guid.Empty) return Problem("يرجى اختيار الفرع الأصيل.");
        return await GuardAsync(async () =>
        {
            var company = await identity.CurrentCompanyAsync(cancellationToken);
            if (identity.RequiresJoinCode && company is null) return Problem(JoinCodeFirst, StatusCodes.Status400BadRequest);
            // رمز الربط صدر لمدير شركة بعينها: لا يُستعمل مع رمز شركة أخرى.
            if (grant.Value.CompanyId != company?.CompanyId) return Problem("انتهت مهلة الربط. سجّل دخول المدير من جديد.", StatusCodes.Status401Unauthorized);
            if (company is not null) await companies!.EnsureDeviceRoomAsync(company, cancellationToken, previous);
            await using var central = await identity.OpenAsync(cancellationToken);
            var branches = await CentralHostIdentity.BranchesForAsync(central, grant.Value.UserId, grant.Value.Admin, cancellationToken);
            var branch = branches.FirstOrDefault(item => item.BranchId == body.BranchId);
            if (previous is null && branch is null) return Problem("الفرع غير متاح لهذا المدير.", StatusCodes.Status403Forbidden);
            var platform = CentralHostRules.NormalizePlatform(body.Platform);
            if (grant.Value.PhoneOnly && platform is not ("Android" or "iOS")) return Problem("الربط برسالة واتساب للموبايل فقط.", StatusCodes.Status403Forbidden);
            var (device, token) = previous is Guid previousId
                ? await FollowerRelink.ReturnAsync(central, branches, previousId, grant.Value.UserId, grant.Value.PhoneOnly, platform, cancellationToken)
                : await CentralHostIdentity.RegisterAsync(
                    central, branch!, body.DeviceName, platform, grant.Value.UserId, cancellationToken, body.PosNumber);
            pairings.Consume(body.PairingToken);
            if (company is not null)
            {
                await companies!.RegisterPhoneAsync(
                    company, device, http.Connection.RemoteIpAddress?.ToString(), cancellationToken,
                    CentralHostRules.IsComputer(platform) ? "Computer" : "Phone");
            }

            FollowerDeviceCookie.Save(http, device.DeviceId, token);
            return Results.Ok(SessionView(device, token));
        });
    }

    public sealed class CounterDatabaseBody
    {
        public string? PairingToken { get; set; }
        public Guid BranchId { get; set; }
        public int? PosNumber { get; set; }
        public string? PosName { get; set; }
        public string? BranchAgentId { get; set; }
        public string? BranchInstance { get; set; }
        public string? BranchDatabaseName { get; set; }
    }

    /// <summary>
    /// «فرع تابع» ← «إنشاء قاعدة بيانات خاصة (جهاز مبيعات وفوترة)» (المالك 14 ديسمبر 2026):
    /// رمز الربط (دخول المدير أو QR) ← يُحجز رقم نقطة جديد للفرع المختار في سجل نقاط المركز، ثم يُرسل إعداد قاعدة
    /// فرع محلية إلى خدمة VellPOS على هذا الحاسوب: تنضم لنفس الفرع (بمعرّفه) كنقطة بيع جديدة (كاونتر جديد)،
    /// مربوطة بمركز الشركة الذي يحدده الموقع (لا المتصفح)، ومديرها من مدراء المركز. الرد سطور تقدم الإعداد كالمعالج.
    /// </summary>
    private static async Task CounterDatabaseAsync(
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostPairings pairings,
        CancellationToken cancellationToken)
    {
        CounterDatabaseBody? body;
        try
        {
            body = await http.Request.ReadFromJsonAsync<CounterDatabaseBody>(cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            body = null;
        }

        var relay = http.RequestServices.GetService<XtraPOS.Api.Setup.BranchAgentRelay>();
        XtraPOS.Api.Setup.CreateBranchRequest? request = null;
        var agentId = Guid.Empty;
        var problem = relay is null
            ? Problem("إنشاء قاعدة خاصة غير متاح على هذا الموقع.", StatusCodes.Status404NotFound)
            : await GuardAsync(async () =>
            {
                var prepared = await PrepareCounterDatabaseAsync(body, http, identity, pairings, cancellationToken);
                request = prepared.Request;
                agentId = prepared.AgentId;
                return Results.Ok();
            });
        if (request is null)
        {
            await problem.ExecuteAsync(http);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/x-ndjson; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        await relay!.StreamAsync(http, request, agentId, cancellationToken);
    }

    private static async Task<(XtraPOS.Api.Setup.CreateBranchRequest Request, Guid AgentId)> PrepareCounterDatabaseAsync(
        CounterDatabaseBody? body,
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostPairings pairings,
        CancellationToken cancellationToken)
    {
        var grant = pairings.Peek(body?.PairingToken)
            ?? throw new CentralHostException("انتهت مهلة الربط. سجّل دخول المدير من جديد.", StatusCodes.Status401Unauthorized);
        // قاعدة خاصة تأخذ بيانات اتصال المركز: للمدير وحده، لا لموظف دخل برقم موبايله.
        if (grant.PhoneOnly) throw new CentralHostException("إنشاء قاعدة خاصة يحتاج دخول المدير.", StatusCodes.Status403Forbidden);
        if (body!.BranchId == Guid.Empty) throw new CentralHostException("يرجى اختيار الفرع.");
        if (!Guid.TryParse(body.BranchAgentId, out var agentId) || agentId == Guid.Empty)
        {
            throw new CentralHostException("خدمة VellPOS على هذا الحاسوب غير مربوطة بالموقع بعد.");
        }

        var databaseName = (body.BranchDatabaseName ?? "").Trim();
        if (databaseName.Length == 0) throw new CentralHostException("اكتب اسم قاعدة البيانات.");
        var posName = CentralHostRules.NormalizeDeviceName(body.PosName, body.PosNumber ?? 0)
            ?? throw new CentralHostException("اسم النقطة طويل جداً.");

        var companies = http.RequestServices.GetService<XtraPOS.Api.Platform.CompanyCentralResolver>();
        var company = await identity.CurrentCompanyAsync(cancellationToken);
        if (identity.RequiresJoinCode && company is null) throw new CentralHostException(JoinCodeFirst);
        if (grant.CompanyId != company?.CompanyId)
        {
            throw new CentralHostException("انتهت مهلة الربط. سجّل دخول المدير من جديد.", StatusCodes.Status401Unauthorized);
        }

        if (company is not null) await companies!.EnsureDeviceRoomAsync(company, cancellationToken);
        var settings = await identity.ReadSettingsAsync(cancellationToken)
            ?? throw new CentralHostException("لم يُربط الموقع بالإدارة المركزية بعد.", StatusCodes.Status503ServiceUnavailable);
        await using var central = await identity.OpenAsync(cancellationToken);
        var branch = (await CentralHostIdentity.BranchesForAsync(central, grant.UserId, grant.Admin, cancellationToken))
            .FirstOrDefault(item => item.BranchId == body.BranchId)
            ?? throw new CentralHostException("الفرع غير متاح لهذا المدير.", StatusCodes.Status403Forbidden);
        var adminId = await CentralHostIdentity.CounterAdminAsync(central, grant.UserId, cancellationToken)
            ?? throw new CentralHostException("لا يوجد مدير فعال في المركز لنسخه إلى قاعدة الكاونتر.", StatusCodes.Status409Conflict);
        var branchCode = await CentralHostIdentity.BranchCodeAsync(central, branch.BranchId, cancellationToken);
        var number = await CentralHostIdentity.ReserveCounterPointAsync(central, branch.BranchId, body.PosNumber, posName, cancellationToken);
        pairings.Consume(body.PairingToken);

        var request = new XtraPOS.Api.Setup.CreateBranchRequest
        {
            BusinessName = branch.BusinessName,
            BranchName = branch.BranchName,
            BranchCode = branchCode,
            BranchType = CentralHostRules.CounterBranchType(branch.BranchType),
            StationNumber = number,
            StationName = posName,
            DeviceName = posName,
            CashboxNumber = number,
            OperatingMode = "CentralManagement",
            CentralAction = "existing",
            CentralLocation = SqlEndpointSettings.Remote,
            CentralServer = settings.Server,
            CentralInstance = settings.InstanceName,
            CentralPort = settings.Port,
            CentralDatabaseName = settings.DatabaseName,
            CentralAuthentication = settings.AuthenticationType,
            CentralUsername = settings.Username,
            CentralPassword = settings.Password,
            CentralEncrypt = settings.Encrypt,
            CentralTrustServerCertificate = settings.TrustServerCertificate,
            LinkToCentral = "yes",
            CentralAdminUserId = adminId.ToString("D"),
            BranchLocation = "Local",
            BranchInstance = string.IsNullOrWhiteSpace(body.BranchInstance) ? null : body.BranchInstance.Trim(),
            BranchDatabaseName = databaseName,
            BranchAuthentication = SqlEndpointSettings.Integrated,
            BranchAgentId = agentId.ToString("D"),
            AdoptBranchId = branch.BranchId.ToString("D"),
            CounterDatabase = true,
        };
        if (!XtraPOS.Api.Setup.BranchSetupValidator.TryValidate(request, out _, out var message))
        {
            throw new CentralHostException(message);
        }

        return (request, agentId);
    }

    /// <summary>
    /// «إعادة تهيئة النقطة» على النقطة التابعة (طلب المالك 14 ديسمبر 2026): مدير مسجّل الدخول على هذا الجهاز يلغي ربطه
    /// ويحرّر رقم نقطته في سجل المركز وفي أجهزة الترخيص، فيعود الجهاز لشاشة الإعداد ويُربط من جديد
    /// (مثلاً بقاعدة بيانات خاصة). لا تُحذف مبيعات النقطة ولا حركاتها.
    /// </summary>
    private static async Task<IResult> ReleaseCurrentDeviceAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            var user = await identity.GetCurrentAsync(http, cancellationToken);
            if (user is null) return Problem(AuthService.DeviceMessage, StatusCodes.Status401Unauthorized);
            if (!user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)
                && !user.Permissions.Contains(PermissionCodes.DevicesManageAll, StringComparer.Ordinal))
            {
                return Problem("إعادة تهيئة النقطة تحتاج مدير المركز.", StatusCodes.Status403Forbidden);
            }

            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null) return Problem("هذا الجهاز غير مربوط أو أُلغي ربطه.", StatusCodes.Status401Unauthorized);
            await CentralHostIdentity.ReleaseAsync(central, device, cancellationToken);
            var companies = http.RequestServices.GetService<XtraPOS.Api.Platform.CompanyCentralResolver>();
            if (companies is { Enabled: true }) await companies.DeactivateDeviceAsync(device.DeviceId, cancellationToken);
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            FollowerDeviceCookie.Clear(http);
            return Results.Ok(new { released = true, posNumber = device.PosNumber });
        });

    /// <summary>iPhone في Safari: رمز لمرة واحدة تحمله الأيقونة المثبتة لتأخذ ربط هذا الجهاز (AppInstallTickets).</summary>
    private static async Task<IResult> InstallTicketAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null) return Problem("هذا الجهاز غير مربوط أو أُلغي ربطه.", StatusCodes.Status401Unauthorized);
            var code = AppInstallTickets.Issue(device.DeviceId, http.Request.Headers["X-Device-Token"].ToString(), DateTime.UtcNow);
            return Results.Ok(new { code });
        });

    private static IResult RedeemInstallTicket(string code)
    {
        var redeemed = AppInstallTickets.Redeem(code, DateTime.UtcNow);
        return redeemed is { } value
            ? Results.Ok(new { deviceId = value.DeviceId, deviceToken = value.DeviceToken })
            : Problem("انتهى رمز التثبيت. اربط الجهاز من جديد داخل التطبيق.", StatusCodes.Status404NotFound);
    }

    /// <summary>ملف تثبيت VellPOS نفسه، لكن start_url يحمل رمز التثبيت.</summary>
    private static IResult InstallManifest(string code)
    {
        if (!AppInstallTickets.IsCode(code)) return Results.NotFound();
        return Results.Json(new
        {
            id = "/",
            name = "VellPOS نقاط البيع",
            short_name = "VellPOS",
            description = "نظام نقاط البيع والجرد",
            lang = "ar",
            dir = "rtl",
            start_url = "/?install=" + code,
            scope = "/",
            display = "standalone",
            orientation = "any",
            background_color = "#0b1d36",
            theme_color = "#0c2340",
            icons = new object[]
            {
                new { src = "/icons/icon-192.png", sizes = "192x192", type = "image/png", purpose = "any" },
                new { src = "/icons/icon-512.png", sizes = "512x512", type = "image/png", purpose = "any" },
                new { src = "/icons/icon-maskable-512.png", sizes = "512x512", type = "image/png", purpose = "maskable" },
            },
        }, contentType: "application/manifest+json");
    }

    private static async Task<IResult> CurrentDeviceAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null && await CentralHostIdentity.IsStoppedAsync(central, http.Request, cancellationToken))
            {
                return Problem(CentralHostIdentity.StoppedByAdmin, StatusCodes.Status423Locked);
            }

            if (device is null) return Problem("هذا الجهاز غير مربوط أو أُلغي ربطه.", StatusCodes.Status401Unauthorized);
            await CentralHostIdentity.TouchAsync(central, device.DeviceId, cancellationToken);
            var token = http.Request.Headers["X-Device-Token"].ToString();
            // أجهزة رُبطت قبل الكوكي تأخذها عند أول فتح، وتتجدد مدتها كل فتح.
            FollowerDeviceCookie.Save(http, device.DeviceId, token);
            return Results.Ok(SessionView(device, token));
        });

    /// <summary>ضاع ربط الجهاز من تخزين الصفحة: يعود من كوكي الجهاز. 204 = لا شيء محفوظ أو أُلغي ربطه، فيُكمل الإعداد.</summary>
    private static async Task<IResult> RestoreDeviceAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken)
    {
        if (FollowerDeviceCookie.Read(http) is not { } link) return Results.NoContent();
        // مركز الشركة يُعرف من رقم الجهاز في الرأس.
        http.Request.Headers["X-Device-Id"] = link.DeviceId.ToString("D");
        http.Request.Headers["X-Device-Token"] = link.Token;
        return await GuardAsync(async () =>
        {
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null)
            {
                if (await CentralHostIdentity.IsStoppedAsync(central, http.Request, cancellationToken)) return Problem(CentralHostIdentity.StoppedByAdmin, StatusCodes.Status423Locked);
                FollowerDeviceCookie.Clear(http);
                return Results.NoContent();
            }

            await CentralHostIdentity.TouchAsync(central, device.DeviceId, cancellationToken);
            return Results.Ok(SessionView(device, link.Token));
        });
    }

    private static async Task<IResult> LoginAsync(
        CredentialsBody? body,
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostThrottle throttle,
        CancellationToken cancellationToken)
    {
        var key = CentralHostThrottle.Key(body?.Username, http.Connection.RemoteIpAddress?.ToString());
        var now = DateTime.UtcNow;
        if (throttle.IsBlocked(key, now)) return Problem(AuthService.LockedMessage, StatusCodes.Status429TooManyRequests);
        return await GuardAsync(async () =>
        {
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null && await CentralHostIdentity.IsStoppedAsync(central, http.Request, cancellationToken))
            {
                return Problem(CentralHostIdentity.StoppedByAdmin, StatusCodes.Status423Locked);
            }

            if (device is null) return Problem(AuthService.DeviceMessage, StatusCodes.Status401Unauthorized);
            var user = await identity.VerifyAsync(central, body?.Username, body?.Password, cancellationToken);
            if (user is null)
            {
                throttle.Fail(key, now);
                return Problem(CentralHostIdentity.InvalidCredentials, StatusCodes.Status401Unauthorized);
            }

            var permissions = await CentralHostIdentity.PermissionsAsync(central, user.UserId, cancellationToken);
            if (!await CentralHostIdentity.HasBranchAccessAsync(central, user.UserId, device.BranchId, permissions, cancellationToken))
            {
                throttle.Fail(key, now);
                return Problem(CentralHostIdentity.InvalidCredentials, StatusCodes.Status401Unauthorized);
            }

            if (user.MustChangePassword)
            {
                return Problem("يجب تغيير كلمة المرور أولاً من جهاز الفرع، ثم الدخول من الموبايل.", StatusCodes.Status409Conflict);
            }

            throttle.Succeed(key);
            await ClaimSlotAsync(http, device, cancellationToken);
            await identity.SignInAsync(http, user, device);
            await CentralHostIdentity.RecordLoginAsync(central, device.DeviceId, user.UserId, cancellationToken);
            return Results.Ok(new { user = await CentralHostIdentity.ProfileAsync(central, user, device, permissions, cancellationToken) });
        });
    }

    /// <summary>أول دخول موظف يُكمل إعداد الجهاز: عنده فقط يُحسب من حد أجهزة الترخيص (المالك 21 ديسمبر 2026).</summary>
    private static async Task ClaimSlotAsync(HttpContext http, HostDevice device, CancellationToken cancellationToken)
    {
        if (http.RequestServices.GetService<XtraPOS.Api.Platform.CompanyCentralResolver>() is { Enabled: true } companies)
        {
            await companies.ClaimSlotAsync(device.DeviceId, http.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        }
    }

    private static async Task<IResult> MeAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            var user = await identity.GetCurrentAsync(http, cancellationToken);
            return user is null ? Results.Unauthorized() : Results.Ok(user);
        });

    private static async Task<IResult> LogoutAsync(HttpContext http, CancellationToken cancellationToken)
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------
    // الدخول بالبصمة (WebAuthn) على الموبايل — كما في تطبيق الجرد القديم
    // ------------------------------------------------------------------

    public sealed class PasskeyRegisterBody
    {
        public string? Challenge { get; set; }
        public string? ClientDataJSON { get; set; }
        public string? AttestationObject { get; set; }
    }

    public sealed class PasskeyLoginBody
    {
        public string? Challenge { get; set; }
        public string? CredentialId { get; set; }
        public string? ClientDataJSON { get; set; }
        public string? AuthenticatorData { get; set; }
        public string? Signature { get; set; }
    }

    private const string PasskeyUnavailable = "الدخول بالبصمة غير متاح على هذا الموقع.";

    internal static XtraPOS.Api.Platform.FollowerPasskeyService? Passkeys(HttpContext http) =>
        http.RequestServices.GetService<XtraPOS.Api.Platform.FollowerPasskeyService>() is { Enabled: true } service ? service : null;

    internal static string RelyingParty(HttpContext http) => http.Request.Host.Host;

    internal static IReadOnlySet<string> PasskeyOrigins(HttpContext http) =>
        new HashSet<string>(StringComparer.Ordinal) { $"{http.Request.Scheme}://{http.Request.Host}" };

    internal static string ClientText(string? base64Url)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(XtraPOS.Api.Customers.PasskeyCeremony.Decode(base64Url ?? ""));
        }
        catch (FormatException)
        {
            throw new CentralHostException("بيانات البصمة غير صالحة.");
        }
    }

    /// <summary>بعد دخول بكلمة المرور: تحدٍّ لتسجيل بصمة هذا الموبايل لهذا المستخدم.</summary>
    private static async Task<IResult> PasskeyRegisterOptionsAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            var passkeys = Passkeys(http);
            if (passkeys is null || await identity.CurrentCompanyAsync(cancellationToken) is null) return Problem(PasskeyUnavailable, StatusCodes.Status404NotFound);
            var context = await identity.GetPosDeviceContextAsync(http, cancellationToken);
            var user = await identity.GetCurrentAsync(http, cancellationToken);
            if (context is null || user is null) return Results.Unauthorized();
            return Results.Ok(new
            {
                challenge = passkeys.RegistrationChallenge(context.DeviceId, context.UserId),
                rpId = RelyingParty(http),
                userHandle = XtraPOS.Api.Customers.PasskeyCeremony.Encode(context.UserId.ToByteArray()),
                userName = user.Username,
                displayName = user.DisplayName,
            });
        });

    private static async Task<IResult> PasskeyRegisterAsync(PasskeyRegisterBody? body, HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            var passkeys = Passkeys(http);
            var company = await identity.CurrentCompanyAsync(cancellationToken);
            if (passkeys is null || company is null) return Problem(PasskeyUnavailable, StatusCodes.Status404NotFound);
            var context = await identity.GetPosDeviceContextAsync(http, cancellationToken);
            var user = await identity.GetCurrentAsync(http, cancellationToken);
            if (context is null || user is null) return Results.Unauthorized();
            try
            {
                await passkeys.RegisterAsync(
                    context.DeviceId, company.CompanyId, context.UserId, user.DisplayName,
                    body?.Challenge ?? "", ClientText(body?.ClientDataJSON), body?.AttestationObject ?? "",
                    RelyingParty(http), PasskeyOrigins(http), cancellationToken);
            }
            catch (XtraPOS.Api.Customers.PasskeyRejectedException exception)
            {
                return Problem(exception.Message);
            }

            return Results.Ok(new { enabled = true });
        });

    /// <summary>شاشة الدخول: هل على هذا الموبايل بصمة مفعّلة؟ ومعها التحدي.</summary>
    private static async Task<IResult> PasskeyLoginOptionsAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            var passkeys = Passkeys(http);
            if (passkeys is null) return Problem(PasskeyUnavailable, StatusCodes.Status404NotFound);
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null && await CentralHostIdentity.IsStoppedAsync(central, http.Request, cancellationToken))
            {
                return Problem(CentralHostIdentity.StoppedByAdmin, StatusCodes.Status423Locked);
            }

            if (device is null) return Problem(AuthService.DeviceMessage, StatusCodes.Status401Unauthorized);
            var options = await passkeys.LoginOptionsAsync(device.DeviceId, cancellationToken);
            if (options is null) return Problem("البصمة غير مفعّلة على هذا الجهاز.", StatusCodes.Status404NotFound);
            return Results.Ok(new { challenge = options.Value.Challenge, rpId = RelyingParty(http), credentials = options.Value.Credentials });
        });

    private static async Task<IResult> PasskeyLoginAsync(
        PasskeyLoginBody? body,
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostThrottle throttle,
        CancellationToken cancellationToken)
    {
        var key = CentralHostThrottle.Key("passkey", http.Connection.RemoteIpAddress?.ToString());
        var now = DateTime.UtcNow;
        if (throttle.IsBlocked(key, now)) return Problem(AuthService.LockedMessage, StatusCodes.Status429TooManyRequests);
        return await GuardAsync(async () =>
        {
            var passkeys = Passkeys(http);
            if (passkeys is null) return Problem(PasskeyUnavailable, StatusCodes.Status404NotFound);
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null && await CentralHostIdentity.IsStoppedAsync(central, http.Request, cancellationToken))
            {
                return Problem(CentralHostIdentity.StoppedByAdmin, StatusCodes.Status423Locked);
            }

            if (device is null) return Problem(AuthService.DeviceMessage, StatusCodes.Status401Unauthorized);
            Guid userId;
            try
            {
                userId = await passkeys.LoginAsync(
                    device.DeviceId, body?.Challenge ?? "", body?.CredentialId ?? "", ClientText(body?.ClientDataJSON),
                    body?.AuthenticatorData ?? "", body?.Signature ?? "", RelyingParty(http), PasskeyOrigins(http), cancellationToken);
            }
            catch (XtraPOS.Api.Customers.PasskeyRejectedException exception)
            {
                throttle.Fail(key, now);
                return Problem(exception.Message, StatusCodes.Status401Unauthorized);
            }

            var user = await CentralHostIdentity.ReadUserAsync(central, userId, cancellationToken);
            if (user is null) return Problem("هذا المستخدم غير فعّال. ادخل بكلمة المرور.", StatusCodes.Status401Unauthorized);
            var permissions = await CentralHostIdentity.PermissionsAsync(central, user.UserId, cancellationToken);
            if (!await CentralHostIdentity.HasBranchAccessAsync(central, user.UserId, device.BranchId, permissions, cancellationToken))
            {
                return Problem(CentralHostIdentity.InvalidCredentials, StatusCodes.Status401Unauthorized);
            }

            if (user.MustChangePassword)
            {
                return Problem("يجب تغيير كلمة المرور أولاً من جهاز الفرع، ثم الدخول من الموبايل.", StatusCodes.Status409Conflict);
            }

            throttle.Succeed(key);
            await ClaimSlotAsync(http, device, cancellationToken);
            await identity.SignInAsync(http, user, device);
            await CentralHostIdentity.RecordLoginAsync(central, device.DeviceId, user.UserId, cancellationToken);
            return Results.Ok(new { user = await CentralHostIdentity.ProfileAsync(central, user, device, permissions, cancellationToken) });
        });
    }

    /// <summary>نفس شكل DeviceSession في الواجهة، فتعمل شاشات الجرد والنواقص كما هي.</summary>
    private static object SessionView(HostDevice device, string token) => new
    {
        deviceId = device.DeviceId,
        businessId = device.BusinessId,
        branchId = device.BranchId,
        stationId = device.DeviceId,
        deviceName = device.DeviceName,
        deviceType = DeviceTokenService.DeviceTypePos,
        deviceToken = token,
        registeredAt = device.RegisteredAt,
        businessName = device.BusinessName,
        businessDisplayName = device.BusinessDisplayName,
        branchName = device.BranchName,
        branchType = device.BranchType,
        stationName = device.DeviceName,
        stationNumber = device.PosNumber,
        platform = device.Platform,
        follower = true,
    };

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (CentralHostException exception)
        {
            return Problem(exception.Message, exception.Status);
        }
        catch (XtraPOS.Api.Platform.PlatformException exception)
        {
            return Problem(exception.Message, exception.Status);
        }
        catch (SqlException)
        {
            return Problem(CentralHostIdentity.CentralUnavailable, StatusCodes.Status503ServiceUnavailable);
        }
    }

    private const string JoinCodeFirst = "أدخل رمز الشركة أولاً (أو امسح QR من حاسوب الشركة).";

    private static IResult Problem(string message, int status = StatusCodes.Status400BadRequest) =>
        Results.Json(new { message }, statusCode: status);
}
