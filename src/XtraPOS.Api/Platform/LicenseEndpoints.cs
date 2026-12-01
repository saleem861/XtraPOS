using XtraPOS.Api.CentralHost;

namespace XtraPOS.Api.Platform;

/// <summary>
/// على الموقع فقط: يستدعيها حاسوب الشركة (من خادمه المحلي، لا من المتصفح).
/// POST /api/license/check            معاينة الرمز (الشركة، النوع، الحدود)
/// POST /api/license/activate         تفعيل الرمز لشركة تعمل أصلاً
/// POST /api/license/company          حالة الشركة ورمز انضمامها (بمفتاح الشركة)
/// POST /api/license/company/renew-join-code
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
            Guarded(http, "company", async _ => Results.Ok(await licenses.CompanyAsync(request, cancellationToken))));

        group.MapPost("/company/renew-join-code", (CompanyAuthRequest request, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Guarded(http, "company", async address => Results.Ok(await licenses.RenewJoinCodeAsync(request, address, cancellationToken))));
    }

    /// <summary>حد للمحاولات الخاطئة لكل عنوان (تخمين الرموز والمفاتيح).</summary>
    private static async Task<IResult> Guarded(HttpContext http, string scope, Func<string?, Task<IResult>> action)
    {
        var address = http.Connection.RemoteIpAddress?.ToString();
        var key = $"license:{scope}:{address}";
        var now = DateTime.UtcNow;
        if (Throttle.IsBlocked(key, now))
        {
            return Message("محاولات كثيرة. انتظر قليلاً ثم حاول.", StatusCodes.Status429TooManyRequests);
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
