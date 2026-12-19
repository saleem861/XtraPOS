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
        app.MapPost("/api/customers/membership-routing/events", RecordAsync);
        app.MapGet("/api/customers/membership-routing/events", ReportAsync);
        app.MapGet("/api/pos/membership-routing/{customerId:guid}", DecideAsync);
    }

    private static async Task<IResult> RulesAsync(HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingService routing, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: false, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var set = await routing.RulesAsync(caller.Context!.BusinessId, cancellationToken);
        return Results.Ok(new { rules = set.Rules, excluded = set.Excluded ?? [], allMembers = set.AllMembers, continueWithDiscount = set.ContinueWithDiscount, set.IsDefault, set.UpdatedAt, set.UpdatedByName, canManage = caller.CanManage, maxRules = MembershipRoutingRules.MaxRules });
    }

    private static async Task<IResult> SaveAsync(RulesBody? body, HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingService routing, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: true, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.Json(new { message = "الطلب فارغ." }, statusCode: StatusCodes.Status400BadRequest);
        try
        {
            return Results.Ok(await routing.SaveAsync(caller.Context!, body.Rules ?? [], body.Excluded, body.AllMembers ?? true, cancellationToken, body.ContinueWithDiscount ?? true));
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

    private static async Task<IResult> RecordAsync(MembershipRoutingEventInput? body, HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingEventLog log, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: false, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.Json(new { message = "الطلب فارغ." }, statusCode: StatusCodes.Status400BadRequest);
        try
        {
            await log.RecordAsync(caller.Context!, body, cancellationToken);
            return Results.Ok(new { recorded = true });
        }
        catch (MembershipRoutingException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>«التدقيق والمراجعة ← التحقق»: لمن يراجع الجرار أو يدير الزبائن.</summary>
    private static async Task<IResult> ReportAsync(string? from, string? to, Guid? branchId, HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingEventLog log, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains(PermissionCodes.CashDrawerReview) && !codes.Contains(PermissionCodes.CustomersManage))
            return Results.Forbid();
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        var today = MembershipCalendar.Today();
        var start = DateOnly.TryParse(from, out var a) ? a : today;
        var end = DateOnly.TryParse(to, out var b) ? b : today;
        if (end < start) (start, end) = (end, start);
        if (end.DayNumber - start.DayNumber > 92) start = end.AddDays(-92);
        var rows = await log.ReportAsync(context.BusinessId, start, end, branchId, cancellationToken);
        return Results.Ok(new { from = start, to = end, rows });
    }

    private static async Task<IResult> DecideAsync(Guid customerId, HttpContext http, AuthService auth, PermissionService permissions, MembershipRoutingService routing, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, manage: false, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var decision = await routing.DecideAsync(caller.Context!.BusinessId, customerId, cancellationToken);
        var continueWithDiscount = await routing.ContinueWithDiscountAsync(caller.Context!.BusinessId, cancellationToken);
        return Results.Ok(new { action = decision.Action, required = decision.Required, ruleName = decision.RuleName, hasMembership = decision.HasMembership, continueWithDiscount });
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
        public bool? ContinueWithDiscount { get; set; }
    }
}
