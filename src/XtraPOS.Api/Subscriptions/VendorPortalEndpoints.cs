using Microsoft.Extensions.Options;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public sealed record ReasonBody(string? Reason);
public sealed record PasskeyOptionsBody(string? Password);
public sealed record PasskeyRegisterBody(string? Name, PasskeyAnswer Answer);
public sealed record AlertBody(string? Key);
public sealed record NoticeDaysBody(IReadOnlyList<int>? Days);
public sealed record PlanBody(Plan Plan, string? Reason);
public sealed record OfferBody(Offer Offer, string? Reason);

/// <summary>إضافات بوابة المالك وموظفي المبيعات تحت ‎/api/vendor. كل صلاحية تُفحص على الخادم في كل طلب.</summary>
public static class VendorPortalEndpoints
{
    public static void MapVendorPortalEndpoints(this RouteGroupBuilder group)
    {
        // المفاتيح (Passkeys) لأي مستخدم.
        group.MapGet("/passkeys", (HttpContext http, VendorAccess access, CancellationToken cancellationToken) =>
            VendorGuard.UserAsync(http, async user => Results.Ok(await access.PasskeysAsync(user.Id, cancellationToken))));
        group.MapPost("/passkeys/options", (PasskeyOptionsBody body, HttpContext http, VendorAccess access, CancellationToken cancellationToken) =>
            VendorGuard.UserAsync(http, async user => Results.Ok(await access.RegisterOptionsAsync(user, body.Password, PortalSecurity.RelyingParty(http), cancellationToken))));
        group.MapPost("/passkeys", (PasskeyRegisterBody body, HttpContext http, VendorAccess access, CancellationToken cancellationToken) =>
            VendorGuard.UserAsync(http, async user =>
            {
                await access.RegisterAsync(user, body.Name, body.Answer, PortalSecurity.RelyingParty(http), PortalSecurity.Origins(http), VendorGuard.Actor(http, user), cancellationToken);
                await access.SignInAsync(http, user.Id, mfa: true, cancellationToken);
                return Results.NoContent();
            }));
        group.MapDelete("/passkeys/{id}", (string id, HttpContext http, VendorAccess access, CancellationToken cancellationToken) =>
            VendorGuard.UserAsync(http, async user =>
            {
                await access.RemoveAsync(user, id, VendorGuard.Actor(http, user), cancellationToken);
                return Results.NoContent();
            }));

        // ---------------------------------------------------------------- المالك: قراءة
        group.MapGet("/dashboard", (HttpContext http, VendorAdminService admin, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async user => Results.Ok(new { totals = await admin.DashboardAsync(cancellationToken), readiness = await admin.ReadinessAsync(user.Passkeys > 0, cancellationToken), alerts = await admin.AlertsAsync(cancellationToken) })));
        group.MapGet("/payments", (string? status, HttpContext http, VendorAdminService admin, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async _ => Results.Ok(await admin.PaymentsAsync(status, cancellationToken))));
        group.MapGet("/audit", (HttpContext http, VendorAdminService admin, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async _ => Results.Ok(await admin.AuditAsync(cancellationToken))));
        group.MapGet("/ledger", (HttpContext http, VendorAdminService admin, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async _ => Results.Ok(await admin.LedgerAsync(cancellationToken))));
        group.MapGet("/offers", (HttpContext http, PortalCatalog catalog, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async _ => Results.Ok(await catalog.OffersAsync(cancellationToken))));
        group.MapGet("/notice-days", (HttpContext http, PortalCatalog catalog, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async _ => Results.Ok(new { days = await catalog.NoticeDaysAsync(cancellationToken) })));
        group.MapGet("/sales-users", (HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async _ => Results.Ok((await sales.UsersAsync(cancellationToken)).Where(user => user.Role == VendorAccess.Sales))));
        group.MapPost("/alerts/resolve", (AlertBody body, HttpContext http, VendorAdminService admin, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async user =>
            {
                await admin.ResolveAlertAsync(body.Key ?? "", VendorGuard.Actor(http, user), cancellationToken);
                return Results.NoContent();
            }));

        // ---------------------------------------------------------------- المالك: مال وصلاحيات (بمفتاح الحماية)
        group.MapPost("/plans", (PlanBody body, HttpContext http, PortalCatalog catalog, CancellationToken cancellationToken) =>
            VendorGuard.ProtectedAsync(http, async user => Results.Ok(new { id = await catalog.SavePlanAsync(body.Plan, body.Reason, VendorGuard.Actor(http, user), cancellationToken) })));
        group.MapPost("/offers", (OfferBody body, HttpContext http, PortalCatalog catalog, CancellationToken cancellationToken) =>
            VendorGuard.ProtectedAsync(http, async user => Results.Ok(new { id = await catalog.SaveOfferAsync(body.Offer, body.Reason, VendorGuard.Actor(http, user), cancellationToken) })));
        group.MapPut("/notice-days", (NoticeDaysBody body, HttpContext http, PortalCatalog catalog, CancellationToken cancellationToken) =>
            VendorGuard.ProtectedAsync(http, async user =>
            {
                await catalog.SaveNoticeDaysAsync(body.Days ?? [], VendorGuard.Actor(http, user), cancellationToken);
                return Results.NoContent();
            }));
        group.MapPost("/sales-users", (SalesUserInput body, HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.ProtectedAsync(http, async user => Results.Ok(new { id = await sales.SaveUserAsync(body, VendorGuard.Actor(http, user), cancellationToken) })));
        group.MapPost("/commissions/{orderId:guid}/pay", (Guid orderId, HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.ProtectedAsync(http, async user =>
            {
                await sales.PayCommissionAsync(orderId, VendorGuard.Actor(http, user), cancellationToken);
                return Results.NoContent();
            }));
        group.MapPost("/payments/{id:guid}/{action:regex(^(accept|refund|dispute|undispute)$)}", (Guid id, string action, ReasonBody body, HttpContext http, PortalPaymentService payments, CancellationToken cancellationToken) =>
            VendorGuard.ProtectedAsync(http, async user =>
            {
                var actor = VendorGuard.Actor(http, user);
                switch (action)
                {
                    case "accept": await payments.AcceptReviewAsync(id, body.Reason, actor, cancellationToken); break;
                    case "refund": await payments.RefundAsync(id, body.Reason, actor, cancellationToken); break;
                    default: await payments.SetDisputedAsync(id, action == "dispute", body.Reason, actor, cancellationToken); break;
                }

                return Results.NoContent();
            }));
        group.MapPost("/payments/{id:guid}/check", (Guid id, HttpContext http, PortalPaymentService payments, CancellationToken cancellationToken) =>
            VendorGuard.OwnerAsync(http, async _ =>
            {
                await payments.CheckNowAsync(id, cancellationToken);
                return Results.NoContent();
            }));
        group.MapPost("/licenses/{licenseId:guid}/claim-link", (Guid licenseId, ReasonBody body, HttpContext http, PortalLicenseService licenses, PlatformDatabase platform, IOptions<SubscriptionOptions> options, CancellationToken cancellationToken) =>
            VendorGuard.ProtectedAsync(http, async user =>
            {
                if (string.IsNullOrWhiteSpace(body.Reason)) throw new PlatformException("اكتب السبب: ربط أول مرة، أو استعادة حساب بعد التحقق من صاحبه.");
                var actor = VendorGuard.Actor(http, user);
                var (token, expiresAt) = await licenses.IssueClaimAsync(licenseId, actor.Name, null, cancellationToken);
                await using var connection = await platform.OpenAsync(cancellationToken);
                await AdminLog.WriteAsync(connection, null, actor, "ClaimLinkIssued", licenseId.ToString(), body.Reason, null, null, cancellationToken);
                return Results.Ok(new { url = PortalEndpoints.ClaimUrl(options.Value, token), expiresAt });
            }));

        // ---------------------------------------------------------------- المبيعات (والمالك يرى الجميع)
        group.MapGet("/plans", (HttpContext http, PortalCatalog catalog, CancellationToken cancellationToken) =>
            VendorGuard.UserAsync(http, async user => Results.Ok((await catalog.PlansAsync(cancellationToken)).Where(plan => user.IsOwner || plan.IsActive))));
        group.MapGet("/leads", (HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.SalesAsync(http, "Leads", async user => Results.Ok(await sales.LeadsAsync(Own(user), cancellationToken))));
        group.MapPost("/leads", (LeadInput body, HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.SalesAsync(http, "Leads", async user => Results.Ok(new { id = await sales.SaveLeadAsync(user.Id, Own(user), body, cancellationToken) })));
        group.MapPost("/leads/{id:guid}/link", (Guid id, HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.SalesAsync(http, "Leads", async user =>
            {
                var (url, expiresAt) = await sales.CreateLinkAsync(id, Own(user), cancellationToken);
                return Results.Ok(new { url, expiresAt });
            }));
        group.MapGet("/sales-customers", (HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.SalesAsync(http, "Customers", async user => Results.Ok(await sales.CustomersAsync(user.Id, cancellationToken))));
        group.MapGet("/commissions", (HttpContext http, SalesService sales, CancellationToken cancellationToken) =>
            VendorGuard.SalesAsync(http, "Commissions", async user => Results.Ok(await sales.CommissionsAsync(Own(user), cancellationToken))));
    }

    private static Guid? Own(VendorUserState user) => user.IsOwner ? null : user.Id;
}

/// <summary>درجات الدخول لصفحة البائع: أي مستخدم، المالك، المالك بمفتاح الحماية، صلاحية مبيعات محددة.</summary>
public static class VendorGuard
{
    public static Actor Actor(HttpContext http, VendorUserState user) => new(user.Username, PortalSecurity.Address(http));

    public static Task<IResult> UserAsync(HttpContext http, Func<VendorUserState, Task<IResult>> action) => RunAsync(http, _ => null, action);

    public static Task<IResult> OwnerAsync(HttpContext http, Func<VendorUserState, Task<IResult>> action) =>
        RunAsync(http, user => user.IsOwner ? null : Problem("هذه الصفحة للمالك فقط.", StatusCodes.Status403Forbidden), action);

    public static Task<IResult> ProtectedAsync(HttpContext http, Func<VendorUserState, Task<IResult>> action) =>
        RunAsync(http, user => !user.IsOwner ? Problem("هذه العملية للمالك فقط.", StatusCodes.Status403Forbidden)
            : !user.Mfa ? Results.Json(new { message = "فعّل مفتاح الحماية أولاً من «الأمان»، فهذه العملية تحتاجه.", code = "MFA_REQUIRED" }, statusCode: StatusCodes.Status403Forbidden)
            : null, action);

    public static Task<IResult> SalesAsync(HttpContext http, string permission, Func<VendorUserState, Task<IResult>> action) =>
        RunAsync(http, user => user.IsOwner || user.Permissions.Contains(permission) ? null : Problem("لا تملك هذه الصلاحية.", StatusCodes.Status403Forbidden), action);

    private static async Task<IResult> RunAsync(HttpContext http, Func<VendorUserState, IResult?> refuse, Func<VendorUserState, Task<IResult>> action)
    {
        try
        {
            var user = await http.RequestServices.GetRequiredService<VendorAccess>().CurrentAsync(http, http.RequestAborted);
            if (user is null) return Problem("يرجى تسجيل دخول البائع.", StatusCodes.Status401Unauthorized);
            return refuse(user) ?? await action(user);
        }
        catch (PlatformException exception)
        {
            return Problem(exception.Message, exception.Status);
        }
        catch (PortalException exception)
        {
            return Problem(PortalTexts.Of(exception.Code, "ar"), exception.Status);
        }
        catch (PaymentProviderException)
        {
            return Problem("مزود الدفع لا يجيب الآن. حاول بعد قليل.", StatusCodes.Status502BadGateway);
        }
    }

    public static IResult Problem(string message, int status) => Results.Json(new { message }, statusCode: status);

    /// <summary>طلبات التعديل على صفحة البائع من صفحات الموقع نفسه فقط.</summary>
    public static async ValueTask<object?> SameOriginAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        PortalSecurity.IsSameOrigin(context.HttpContext.Request) ? await next(context) : Problem("طلب غير مقبول. أعد فتح الصفحة.", StatusCodes.Status403Forbidden);
}
