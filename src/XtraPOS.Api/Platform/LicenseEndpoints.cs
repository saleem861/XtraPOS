using XtraPOS.Api.CentralHost;

namespace XtraPOS.Api.Platform;

/// <summary>
/// على الموقع فقط: يستدعيها حاسوب الشركة (من خادمه المحلي، لا من المتصفح).
/// POST /api/license/check            معاينة الرمز (الشركة، النوع، الحدود)
/// POST /api/license/activate         تفعيل الرمز لشركة تعمل أصلاً
/// POST /api/license/company          حالة الشركة ورمز انضمامها (بمفتاح الشركة)
/// POST /api/license/company/renew-join-code
/// POST /api/license/company/link-qr   QR «إضافة موبايل جديد» (تذكرة XQ- بمفتاح الشركة)
/// POST /api/license/device           حالة موقّعة لحاسوب مسجّل بلا مفتاح شركة (بمعرّفه وبصمته)
/// </summary>
public static class LicenseEndpoints
{
    private static readonly CentralHostThrottle Throttle = new();

    public static void MapLicenseEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/license");

        group.MapPost("/check", (LicenseCodeRequest request, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Guarded(http, "code", async address => Results.Ok(await licenses.PreviewAsync(request.Code, address, cancellationToken))));

        group.MapPost("/activate", (ActivationRequest request, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Guarded(http, "code", async address => Results.Ok(await licenses.ActivateAsync(request, address, cancellationToken))));

        group.MapPost("/company", (CompanyAuthRequest request, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Guarded(http, "company", async address => Results.Ok(await licenses.CompanyAsync(
                request, cancellationToken, address, http.RequestServices.GetService<CompanyCentralResolver>()))));

        group.MapPost("/device", (DeviceStatusRequest request, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Guarded(http, "device", async address => Results.Ok(await licenses.DeviceAsync(
                request, address, cancellationToken, http.RequestServices.GetService<CompanyCentralResolver>()))));

        group.MapPost("/company/link-qr", (CompanyAuthRequest request, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Guarded(http, "company", async address => Results.Ok(await licenses.CompanyLinkQrAsync(
                request, $"{http.Request.Scheme}://{http.Request.Host}", address, cancellationToken))));

        group.MapPost("/company/renew-join-code", (CompanyAuthRequest request, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Guarded(http, "company", async address => Results.Ok(await licenses.RenewJoinCodeAsync(request, address, cancellationToken))));
    }

    /// <summary>
    /// إعداد شركة جديدة (create-branch) يقرأ الترخيص بالرمز: نفس حد المحاولات الخاطئة لـ /check و/activate
    /// ونفس العدّاد لكل عنوان، فلا يصير الإعداد طريقاً جانبياً لتخمين الرموز.
    /// </summary>
    public static async Task<SetupLicense> GuardedSetupAsync(LicenseService licenses, string? code, string? address, CancellationToken cancellationToken, string? eulaVersion = null)
    {
        var key = CodeKey(address);
        var now = DateTime.UtcNow;
        if (Throttle.IsBlocked(key, now))
        {
            throw new PlatformException(TooManyAttempts, StatusCodes.Status429TooManyRequests);
        }

        try
        {
            var license = await licenses.SetupAsync(code, address, cancellationToken, eulaVersion);
            Throttle.Succeed(key);
            return license;
        }
        catch (PlatformException exception) when (exception.Status is StatusCodes.Status404NotFound or StatusCodes.Status401Unauthorized)
        {
            Throttle.Fail(key, now);
            throw;
        }
    }

    private const string TooManyAttempts = "محاولات كثيرة. انتظر قليلاً ثم حاول.";

    private static string CodeKey(string? address) => $"license:code:{address}";

    /// <summary>حد للمحاولات الخاطئة لكل عنوان (تخمين الرموز والمفاتيح).</summary>
    private static async Task<IResult> Guarded(HttpContext http, string scope, Func<string?, Task<IResult>> action)
    {
        var address = http.Connection.RemoteIpAddress?.ToString();
        var key = $"license:{scope}:{address}";
        var now = DateTime.UtcNow;
        if (Throttle.IsBlocked(key, now))
        {
            return Message(TooManyAttempts, StatusCodes.Status429TooManyRequests);
        }

        try
        {
            var result = await action(address);
            Throttle.Succeed(key);
            return result;
        }
        catch (PlatformException exception)
        {
            if (exception.Status is StatusCodes.Status404NotFound or StatusCodes.Status401Unauthorized)
            {
                Throttle.Fail(key, now);
            }

            return Message(exception.Message, exception.Status);
        }
    }

    private static IResult Message(string message, int status) => Results.Json(new { message }, statusCode: status);
}
