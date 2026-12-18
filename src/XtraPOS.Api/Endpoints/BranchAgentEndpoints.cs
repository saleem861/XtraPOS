using Microsoft.Data.SqlClient;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Endpoints;

public static class BranchAgentEndpoints
{
    public static void MapBranchAgentEndpoints(this WebApplication app)
    {
        app.MapPost("/api/setup/branch-agents/pairing-codes", IssuePairingCode);
        app.MapGet("/api/setup/branch-agents", ListComputers);
        app.MapPost("/api/branch-agent/pair", Pair);
        app.MapPost("/api/branch-agent/heartbeat", Heartbeat);
        app.MapGet("/api/branch-agent/jobs", ClaimJob);
        app.MapPost("/api/branch-agent/jobs/{id:guid}/events", Report);
        app.MapPost("/api/branch-agent/membership/enrollment", PublishEnrollment);
        app.MapGet("/api/branch-agent/membership/enrollment/{token}", ReadPublishedEnrollment);
        app.MapPost("/api/branch-agent/membership/counter", PublishCounter);
        app.MapGet("/api/branch-agent/membership/counter/{token}", ReadPublishedCounter);
        app.MapPost("/api/branch-agent/membership/counter/{token}/consume", ConsumePublishedCounter);
        app.MapGet("/api/branch-agent/membership/card/{number}", ReadWalletCard);
        app.MapPost("/api/branch-agent/membership/card-code/{code}", RedeemWalletCode);
    }

    private static IResult IssuePairingCode(HttpContext http, BranchAgentRegistry registry, IHostEnvironment environment)
    {
        if (!AllowWizard(http, environment, out var failure))
        {
            return failure!;
        }

        var (code, expiresAt) = registry.IssuePairingCode(DateTimeOffset.UtcNow);
        return Results.Ok(new { code, expiresAt });
    }

    private static IResult ListComputers(HttpContext http, BranchAgentRegistry registry, IHostEnvironment environment)
    {
        if (!AllowWizard(http, environment, out var failure))
        {
            return failure!;
        }

        return Results.Ok(new { computers = registry.List(DateTimeOffset.UtcNow) });
    }

    private static IResult Pair(BranchAgentPairRequest? request, BranchAgentRegistry registry)
    {
        try
        {
            var (agentId, token) = registry.Pair(request?.Code, request?.MachineName, request?.Instances, DateTimeOffset.UtcNow);
            return Results.Ok(new { agentId, token });
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.BadRequest(new { message = exception.Message });
        }
    }

