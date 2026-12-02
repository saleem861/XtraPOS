using XtraPOS.Api.Security;

namespace XtraPOS.Api.Platform;

/// <summary>
/// على حاسوب الشركة (لا على الموقع): «ترخيص XtraPOS» في الإعدادات، للمدير فقط.
/// GET  /api/license/local                    حالة الترخيص ورمز انضمام الشركة
/// POST /api/license/local/check              معاينة رمز الترخيص قبل التفعيل
/// POST /api/license/local/activate           التفعيل (مرة واحدة)
/// POST /api/license/local/renew-join-code    رمز انضمام جديد (القديم يتوقف)
/// </summary>
public static class LocalLicenseEndpoints
{
    public static void MapLocalLicenseEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/license/local");

        group.MapGet("", (HttpContext http, AuthService auth, LocalLicenseService licenses, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, async _ => Results.Ok(await licenses.StatusAsync(cancellationToken))));

        group.MapPost("/check", (LicenseCodeRequest request, HttpContext http, AuthService auth, LocalLicenseService licenses, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, async _ => Results.Ok(await licenses.PreviewAsync(request.Code, cancellationToken))));

        group.MapPost("/activate", (LicenseCodeRequest request, HttpContext http, AuthService auth, LocalLicenseService licenses, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, async caller => Results.Ok(await licenses.ActivateAsync(request.Code, caller.Device, caller.User, cancellationToken))));

        group.MapPost("/renew-join-code", (HttpContext http, AuthService auth, LocalLicenseService licenses, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, async _ => Results.Ok(await licenses.RenewJoinCodeAsync(cancellationToken))));
    }

    private sealed record Caller(PosDeviceContext Device, CurrentUserResponse User);

    private static async Task<IResult> Admin(HttpContext http, AuthService auth, CancellationToken cancellationToken, Func<Caller, Task<IResult>> action)
    {
        var user = await auth.GetCurrentAsync(http, cancellationToken);
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (user is null || user.MustChangePassword || device is null)
        {
            return Results.Unauthorized();
        }

        if (!user.Permissions.Contains(PermissionCodes.SystemAdminister))
        {
            return Message("ترخيص VellPOS متاح لمدير النظام فقط.", StatusCodes.Status403Forbidden);
        }

        try
        {
            return await action(new Caller(device, user));
        }
        catch (PlatformException exception)
        {
            return Message(exception.Message, exception.Status);
        }
    }

    private static IResult Message(string message, int status) => Results.Json(new { message }, statusCode: status);
}
