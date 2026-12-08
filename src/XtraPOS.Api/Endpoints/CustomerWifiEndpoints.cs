using XtraPOS.Api.Security;
using XtraPOS.Api.Wifi;

namespace XtraPOS.Api.Endpoints;

/// <summary>م4: زر «إنترنت» في شاشة البيع، ورمز الشبكة على شاشة الزبون.</summary>
public static class CustomerWifiEndpoints
{
    public static void MapCustomerWifiEndpoints(this WebApplication app)
    {
        app.MapGet("/api/pos/wifi", ReadAsync);
        app.MapGet("/api/pos/wifi/networks", NetworksAsync);
        app.MapPut("/api/pos/wifi", SaveAsync);
    }

    /// <summary>تغيير الشبكة وإظهارها وإخفاؤها: للمدير والمشرف فقط.</summary>
    private static bool CanManage(CurrentUserResponse user) =>
        user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)
        || user.Roles.Any(role => role.RoleCode is RoleCodes.Admin or RoleCodes.Supervisor);

    private static async Task<IResult> ReadAsync(HttpContext http, AuthService auth, CustomerWifiStore store, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        var settings = await store.ReadAsync(cancellationToken);
        return Results.Ok(new
        {
            ssid = settings?.Ssid ?? "",
            password = settings?.Password ?? "",
            security = settings?.Security ?? "WPA",
            visible = settings?.Visible ?? false,
            canManage = CanManage(current),
        });
    }

    private static async Task<IResult> NetworksAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (!CanManage(current)) return Results.Json(new { message = "للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        return Results.Ok(new { networks = await CustomerWifiStore.ScanAsync(cancellationToken) });
    }

    private static async Task<IResult> SaveAsync(HttpContext http, AuthService auth, CustomerWifiStore store, CustomerWifiRequest? request, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (!CanManage(current)) return Results.Json(new { message = "تغيير الإنترنت للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        if (request is null) return Results.BadRequest(new { message = "بيانات الشبكة ناقصة." });
        try
        {
            var settings = CustomerWifiRules.Clean(request);
            await store.SaveAsync(settings, cancellationToken);
            return Results.Ok(new { saved = true });
        }
        catch (CustomerWifiException exception)
        {
            return Results.BadRequest(new { message = exception.Message });
        }
    }
}