    private static IResult Heartbeat(HttpContext http, BranchAgentHeartbeatRequest? request, BranchAgentRegistry registry)
    {
        try
        {
            registry.Heartbeat(ReadBearer(http), request?.Instances, DateTimeOffset.UtcNow);
            return Results.NoContent();
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status401Unauthorized);
        }
    }

    private static IResult ClaimJob(HttpContext http, BranchAgentRegistry registry)
    {
        try
        {
            var job = registry.Claim(ReadBearer(http), DateTimeOffset.UtcNow);
            return job is null ? Results.NoContent() : Results.Ok(job);
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status401Unauthorized);
        }
    }

    private static IResult Report(Guid id, HttpContext http, BranchAgentEventRequest? request, BranchAgentRegistry registry)
    {
        try
        {
            registry.Report(
                ReadBearer(http),
                id,
                request?.Nonce,
                new BranchAgentProgress(
                    request?.Type ?? "",
                    request?.Step,
                    request?.State,
                    request?.Message,
                    request?.RemoteAgent == true,
                    request?.Type == "completed" ? BranchAgentLicenseOutcome.Sanitize(request.License) : null),
                DateTimeOffset.UtcNow);
            return Results.NoContent();
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.BadRequest(new { message = exception.Message });
        }
    }

    private static async Task<IResult> PublishEnrollment(HttpContext http, SharedEnrollmentPublish? request, BranchAgentRegistry registry, MembershipService membership, CancellationToken cancellationToken)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (request is null) return Results.BadRequest(new { message = "طلب التسجيل غير مكتمل." });
        try
        {
            await membership.SaveSharedEnrollmentAsync(request, cancellationToken);
            return Results.NoContent();
        }
        catch (MembershipException exception)
        {
            var status = exception.Code switch
            {
                "MEMBERSHIP_QR_EXPIRED" => StatusCodes.Status409Conflict,
                "MEMBERSHIP_SERVER_UNAVAILABLE" => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status400BadRequest,
            };
            return Results.Json(new { code = exception.Code }, statusCode: status);
        }
        catch (SqlException exception)
        {
            return Results.Json(new { code = "MEMBERSHIP_SQL_" + exception.Number }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ReadPublishedEnrollment(string token, HttpContext http, BranchAgentRegistry registry, MembershipService membership, CancellationToken cancellationToken)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        try
        {
            var view = await membership.ReadSharedEnrollmentAsync(token, cancellationToken);
            return view is null ? Results.NotFound() : Results.Ok(view);
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult PublishCounter(HttpContext http, SharedCounterPublish? request, BranchAgentRegistry registry, MembershipRelay relay)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (request?.Token is not string token || !MembershipLinks.IsEnrollmentToken(token))
        {
            return Results.BadRequest(new { message = "رمز الكاونتر غير مكتمل." });
        }

        relay.TouchCounter(token, DateTime.UtcNow, request.ShopName, request.BranchName, request.Card, request.Customer, request.BusinessId);
        return Results.NoContent();
    }

    /// <summary>البائع مسح الرمز المتغير من هاتف الزبون: الموقع يعيد رقم البطاقة ويلغي الرمز (مسح واحد).</summary>
    private static IResult RedeemWalletCode(string code, Guid? business, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay, MembershipPasskeyStore passkeys)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        // 4 خانات = «إدخال OTP» (لبطاقات شركة الفرع فقط)، و16 رقماً = الرمز الممسوح.
        var number = code.Length == 4 ? passkeys.RedeemShort(code, business ?? Guid.Empty, DateTime.UtcNow) : passkeys.Redeem(code, DateTime.UtcNow);
        if (number is null) return Results.NotFound();
        return Results.Ok(relay.ReadCard(number) ?? new MembershipWalletCardInfo(number, null, null));
    }

    private static IResult ReadWalletCard(string number, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        var card = relay.ReadCard(number);
        return card is null ? Results.NotFound() : Results.Ok(card);
    }

    private static IResult ReadPublishedCounter(string token, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        var view = relay.ReadCounter(token, DateTime.UtcNow);
        return view is null ? Results.NotFound() : Results.Ok(view);
    }

    private static IResult ConsumePublishedCounter(string token, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        relay.ClearCounterResult(token, DateTime.UtcNow);
        return Results.NoContent();
    }

    private static bool Authorize(HttpContext http, BranchAgentRegistry registry, out IResult? failure)
    {
        try
        {
            registry.Authorize(ReadBearer(http), DateTimeOffset.UtcNow);
            failure = null;
            return true;
        }
        catch (BranchAgentRejectedException exception)
        {
            failure = Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status401Unauthorized);
            return false;
        }
    }

    private static bool AllowWizard(HttpContext http, IHostEnvironment environment, out IResult? failure)
    {
        if (!InstallationState.IsConfigured(environment.ContentRootPath) || http.User.Identity?.IsAuthenticated == true)
        {
            failure = null;
            return true;
        }

        failure = Results.Json(new { message = "يلزم دخول مدير معتمد لربط جهاز الفرع." }, statusCode: StatusCodes.Status401Unauthorized);
        return false;
    }

    private static string? ReadBearer(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : null;
    }
}

public sealed class BranchAgentPairRequest
{
    public string? Code { get; set; }
    public string? MachineName { get; set; }
    public string[]? Instances { get; set; }
}

public sealed class BranchAgentHeartbeatRequest
{
    public string[]? Instances { get; set; }
}

public sealed class BranchAgentEventRequest
{
    public string? Nonce { get; set; }
    public string? Type { get; set; }
    public string? Step { get; set; }
    public string? State { get; set; }
    public string? Message { get; set; }
    public bool? RemoteAgent { get; set; }
    public BranchAgentLicenseOutcome? License { get; set; }
}
