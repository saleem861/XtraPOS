using Microsoft.AspNetCore.Authentication;
using XtraPOS.Api.CentralHost;

namespace XtraPOS.Api.Platform;

public sealed record VendorLoginRequest(string? Username, string? Password);
public sealed record VendorLicenseUpdate(int MaxBranches, int MaxDevices, DateOnly? ExpiresAt, string? Note);
public sealed record CentralTestRequest(string? Server, int? Port, string? Database, string? User, string? Password);

/// <summary>صفحة البائع /vendor: دخول البائع، إصدار التراخيص، الحدود، الإيقاف والاستئناف، سجل الأحداث.</summary>
public static class VendorEndpoints
{
    private static readonly CentralHostThrottle Throttle = new();

    public static void MapVendorEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/vendor");

        group.MapGet("/status", (PlatformDatabase platform) => Results.Ok(new { configured = platform.IsConfigured }));

        group.MapPost("/login", async (VendorLoginRequest request, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
        {
            var address = Address(http);
            var key = "vendor:" + address;
            var now = DateTime.UtcNow;
            if (Throttle.IsBlocked(key, now))
            {
                return Problem("محاولات كثيرة. انتظر قليلاً ثم حاول.", StatusCodes.Status429TooManyRequests);
            }

            return await Run(async () =>
            {
                var id = await vendors.VerifyVendorAsync(request.Username, request.Password, address, cancellationToken);
                if (id is null)
                {
                    Throttle.Fail(key, now);
                    return Problem("اسم المستخدم أو كلمة المرور غير صحيحة.", StatusCodes.Status401Unauthorized);
                }

                Throttle.Succeed(key);
                await VendorService.SignInAsync(http, id.Value, request.Username!.Trim());
                return Results.Ok(new { username = request.Username!.Trim() });
            });
        });

        group.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(VendorService.Scheme);
            return Results.NoContent();
        });

        group.MapGet("/me", async (HttpContext http) =>
        {
            var result = await http.AuthenticateAsync(VendorService.Scheme);
            return result.Succeeded
                ? Results.Ok(new { username = result.Principal?.Identity?.Name })
                : Problem("يرجى تسجيل دخول البائع.", StatusCodes.Status401Unauthorized);
        });

        group.MapGet("/licenses", (HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            Authorized(http, async _ => Results.Ok(await vendors.LicensesAsync(cancellationToken))));

        group.MapPost("/licenses", (NewLicenseInput input, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            Authorized(http, async vendorId =>
            {
                var (licenseId, code) = await vendors.IssueAsync(vendorId, input, Address(http), cancellationToken);
                return Results.Ok(new
                {
                    licenseId,
                    code,
                    whatsAppText = PlatformRules.WhatsAppText(input.CompanyName!.Trim(), code),
                });
            }));

        group.MapPut("/licenses/{licenseId:guid}", (Guid licenseId, VendorLicenseUpdate update, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            Authorized(http, async _ =>
            {
                await vendors.UpdateAsync(licenseId, update.MaxBranches, update.MaxDevices, update.ExpiresAt, update.Note, Address(http), cancellationToken);
                return Results.NoContent();
            }));

        group.MapPost("/licenses/{licenseId:guid}/suspend", (Guid licenseId, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            Authorized(http, async _ =>
            {
                await vendors.SetSuspendedAsync(licenseId, true, Address(http), cancellationToken);
                return Results.NoContent();
            }));

        group.MapPost("/licenses/{licenseId:guid}/resume", (Guid licenseId, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            Authorized(http, async _ =>
            {
                await vendors.SetSuspendedAsync(licenseId, false, Address(http), cancellationToken);
                return Results.NoContent();
            }));

        group.MapGet("/licenses/{licenseId:guid}/devices", (Guid licenseId, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            Authorized(http, async _ =>
            {
                if (http.RequestServices.GetService<CompanyCentralResolver>() is { } centrals
                    && await vendors.CompanyIdAsync(licenseId, cancellationToken) is Guid companyId)
                {
                    await centrals.SyncSlotsAsync(companyId, cancellationToken);
                }

                return Results.Ok(await vendors.DevicesAsync(licenseId, cancellationToken));
            }));

        group.MapGet("/licenses/{licenseId:guid}/join-code", (Guid licenseId, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Authorized(http, async _ => Results.Ok(await licenses.VendorJoinCodeAsync(licenseId, false, Address(http), cancellationToken))));

        group.MapPost("/licenses/{licenseId:guid}/join-code/renew", (Guid licenseId, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Authorized(http, async _ => Results.Ok(await licenses.VendorJoinCodeAsync(licenseId, true, Address(http), cancellationToken))));

        group.MapPost("/licenses/{licenseId:guid}/link-qr", (Guid licenseId, HttpContext http, LicenseService licenses, CancellationToken cancellationToken) =>
            Authorized(http, async _ => Results.Ok(await licenses.VendorLinkQrAsync(licenseId, Address(http), cancellationToken))));

        group.MapPost("/central-test", (CentralTestRequest request, HttpContext http, CancellationToken cancellationToken) =>
            Authorized(http, async _ => Results.Ok(await VendorService.TestCentralAsync(
                request.Server, request.Port, request.Database, request.User, request.Password, cancellationToken))));

        group.MapGet("/events", (int? take, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            Authorized(http, async _ => Results.Ok(await vendors.EventsAsync(take ?? 200, cancellationToken))));
    }

    private static async Task<IResult> Authorized(HttpContext http, Func<Guid, Task<IResult>> action)
    {
        var vendorId = await VendorService.CurrentVendorAsync(http);
        if (vendorId is null) return Problem("يرجى تسجيل دخول البائع.", StatusCodes.Status401Unauthorized);
        return await Run(() => action(vendorId.Value));
    }

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PlatformException exception)
        {
            return Problem(exception.Message, exception.Status);
        }
    }

    private static IResult Problem(string message, int status) =>
        Results.Json(new { message }, statusCode: status);

    private static string? Address(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();
}
