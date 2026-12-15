using XtraPOS.Api.Membership;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «توجيه التحقق»: قراءة القواعد لمن يبيع أو يرى الزبائن، وتعديلها لمن يدير الزبائن أو النظام،
/// والقرار لزبون في البيع لمن يبيع.
/// </summary>
public static class MembershipRoutingEndpoints
{
    public static void MapMembershipRoutingEndpoints(this WebApplication app)
    {
        app.MapGet("/api/customers/membership-routing", RulesAsync);
        app.MapPut("/api/customers/membership-routing", SaveAsync);
        app.MapPost("/api/customers/membership-routing/preview", PreviewAsync);
        app.MapGet("/api/pos/membership-routing/{customerId:guid}", DecideAsync);
    }

    private static async Task<IResult> RulesAsync(HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingService routing, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: false, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var set = await routing.RulesAsync(caller.Context!.BusinessId, cancellationToken);
        return Results.Ok(new { rules = set.Rules, excluded = set.Excluded ?? [], allMembers = set.AllMembers, set.IsDefault, set.UpdatedAt, set.UpdatedByName, canManage = caller.CanManage, maxRules = MembershipRoutingRules.MaxRules });
    }

    private static async Task<IResult> SaveAsync(RulesBody? body, HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingService routing, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: true, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.Json(new { message = "الطلب فارغ." }, statusCode: StatusCodes.Status400BadRequest);
        try
        {
            return Results.Ok(await routing.SaveAsync(caller.Context!, body.Rules ?? [], body.Excluded, body.AllMembers ?? true, cancellationToken));
        }
        catch (MembershipRoutingException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> PreviewAsync(RulesBody? body, HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingService routing, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: true, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            var (rows, total) = await routing.PreviewAsync(caller.Context!.BusinessId, body?.Rules ?? [], body?.Excluded, body?.AllMembers ?? true, cancellationToken);
            return Results.Ok(new { customers = rows, total, limit = MembershipRoutingService.PreviewLimit });
        }
        catch (MembershipRoutingException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> DecideAsync(Guid customerId, HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingService routing, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: false, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var decision = await routing.DecideAsync(caller.Context!.BusinessId, customerId, cancellationToken);
        return Results.Ok(new { action = decision.Action, required = decision.Required, ruleName = decision.RuleName, hasMembership = decision.HasMembership });
    }

    private static async Task<(IResult? Result, PosDeviceContext? Context, bool CanManage)> CallerAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        bool manage,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (Results.Unauthorized(), null, false);
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        bool Has(string code) => codes.Contains(PermissionCodes.SystemAdminister) || codes.Contains(code);
        var canManage = Has(PermissionCodes.CustomersManage);
        var allowed = manage ? canManage : Has(PermissionCodes.PosSell) || Has(PermissionCodes.CustomersView);
        if (!allowed) return (Results.Forbid(), null, false);
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null, false) : (null, context, canManage);
    }

    private sealed class RulesBody
    {
        public List<MembershipRoutingRule>? Rules { get; set; }
        public List<Guid>? Excluded { get; set; }
        public bool? AllMembers { get; set; }
    }
}
