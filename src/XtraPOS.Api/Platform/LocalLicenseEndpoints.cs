using XtraPOS.Api.CentralHost;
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

    /// <summary>
    /// على الموقع (app.vellpos.com): الجهاز التابع (موبايل أو حاسوب بلا برنامج فرع) يفتح «ترخيص VellPOS» بنفس المسارات.
    /// شركته من سجل أجهزة المنصّة (أو من مركز الموقع إن لم يُسجَّل الجهاز)، فيرى المدير حالة الترخيص ورمز الشركة
    /// ويجدّده. إدخال رمز ترخيص جديد يبقى من حاسوب الشركة.
    /// </summary>
    public static void MapFollowerLicenseEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/license/local");

        group.MapGet("", (HttpContext http, AuthService auth, LicenseService licenses, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, async _ =>
            {
                var companyId = await FollowerCompanyAsync(http, cancellationToken);
                if (companyId is null) return Results.Ok(new LocalLicenseView(false, false, SiteOrigin(http), null, null));
                var company = await licenses.CompanyForFollowerAsync(companyId.Value, cancellationToken, http.RequestServices.GetService<CompanyCentralResolver>());
                return Results.Ok(new LocalLicenseView(true, false, SiteOrigin(http), company, null));
            }));

        group.MapPost("/check", (HttpContext http, AuthService auth, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, _ => Task.FromResult(Message(ActivateOnCompanyPc, StatusCodes.Status400BadRequest))));

        group.MapPost("/activate", (HttpContext http, AuthService auth, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, _ => Task.FromResult(Message(ActivateOnCompanyPc, StatusCodes.Status400BadRequest))));

        group.MapPost("/renew-join-code", (HttpContext http, AuthService auth, LicenseService licenses, CancellationToken cancellationToken) =>
            Admin(http, auth, cancellationToken, async _ =>
            {
                var companyId = await FollowerCompanyAsync(http, cancellationToken)
                    ?? throw new PlatformException(NoCompany, StatusCodes.Status404NotFound);
                var company = await licenses.RenewJoinCodeForFollowerAsync(companyId, http.Connection.RemoteIpAddress?.ToString(), cancellationToken);
                return Results.Ok(new LocalLicenseView(true, false, SiteOrigin(http), company, null));
            }));
    }

    public const string ActivateOnCompanyPc = "يُفعَّل رمز الترخيص من حاسوب الشركة (الإعدادات ← ترخيص VellPOS)، لا من هذا الجهاز.";
    public const string NoCompany = "هذا الجهاز غير مربوط بترخيص شركة على الموقع.";

    private static string SiteOrigin(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}";

    /// <summary>شركة الجهاز التابع: من سجل أجهزة المنصّة، وإلا الشركة التي يطابق ترخيصُها مركزَ هذا الطلب.</summary>
    public static async Task<Guid?> FollowerCompanyAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var identity = http.RequestServices.GetService<CentralHostIdentity>();
        if (identity is null) return null;
        try
        {
            if (await identity.CurrentCompanyAsync(cancellationToken) is { } company) return company.CompanyId;
            var resolver = http.RequestServices.GetService<CompanyCentralResolver>();
            var settings = await identity.ReadSettingsAsync(cancellationToken);
            if (resolver is not { Enabled: true } || settings is null) return null;
            return (await resolver.ForCentralAsync(settings.Server, settings.Port, settings.DatabaseName, cancellationToken)).CompanyId;
        }
        catch (CentralHostException exception)
        {
            throw new PlatformException(exception.Message, exception.Status);
        }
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
