using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «أجهزة الشركة» في شاشة الترخيص، لمدير النظام فقط (طلب المالك 16 ديسمبر 2026).
/// GET  /api/device-admin                       الأجهزة مع آخر موظف وأكثرهم عملاً
/// PUT  /api/device-admin/{posNumber}/name      إعادة التسمية
/// PUT  /api/device-admin/station/{branchId}/{number}/name  إعادة تسمية كاونتر فرع رئيسي (خارج سجل النقاط)
/// POST /api/device-admin/{posNumber}/stop      فصل الجهاز (لا يُفتح عليه)
/// POST /api/device-admin/{posNumber}/resume    إعادة تشغيله
/// GET  /api/device-admin/current/name?name=    «إعادة تسمية الجهاز» في الإعدادات: هل الاسم متاح في فرع هذا الجهاز؟
/// PUT  /api/device-admin/current/name          حفظ الاسم الجديد لهذا الجهاز (المركز ثم القاعدة المحلية)
/// POST /api/device-admin/link-qr               QR «إضافة موبايل جديد»: يمسحه الموبايل، يختار الفرع، ثم دخول الموظف
/// </summary>
public static class DeviceAdminEndpoints
{
    public const string AdminOnly = "أجهزة الشركة متاحة لمدير النظام فقط.";
    public const string RenameDenied = "إعادة تسمية الجهاز متاحة للمدير والمشرف فقط.";

    public static void MapDeviceAdminEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/device-admin");
        group.MapGet("", (HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current => Results.Ok(await admin.ListAsync(current, cancellationToken))));

        group.MapGet("/current/name", (string? name, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current =>
            {
                string text;
                try
                {
                    text = DeviceAdminService.NormalizeName(name);
                }
                catch (DeviceAdminException exception)
                {
                    return Results.Ok(new DeviceNameCheck(name ?? "", false, exception.Message));
                }

                var taken = await CurrentNameTakenAsync(http, devices, admin, current, text, cancellationToken);
                return Results.Ok(new DeviceNameCheck(text, !taken, taken ? DeviceAdminService.NameTaken : null));
            }, CanRenameCurrent, RenameDenied));

        group.MapPut("/current/name", (DeviceRenameRequest? body, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current =>
            {
                var text = DeviceAdminService.NormalizeName(body?.Name);
                if (CentralFollowerRoute.Current is not null)
                {
                    await admin.RenameCurrentAsync(current, text, cancellationToken);
                    return Results.Ok(new { name = text });
                }

                if (await devices.LocalNameTakenAsync(http.Request, text, cancellationToken))
                {
                    throw new DeviceAdminException(DeviceAdminService.NameTaken, StatusCodes.Status409Conflict);
                }

                // المركز أولاً (فحص التكرار في كل أجهزة الفرع): إن تعذر الاتصال لا يتغير شيء محلياً.
                if (await admin.HasCentralAsync(cancellationToken))
                {
                    await admin.RenameCurrentAsync(current, text, cancellationToken);
                }

                await devices.RenameCurrentLocalAsync(http.Request, text, cancellationToken);
                return Results.Ok(new { name = text });
            }, CanRenameCurrent, RenameDenied));

        group.MapPut("/{posNumber:int}/name", (int posNumber, DeviceRenameRequest? body, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async _ =>
            {
                await admin.RenameAsync(posNumber, body?.Name, cancellationToken);
                return Results.Ok(new { renamed = true });
            }));

        group.MapPut("/station/{branchId:guid}/{number:int}/name", (Guid branchId, int number, DeviceRenameRequest? body, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async _ =>
            {
                await admin.RenameStationAsync(branchId, number, body?.Name, cancellationToken);
                return Results.Ok(new { renamed = true });
            }));

        group.MapPost("/{posNumber:int}/stop", (int posNumber, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current =>
            {
                await admin.SetStoppedAsync(posNumber, true, current, cancellationToken);
                await SyncSlotsAsync(http, cancellationToken);
                return Results.Ok(new { stopped = true });
            }));

        group.MapPost("/{posNumber:int}/resume", (int posNumber, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current =>
            {
                await EnsureRoomToResumeAsync(http, cancellationToken);
                await admin.SetStoppedAsync(posNumber, false, current, cancellationToken);
                await SyncSlotsAsync(http, cancellationToken);
                return Results.Ok(new { stopped = false });
            }));

