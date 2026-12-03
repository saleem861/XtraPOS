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
public static class CentralHostEndpoints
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
        group.MapPost("/pairing", PairAsync);
        group.MapPost("/devices", RegisterAsync);
        group.MapGet("/devices/current", CurrentDeviceAsync);
        group.MapPost("/auth/login", LoginAsync);
        group.MapGet("/auth/me", MeAsync);
        group.MapPost("/auth/logout", LogoutAsync);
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
            return Results.Ok(new
            {
                pairingToken = pairings.Issue(user.UserId, admin, company?.CompanyId),
                nextPosNumber = await CentralHostIdentity.SuggestPosNumberAsync(central, cancellationToken),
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
        if (body!.BranchId == Guid.Empty) return Problem("يرجى اختيار الفرع الأصيل.");
        return await GuardAsync(async () =>
        {
            var company = await identity.CurrentCompanyAsync(cancellationToken);
            if (identity.RequiresJoinCode && company is null) return Problem(JoinCodeFirst, StatusCodes.Status400BadRequest);
            // رمز الربط صدر لمدير شركة بعينها: لا يُستعمل مع رمز شركة أخرى.
            if (grant.Value.CompanyId != company?.CompanyId) return Problem("انتهت مهلة الربط. سجّل دخول المدير من جديد.", StatusCodes.Status401Unauthorized);
            if (company is not null) await companies!.EnsureDeviceRoomAsync(company, cancellationToken);
            await using var central = await identity.OpenAsync(cancellationToken);
            var branch = (await CentralHostIdentity.BranchesForAsync(central, grant.Value.UserId, grant.Value.Admin, cancellationToken))
                .FirstOrDefault(item => item.BranchId == body.BranchId);
            if (branch is null) return Problem("الفرع غير متاح لهذا المدير.", StatusCodes.Status403Forbidden);
            var (device, token) = await CentralHostIdentity.RegisterAsync(
                central, branch, body.DeviceName, CentralHostRules.NormalizePlatform(body.Platform), grant.Value.UserId, cancellationToken);
            pairings.Consume(body.PairingToken);
            if (company is not null)
            {
                await companies!.RegisterPhoneAsync(company, device, http.Connection.RemoteIpAddress?.ToString(), cancellationToken);
            }

            return Results.Ok(SessionView(device, token));
        });
    }

    private static async Task<IResult> CurrentDeviceAsync(HttpContext http, CentralHostIdentity identity, CancellationToken cancellationToken) =>
        await GuardAsync(async () =>
        {
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null) return Problem("هذا الجهاز غير مربوط أو أُلغي ربطه.", StatusCodes.Status401Unauthorized);
            await CentralHostIdentity.TouchAsync(central, device.DeviceId, cancellationToken);
            return Results.Ok(SessionView(device, http.Request.Headers["X-Device-Token"].ToString()));
        });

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
            await identity.SignInAsync(http, user, device);
            return Results.Ok(new { user = await CentralHostIdentity.ProfileAsync(central, user, device, permissions, cancellationToken) });
        });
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
