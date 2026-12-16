using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «أجهزة الشركة» في شاشة الترخيص، لمدير النظام فقط (طلب المالك 16 ديسمبر 2026).
/// GET  /api/device-admin                       الأجهزة مع آخر موظف وأكثرهم عملاً
/// PUT  /api/device-admin/{posNumber}/name      إعادة التسمية
/// POST /api/device-admin/{posNumber}/stop      فصل الجهاز (لا يُفتح عليه)
/// POST /api/device-admin/{posNumber}/resume    إعادة تشغيله
/// POST /api/device-admin/link-qr               QR «إضافة موبايل جديد»: يمسحه الموبايل، يختار الفرع، ثم دخول الموظف
/// </summary>
public static class DeviceAdminEndpoints
{
    public const string AdminOnly = "أجهزة الشركة متاحة لمدير النظام فقط.";

    public static void MapDeviceAdminEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/device-admin");
        group.MapGet("", (HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current => Results.Ok(await admin.ListAsync(current, cancellationToken))));

        group.MapPut("/{posNumber:int}/name", (int posNumber, DeviceRenameRequest? body, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async _ =>
            {
                await admin.RenameAsync(posNumber, body?.Name, cancellationToken);
                return Results.Ok(new { renamed = true });
            }));

        group.MapPost("/{posNumber:int}/stop", (int posNumber, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current =>
            {
                await admin.SetStoppedAsync(posNumber, true, current, cancellationToken);
                return Results.Ok(new { stopped = true });
            }));

        group.MapPost("/{posNumber:int}/resume", (int posNumber, HttpContext http, AuthService auth, DeviceService devices, DeviceAdminService admin, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async current =>
            {
                await admin.SetStoppedAsync(posNumber, false, current, cancellationToken);
                return Results.Ok(new { stopped = false });
            }));

        group.MapPost("/link-qr", (HttpContext http, AuthService auth, DeviceService devices, CancellationToken cancellationToken) =>
            RunAsync(http, auth, devices, cancellationToken, async _ => Results.Ok(await LinkQrAsync(http, cancellationToken))));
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

    private static async Task<IResult> RunAsync(
        HttpContext http,
        AuthService auth,
        DeviceService devices,
        CancellationToken cancellationToken,
        Func<CurrentPoint, Task<IResult>> action)
    {
        try
        {
            var user = await auth.GetCurrentAsync(http, cancellationToken);
            var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
            if (user is null || user.MustChangePassword || device is null)
            {
                return Results.Unauthorized();
            }

            if (!user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal))
            {
                return Message(AdminOnly, StatusCodes.Status403Forbidden);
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
