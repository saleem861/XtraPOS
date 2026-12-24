using Microsoft.AspNetCore.Authentication;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Subscriptions;

namespace XtraPOS.Api.Platform;

public sealed record VendorLoginRequest(string? Username, string? Password);
public sealed record VendorLicenseUpdate(int MaxBranches, int MaxDevices, DateOnly? ExpiresAt, string? Note, string? Reason = null);
public sealed record CentralTestRequest(string? Server, int? Port, string? Database, string? User, string? Password);

/// <summary>صفحة البائع /vendor: دخول البائع، إصدار التراخيص، الحدود، الإيقاف والاستئناف، سجل الأحداث.</summary>
public static class VendorEndpoints
{
    private static readonly CentralHostThrottle Throttle = new();

    public static void MapVendorEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/vendor").AddEndpointFilter(VendorGuard.SameOriginAsync);
        group.MapVendorPortalEndpoints();

        group.MapGet("/status", (PlatformDatabase platform) => Results.Ok(new { configured = platform.IsConfigured }));

        group.MapPost("/login", async (VendorLoginRequest request, HttpContext http, VendorService vendors, VendorAccess access, CancellationToken cancellationToken) =>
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
                if (await access.PasskeyStepAsync(id.Value, PortalSecurity.RelyingParty(http), cancellationToken) is { } step) return Results.Ok(step);
                await access.SignInAsync(http, id.Value, mfa: false, cancellationToken);
                return Results.Ok(new { username = request.Username!.Trim() });
            });
        });

        // الخطوة الثانية لمن سجّل مفتاح حماية.
        group.MapPost("/login/passkey", (PasskeyAnswer body, HttpContext http, VendorAccess access, CancellationToken cancellationToken) =>
            Run(async () =>
            {
                Guid id;
                try
                {
                    id = await access.VerifyPasskeyAsync(body, PortalSecurity.RelyingParty(http), PortalSecurity.Origins(http), cancellationToken);
                }
                catch (PortalException)
                {
                    return Problem("تعذر التحقق من المفتاح. ابدأ الدخول من جديد.", StatusCodes.Status401Unauthorized);
                }

                await access.SignInAsync(http, id, mfa: true, cancellationToken);
                return Results.NoContent();
            }));

        group.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(VendorService.Scheme);
            return Results.NoContent();
        });

        // المعامل الثاني مقصود: دالة بمعامل HttpContext وحده تُفهم RequestDelegate ويضيع جوابها.
        group.MapGet("/me", (HttpContext http, CancellationToken _) =>
            VendorGuard.UserAsync(http, user => Task.FromResult(Results.Ok(new
            {
                username = user.Username, displayName = user.DisplayName, role = user.Role, mfa = user.Mfa, passkeys = user.Passkeys, permissions = user.Permissions,
            }))));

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
            VendorGuard.OwnerAsync(http, async user =>
            {
                await vendors.UpdateAsync(licenseId, update.MaxBranches, update.MaxDevices, update.ExpiresAt, update.Note, Address(http), cancellationToken, VendorGuard.Actor(http, user), update.Reason);
                return Results.NoContent();
            }));

        group.MapPost("/licenses/{licenseId:guid}/suspend", (Guid licenseId, string? reason, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async user =>
            {
                await vendors.SetSuspendedAsync(licenseId, true, Address(http), cancellationToken, VendorGuard.Actor(http, user), reason);
                return Results.NoContent();
            }));

        group.MapPost("/licenses/{licenseId:guid}/resume", (Guid licenseId, string? reason, HttpContext http, VendorService vendors, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async user =>
            {
                await vendors.SetSuspendedAsync(licenseId, false, Address(http), cancellationToken, VendorGuard.Actor(http, user), reason);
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

    /// <summary>صفحات التراخيص القائمة كلها للمالك. موظف المبيعات لا يصل إليها.</summary>
    private static Task<IResult> Authorized(HttpContext http, Func<Guid, Task<IResult>> action) => VendorGuard.OwnerAsync(http, user => action(user.Id));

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