        group.MapPost("/link-qr", (HttpContext http, AuthService auth, DeviceService devices, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async _ => Results.Ok(await LinkQrAsync(http, cancellationToken))));
    }

    /// <summary>الجهاز المفصول لا يُحسب من الترخيص، فإعادة تشغيله تحتاج مكاناً في حد الأجهزة.</summary>
    private static async Task EnsureRoomToResumeAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (await SiteCompanyAsync(http, cancellationToken) is var (companies, companyId))
        {
            await companies.EnsureDeviceRoomAsync(await companies.ForCompanyAsync(companyId, cancellationToken), cancellationToken);
            return;
        }

        if (http.RequestServices.GetService<LocalLicenseService>() is not { } local) return;
        LocalLicenseView license;
        try
        {
            license = await local.StatusAsync(cancellationToken);
        }
        catch (PlatformException)
        {
            // تعذّر سؤال موقع الترخيص: لا يمنع إعادة التشغيل، والموقع يحسب الجهاز عند أول مطابقة.
            return;
        }

        if (license is { Offline: false, Company: { } company } && company.UsedDevices >= company.MaxDevices)
        {
            throw new DeviceAdminException(CompanyCentralResolver.DeviceLimitReached, StatusCodes.Status409Conflict);
        }
    }

    /// <summary>على الموقع يتحدّث عدد الأجهزة فوراً. من حاسوب الفرع: عند فتح شاشة الترخيص أو ربط جهاز جديد.</summary>
    private static async Task SyncSlotsAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (await SiteCompanyAsync(http, cancellationToken) is var (companies, companyId))
        {
            await companies.SyncSlotsAsync(companyId, cancellationToken, force: true);
        }
    }

    private static async Task<(CompanyCentralResolver Companies, Guid CompanyId)?> SiteCompanyAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (CentralFollowerRoute.Current is null
            || http.RequestServices.GetService<CompanyCentralResolver>() is not { Enabled: true } companies)
        {
            return null;
        }

        return await LocalLicenseEndpoints.FollowerCompanyAsync(http, cancellationToken) is Guid companyId ? (companies, companyId) : null;
    }

    /// <summary>
    /// على الموقع (جهاز تابع): تذكرة XQ- لشركة هذا الجهاز مباشرة. على حاسوب الفرع: يطلبها من موقع الترخيص بمفتاح الشركة.
    /// التذكرة على الموقع نفسه، فالرابط دائماً رابط الموقع.
    /// </summary>
    private static async Task<DeviceLinkQr> LinkQrAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var identity = http.RequestServices.GetService<CentralHostIdentity>();
        if (identity?.Handles(http) == true)
        {
            var companyId = identity.RequiresJoinCode ? await LocalLicenseEndpoints.FollowerCompanyAsync(http, cancellationToken) : null;
            if (companyId is null)
            {
                throw new DeviceAdminException(LocalLicenseEndpoints.NoCompany, StatusCodes.Status409Conflict);
            }

            var (ticket, expiresAt) = CompanyCentralResolver.IssueLinkTicket(companyId.Value);
            return new DeviceLinkQr(ticket, expiresAt, $"{http.Request.Scheme}://{http.Request.Host}");
        }

        var local = http.RequestServices.GetService<LocalLicenseService>()
            ?? throw new DeviceAdminException("ترخيص VellPOS غير متاح على هذا الجهاز.", StatusCodes.Status404NotFound);
        return await local.LinkQrAsync(cancellationToken);
    }

    /// <summary>جهاز تابع: المركز وحده. حاسوب فرع: قاعدته المحلية، ومعها المركز إن كان مربوطاً.</summary>
    private static async Task<bool> CurrentNameTakenAsync(HttpContext http, DeviceService devices, DeviceAdminService admin, CurrentPoint current, string name, CancellationToken cancellationToken)
    {
        if (CentralFollowerRoute.Current is not null)
        {
            return await admin.CurrentNameTakenAsync(current, name, cancellationToken);
        }

        if (await devices.LocalNameTakenAsync(http.Request, name, cancellationToken))
        {
            return true;
        }

        return await admin.HasCentralAsync(cancellationToken) && await admin.CurrentNameTakenAsync(current, name, cancellationToken);
    }

    /// <summary>مثل «القيم الأولية»: مدير النظام، أو من يضبط هذا الجهاز أو كل الأجهزة، أو دور المشرف/المدير.</summary>
    public static bool CanRenameCurrent(CurrentUserResponse user) =>
        user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)
        || user.Permissions.Contains(PermissionCodes.DevicesConfigureCurrent, StringComparer.Ordinal)
        || user.Permissions.Contains(PermissionCodes.DevicesManageAll, StringComparer.Ordinal)
        || user.Roles.Any(role => role.RoleCode is "Supervisor" or "Admin");

    private static bool IsAdmin(CurrentUserResponse user) =>
        user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);

    private static async Task<IResult> RunAsync(
        HttpContext http,
        AuthService auth,
        DeviceService devices,
        CancellationToken cancellationToken,
        Func<CurrentPoint, Task<IResult>> action,
        Func<CurrentUserResponse, bool>? allowed = null,
        string denied = AdminOnly)
    {
        try
        {
            var user = await auth.GetCurrentAsync(http, cancellationToken);
            var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
            if (user is null || user.MustChangePassword || device is null)
            {
                return Results.Unauthorized();
            }

            if (!(allowed ?? IsAdmin)(user))
            {
                return Message(denied, StatusCodes.Status403Forbidden);
            }

            var posNumber = CentralFollowerRoute.Current?.PosNumber
                ?? await devices.CurrentStationNumberAsync(http.Request, cancellationToken);
            return await action(new CurrentPoint(device.DeviceId, device.BranchId, posNumber));
        }
        catch (DeviceAdminException exception)
        {
            return Message(exception.Message, exception.Status);
        }
        catch (PlatformException exception)
        {
            return Message(exception.Message, exception.Status);
        }
        catch (CentralHostException exception)
        {
            return Message(exception.Message, exception.Status);
        }
    }

    private static IResult Message(string message, int status) => Results.Json(new { message }, statusCode: status);
}
