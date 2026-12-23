using XtraPOS.Api.Attendance;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «دوامي»: كل مستخدم داخل لدوامه هو فقط. «إدارة الدوام» و«إعدادات الدوام»: المدير لكل الفروع والمشرف لفروعه.
/// </summary>
public static class AttendanceEndpoints
{
    public sealed record ExportBody(string? Title, List<string>? Meta, List<string>? Headers, List<List<string>>? Rows);

    public static void MapAttendanceEndpoints(this WebApplication app)
    {
        var mine = app.MapGroup("/api/attendance");
        mine.MapGet("/mine", (DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.MineAsync(actor, from, to, token), token));
        mine.MapPost("/punch", (AttendanceService.PunchRequest body, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.PunchAsync(actor, body, token, () => ConfirmAsync(http, actor, body.Passkey, token)), token));
        mine.MapPost("/passkey", (HttpContext http, AuthService auth, CancellationToken token) =>
            SelfAsync(http, auth, actor => PasskeyAsync(http, actor, token), token));
        mine.MapPost("/requests", (AttendanceService.CorrectionRequest body, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.RequestAsync(actor, body, token), token));
        mine.MapPost("/requests/{id:guid}/cancel", (Guid id, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.CancelRequestAsync(actor, id, token), token));
        mine.MapPost("/requests/seen", (HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.SeenAsync(actor, token), token));
        mine.MapPost("/export", ExportAsync);

        var manage = app.MapGroup("/api/attendance/manage");
        manage.MapGet("/", (DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.ManageAsync(actor, all, from, to, token), token));
        manage.MapGet("/log", (DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.LogAsync(actor, all, from, to, token), token));
        manage.MapPost("/requests/{id:guid}/decide", (Guid id, AttendanceService.DecisionRequest body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.DecideAsync(actor, all, id, body, token), token));
        manage.MapPost("/periods", (AttendanceService.ManualRequest body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.ManualAsync(actor, all, body, token), token));
        manage.MapPost("/periods/{id:guid}/void", (Guid id, AttendanceService.VoidRequest body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.VoidAsync(actor, all, id, body, token), token));
        manage.MapGet("/settings", (string? scope, Guid? id, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SettingsAsync(actor, all, scope, id, token), token));
        manage.MapPut("/settings", (string? scope, Guid? id, DateOnly? from, Dictionary<string, AttendanceSettingValue> body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SaveSettingsAsync(actor, all, body, scope, id, from, token), token));
        manage.MapPut("/groups", (AttendanceService.GroupRequest body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SaveGroupAsync(actor, all, body, token), token));
        manage.MapPost("/groups/{id:guid}/remove", (Guid id, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.RemoveGroupAsync(actor, all, id, token), token));
    }

    /// <summary>
    /// تأكيد الحركة ببصمة الهاتف: available على الهواتف المربوطة فقط، وenabled إن كان للموظف بصمة على هذا الهاتف.
    /// </summary>
    private static async Task<object> PasskeyAsync(HttpContext http, PosDeviceContext actor, CancellationToken cancellationToken)
    {
        if (CentralHostEndpoints.Passkeys(http) is not { } passkeys) return new { available = false, enabled = false };
        var options = await passkeys.PunchOptionsAsync(actor.DeviceId, actor.UserId, cancellationToken);
        return options is null
            ? new { available = true, enabled = false }
            : new { available = true, enabled = true, challenge = options.Value.Challenge, rpId = CentralHostEndpoints.RelyingParty(http), credentials = options.Value.Credentials };
    }

    /// <summary>من له بصمة على هذا الهاتف لا تُسجَّل حركته إلا بها. جهاز بلا بصمة: السحب وحده يكفي.</summary>
    private static async Task ConfirmAsync(HttpContext http, PosDeviceContext actor, AttendanceService.PunchPasskey? proof, CancellationToken cancellationToken)
    {
        if (CentralHostEndpoints.Passkeys(http) is not { } passkeys) return;
        if (proof is null)
        {
            var (exists, fresh) = await passkeys.FindAsync(actor.DeviceId, actor.UserId, cancellationToken);
            if (!exists || fresh) return;
            throw new AttendanceException("أكّد ببصمتك لتسجيل الدوام.", StatusCodes.Status403Forbidden, new { fingerprint = true });
        }

        try
        {
            await passkeys.VerifyAsync(
                "attendance", actor.UserId, actor.DeviceId, proof.Challenge ?? "", proof.CredentialId ?? "", CentralHostEndpoints.ClientText(proof.ClientDataJSON),
                proof.AuthenticatorData ?? "", proof.Signature ?? "", CentralHostEndpoints.RelyingParty(http), CentralHostEndpoints.PasskeyOrigins(http), cancellationToken);
        }
        catch (Exception exception) when (exception is PasskeyRejectedException or CentralHostException)
        {
            throw new AttendanceException(exception.Message, StatusCodes.Status403Forbidden, new { fingerprint = true });
        }
    }

    /// <summary>ملف Excel لما هو معروض في الشاشة نفسها (كتقارير المبيعات).</summary>
    private static async Task<IResult> ExportAsync(ExportBody body, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        if (body.Headers is not { Count: > 0 and <= 30 } headers || body.Rows is not { Count: <= 20000 } rows || rows.Any(row => row.Count > headers.Count))
        {
            return Results.BadRequest(new { message = "بيانات التصدير غير صالحة." });
        }

        var bytes = SalesInquiryEndpoints.Workbook([body.Title ?? "الدوام", .. body.Meta ?? []], [.. headers], rows.Select(row => (IReadOnlyList<string>)row).ToList());
        return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "attendance.xlsx");
    }

    private static async Task<IResult> SelfAsync(HttpContext http, AuthService auth, Func<PosDeviceContext, Task<object>> action, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return actor is null ? Results.Unauthorized() : await RunAsync(() => action(actor));
    }

    private static async Task<IResult> LeadAsync(HttpContext http, AuthService auth, PermissionService permissions, Func<PosDeviceContext, bool, Task<object>> action, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        // نفس تعريف المدير والمشرف في «أهداف البائعين» و«شكاوى الزبائن».
        if (SalesTargetEndpoints.LeadKind(codes, current.Roles.Select(role => (role.RoleCode, role.RoleName))) is not bool all)
        {
            return Results.Json(new { message = "إدارة الدوام للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return actor is null ? Results.Unauthorized() : await RunAsync(() => action(actor, all));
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
