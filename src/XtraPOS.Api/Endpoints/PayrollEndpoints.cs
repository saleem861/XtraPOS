using XtraPOS.Api.Attendance;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Payroll;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>«مستحقاتي» لكل موظف عن نفسه، و«الرواتب والمستحقات» لمن له صلاحيتها. كل مسار يفحص صلاحيته هو.</summary>
public static class PayrollEndpoints
{
    public static void MapPayrollEndpoints(this WebApplication app)
    {
        var mine = app.MapGroup("/api/payroll/mine");
        mine.MapGet("/summary", (HttpContext http, PayrollService service, CancellationToken token) => SelfAsync(http, actor => service.MineSummaryAsync(actor, token), token));
        mine.MapGet("/", (HttpContext http, PayrollService service, CancellationToken token) => SelfAsync(http, actor => service.AccountAsync(actor, actor.UserId, null, true, token), token));
        mine.MapGet("/documents/{id:guid}", (Guid id, HttpContext http, PayrollService service, CancellationToken token) => SelfAsync(http, actor => service.ReadDocumentAsync(actor, id, true, token), token));
        mine.MapPost("/documents/{id:guid}/challenge", (Guid id, HttpContext http, PayrollService service, CancellationToken token) =>
            SelfAsync(http, async actor => await service.ChallengeAsync(actor, id, await KeysAsync(http, actor, token), CentralHostEndpoints.RelyingParty(http), token), token));
        mine.MapPost("/documents/{id:guid}/sign", (Guid id, PayrollService.SignRequest body, HttpContext http, PayrollService service, CancellationToken token) =>
            SelfAsync(http, async actor => await service.SignAsync(actor, id, body, await KeysAsync(http, actor, token), CentralHostEndpoints.RelyingParty(http), CentralHostEndpoints.PasskeyOrigins(http), token), token));
        mine.MapPost("/documents/{id:guid}/respond", (Guid id, PayrollService.RespondRequest body, HttpContext http, PayrollService service, CancellationToken token) => SelfAsync(http, actor => service.RespondAsync(actor, id, body, token), token));
        mine.MapPost("/objections", (PayrollService.RespondRequest body, HttpContext http, PayrollService service, CancellationToken token) => SelfAsync(http, actor => service.RespondAsync(actor, null, body, token), token));
        mine.MapPost("/link", (LinkBody body, HttpContext http, PayrollService service, CancellationToken token) => SelfAsync(http, actor => service.OpenLinkAsync(actor, body.Token ?? "", token), token));

        var manage = app.MapGroup("/api/payroll/manage");
        manage.MapGet("/current", (DateOnly? through, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.CurrentAsync(actor, through, token), token));
        manage.MapGet("/waiting", (HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.WaitingAsync(actor, token), token));
        manage.MapGet("/employees/{id:guid}", (Guid id, DateOnly? through, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.AccountAsync(actor, id, through, false, token), token));
        manage.MapPost("/preview", (PayrollService.PreviewRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.PreviewAsync(actor, body, token), token));
        manage.MapPost("/approve", (PayrollService.ApproveRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.ApproveAsync(actor, body, token), token));
        manage.MapPost("/slips/{id:guid}/cancel", (Guid id, PayrollService.ReasonRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.CancelSlipAsync(actor, id, body, token), token));

        manage.MapPost("/pay", (PayrollService.PayMoneyRequest body, HttpContext http, PayrollService service, CancellationToken token) =>
            LeadAsync(http, body.Kind == "Advance" ? PermissionCodes.PayrollAdvances : PermissionCodes.PayrollPay, (actor, _) => service.PayAsync(actor, body, token), token));
        manage.MapPost("/payments/{id:guid}/confirm", (Guid id, ConfirmBody body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollPay, (actor, _) => service.ConfirmAsync(actor, id, body.Reference, token), token));
        manage.MapPost("/payments/{id:guid}/reverse", (Guid id, PayrollService.ReasonRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollPay, (actor, _) => service.ReverseAsync(actor, id, body, token), token));

        manage.MapPost("/items", (PayrollService.ItemRequest body, HttpContext http, PayrollService service, CancellationToken token) =>
            LeadAsync(http, PermissionCodes.PayrollPrepare, (actor, codes) => service.AddItemAsync(actor, Has(codes, PermissionCodes.PayrollApprove), body, token), token));
        manage.MapPost("/items/{id:guid}/decide", (Guid id, PayrollService.DecisionRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.DecideItemAsync(actor, id, body, token), token));
        manage.MapPost("/advances/opening", (PayrollService.OpeningAdvanceRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollAdvances, (actor, _) => service.OpeningAdvanceAsync(actor, body, token), token));
        manage.MapPut("/advances/{id:guid}", (Guid id, PayrollService.AdvancePlanRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollAdvances, (actor, _) => service.PlanAdvanceAsync(actor, id, body, token), token));
        manage.MapPost("/advances/{id:guid}/repay", (Guid id, PayrollService.RepayRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollAdvances, (actor, _) => service.RepayAdvanceAsync(actor, id, body, token), token));

        manage.MapGet("/jobs", (HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollSettings, (actor, _) => service.JobsAsync(actor, token), token, PermissionCodes.PayrollPay));
        manage.MapPut("/jobs/{id:guid}", (Guid id, PayrollService.Employment body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollSettings, (actor, _) => service.SaveJobAsync(actor, id, body, token), token));
        manage.MapPost("/allowances", (PayrollService.AllowanceRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.AddAllowanceAsync(actor, body, token), token));
        manage.MapPost("/allowances/{id:guid}/end", (Guid id, PayrollService.EndRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.EndAllowanceAsync(actor, id, body, token), token));
        manage.MapPost("/leaves", (PayrollService.LeaveRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.AddLeaveAsync(actor, body, token), token));
        manage.MapPost("/leaves/{id:guid}/cancel", (Guid id, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.CancelLeaveAsync(actor, id, token), token));
        manage.MapPost("/excuses", (PayrollService.ExcuseRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.ExcuseAsync(actor, body, token), token));
        manage.MapGet("/employees/{id:guid}/legacy", (Guid id, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.LegacyAsync(actor, id, token), token));
        manage.MapGet("/settings", (HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.ReadSettingsAsync(actor, token), token));
        manage.MapPut("/settings", (PayrollSettings body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollSettings, (actor, _) => service.SaveSettingsAsync(actor, body, token), token));

        manage.MapGet("/documents", (DateOnly? from, DateOnly? to, Guid? employee, string? kind, string? ack, int? number, HttpContext http, PayrollService service, CancellationToken token) =>
            LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.ArchiveAsync(actor, new(from, to, employee, kind, ack, number), token), token));
        manage.MapGet("/documents/{id:guid}", (Guid id, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollView, (actor, _) => service.ReadDocumentAsync(actor, id, false, token), token));
        manage.MapPost("/documents/{id:guid}/link", (Guid id, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollPay, (actor, _) => service.LinkAsync(actor, id, PageUrl(http), token), token));
        manage.MapPost("/documents/{id:guid}/paper", (Guid id, PayrollService.ReasonRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollPay, (actor, _) => service.PaperAsync(actor, id, body, token), token));
        manage.MapPost("/documents/{id:guid}/verify", (Guid id, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollAudit, (actor, _) => service.VerifyAsync(actor, id, token), token));
        manage.MapPost("/objections/{id:guid}/reply", (Guid id, PayrollService.ReasonRequest body, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollApprove, (actor, _) => service.ReplyAsync(actor, id, body, token), token));
        manage.MapGet("/log", (Guid? employee, long? before, HttpContext http, PayrollService service, CancellationToken token) => LeadAsync(http, PermissionCodes.PayrollAudit, (actor, _) => service.LogViewAsync(actor, employee, before, token), token));
    }

    public sealed record LinkBody(string? Token);

    public sealed record ConfirmBody(string? Reference);

    private static bool Has(IReadOnlyList<string> codes, string code) => codes.Contains(PermissionCodes.SystemAdminister) || codes.Contains(code);

    /// <summary>بصمات الموظف على هذا الجهاز. null: الموقع بلا منصة بصمات (جهاز واحد مستقل)، فلا توقيع إلكتروني عليه.</summary>
    private static async Task<IReadOnlyList<PayrollService.SigningKey>?> KeysAsync(HttpContext http, PosDeviceContext actor, CancellationToken cancellationToken) =>
        CentralHostEndpoints.Passkeys(http) is { } passkeys
            ? (await passkeys.KeysAsync(actor.DeviceId, actor.UserId, cancellationToken)).Select(key => new PayrollService.SigningKey(key.Credential, key.X, key.Y)).ToList()
            : null;

    /// <summary>عنوان الموقع الذي يصله هاتف الموظف، أو null إن كان النظام على هذا الجهاز وحده بلا موقع آمن.</summary>
    private static string? PageUrl(HttpContext http) =>
        http.RequestServices.GetService<XtraPOS.Api.Membership.MembershipService>() is { } membership && MembershipEndpoints.PhonePage(http, membership, "/?payslip=") is { } url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;

    private static async Task<IResult> SelfAsync(HttpContext http, Func<PosDeviceContext, Task<object>> action, CancellationToken cancellationToken)
    {
        var auth = http.RequestServices.GetRequiredService<AuthService>();
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return actor is null ? Results.Unauthorized() : await RunAsync(() => action(actor));
    }

    private static async Task<IResult> LeadAsync(HttpContext http, string permission, Func<PosDeviceContext, IReadOnlyList<string>, Task<object>> action, CancellationToken cancellationToken, string? orPermission = null)
    {
        var auth = http.RequestServices.GetRequiredService<AuthService>();
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await http.RequestServices.GetRequiredService<PermissionService>().GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!Has(codes, permission) && (orPermission is null || !Has(codes, orPermission))) return Results.Json(new { message = "ليست لك صلاحية هذا الإجراء في الرواتب." }, statusCode: StatusCodes.Status403Forbidden);
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return actor is null ? Results.Unauthorized() : await RunAsync(() => action(actor, codes));
    }

    private static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (AttendanceException exception)
        {
            return Results.Json(new { message = exception.Message, details = exception.Details }, statusCode: exception.StatusCode);
        }
    }
}
