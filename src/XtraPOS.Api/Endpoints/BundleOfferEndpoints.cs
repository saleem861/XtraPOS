using XtraPOS.Api.Offers;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>«العروض والحزم»: الضبط والتقرير للمدير والمشرف (كالأهداف)، والعروض العاملة لمن يبيع.</summary>
public static class BundleOfferEndpoints
{
    public static void MapBundleOfferEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/offers");
        group.MapGet("/", (HttpContext http, AuthService auth, PermissionService permissions, BundleOffersService offers, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, profit) => offers.ConfigAsync(actor, profit, token), token));
        group.MapPost("/", (BundleOffersService.OfferRequest? body, HttpContext http, AuthService auth, PermissionService permissions, BundleOffersService offers, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, profit) => offers.SaveAsync(actor, body ?? new(), profit, token), token));
        group.MapPut("/{offerId:guid}/active", (Guid offerId, ActiveBody? body, HttpContext http, AuthService auth, PermissionService permissions, BundleOffersService offers, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, profit) => offers.SetStateAsync(actor, offerId, body?.Active ?? false, false, profit, token), token));
        group.MapDelete("/{offerId:guid}", (Guid offerId, HttpContext http, AuthService auth, PermissionService permissions, BundleOffersService offers, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, profit) => offers.SetStateAsync(actor, offerId, null, true, profit, token), token));
        group.MapGet("/items", (string? q, HttpContext http, AuthService auth, PermissionService permissions, BundleOffersService offers, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, profit) => offers.SearchItemsAsync(actor, q, profit, token), token));
        group.MapGet("/report", (DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, PermissionService permissions, BundleOffersService offers, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, profit) => offers.ReportAsync(actor, from, to, profit, token), token));
        group.MapGet("/current", (HttpContext http, AuthService auth, PermissionService permissions, BundleOffersService offers, CancellationToken token) =>
            SalesTargetEndpoints.SellerAsync(http, auth, permissions, actor => offers.CurrentAsync(actor, token), token));
    }

    public sealed record ActiveBody(bool Active);

    private static async Task<IResult> LeadAsync(
        HttpContext http, AuthService auth, PermissionService permissions, Func<PosDeviceContext, bool, Task<object>> action, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        return await SalesTargetEndpoints.LeadAsync(
            http, auth, permissions, (actor, _) => action(actor, EffectivePermissions.CanSeeProfit(codes)), cancellationToken);
    }
}
