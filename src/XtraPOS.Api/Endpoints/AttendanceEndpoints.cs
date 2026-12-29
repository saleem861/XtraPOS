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

    public sealed record PlaceBody(decimal Latitude, decimal Longitude);

    public static void MapAttendanceEndpoints(this WebApplication app)
    {
        var mine = app.MapGroup("/api/attendance");
        mine.MapGet("/mine", (DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.MineAsync(actor, from, to, token), token));
        mine.MapPost("/punch", (AttendanceService.PunchRequest body, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.PunchAsync(actor, body, token, new(http.Connection.RemoteIpAddress, () => ConfirmAsync(http, actor, body.Passkey, token))), token));
        mine.MapPost("/passkey", (HttpContext http, AuthService auth, CancellationToken token) =>
            SelfAsync(http, auth, actor => PasskeyAsync(http, actor, token), token));
        mine.MapPost("/requests", (AttendanceService.CorrectionRequest body, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.RequestAsync(actor, body, token), token));
        mine.MapPost("/requests/{id:guid}/cancel", (Guid id, HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.CancelRequestAsync(actor, id, token), token));
        mine.MapPost("/requests/seen", (HttpContext http, AuthService auth, AttendanceService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.SeenAsync(actor, token), token));
        mine.MapPost("/export", ExportAsync);

        // من يبيع ولم يسجل حضوره، وجواله الذي يصله التنبيه.
        mine.MapPost("/sale-notice", (HttpContext http, AuthService auth, SaleNoticeService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.StartAsync(actor, token), token));
        mine.MapGet("/sale-notice", (HttpContext http, AuthService auth, SaleNoticeService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.CheckAsync(actor, token), token));
        mine.MapPost("/sale-notice/dismiss", (HttpContext http, AuthService auth, SaleNoticeService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.DismissAsync(actor, token), token));
        mine.MapPost("/sale-notice/phone", (HttpContext http, AuthService auth, SaleNoticeService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.AskPhoneAsync(actor, token), token));
        mine.MapGet("/push", (HttpContext http, AuthService auth, SaleNoticeService service, CancellationToken token) =>
            SelfAsync(http, auth, _ => service.KeyAsync(token), token));
        mine.MapPost("/push", (SaleNoticeService.PushRequest body, HttpContext http, AuthService auth, SaleNoticeService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.SubscribeAsync(actor, body, token), token));

        var manage = app.MapGroup("/api/attendance/manage");
        manage.MapGet("/", (DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all, onlyRequests) => service.ManageAsync(actor, all, from, to, token, onlyRequests), service, token));
        manage.MapGet("/alerts", (HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all, onlyRequests) => service.AlertsAsync(actor, all, token, onlyRequests), service, token));
        manage.MapGet("/log", (DateOnly? from, DateOnly? to, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.LogAsync(actor, all, from, to, token), token));
        manage.MapPost("/requests/{id:guid}/decide", (Guid id, AttendanceService.DecisionRequest body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all, _) => service.DecideAsync(actor, all, id, body, token), service, token));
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

        // «طبيعة العمل» في «إدارة المستخدمين»
        manage.MapGet("/pay", (HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.PayAsync(actor, all, token), token));
        manage.MapPut("/pay/{id:guid}", (Guid id, AttendanceService.PayRequest body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SavePayAsync(actor, all, id, body, token), token));

        // «التحقق والرقابة»
        manage.MapGet("/qr", (Guid? branch, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.QrAsync(actor, all, branch, token), token));
        manage.MapGet("/network", (HttpContext http, AuthService auth, PermissionService permissions, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (_, _) => Task.FromResult<object>(new { address = AttendanceProofRules.Plain(http.Connection.RemoteIpAddress)?.ToString() }), token));
        manage.MapPut("/branches/{id:guid}/location", (Guid id, PlaceBody body, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SetLocationAsync(actor, all, id, body.Latitude, body.Longitude, token), token));
        manage.MapPost("/employees/{id:guid}/reset-pin", (Guid id, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.ResetPinAsync(actor, all, id, token), token));
        manage.MapGet("/photos/{id:guid}", (Guid id, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, async (actor, all) => await service.ImageAsync(actor, all, id, evidence: false, token), token));
        manage.MapGet("/requests/{id:guid}/evidence", (Guid id, HttpContext http, AuthService auth, PermissionService permissions, AttendanceService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, async (actor, all, _) => await service.ImageAsync(actor, all, id, evidence: true, token), service, token));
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
    private static async Task<bool> ConfirmAsync(HttpContext http, PosDeviceContext actor, AttendanceService.PunchPasskey? proof, CancellationToken cancellationToken)
    {
        if (CentralHostEndpoints.Passkeys(http) is not { } passkeys) return false;
        if (proof is null)
        {
            var (exists, fresh) = await passkeys.FindAsync(actor.DeviceId, actor.UserId, cancellationToken);
            if (!exists || fresh) return false;
            throw new AttendanceException("أكّد ببصمتك لتسجيل الدوام.", StatusCodes.Status403Forbidden, new { fingerprint = true });
        }

        try
        {
            await passkeys.VerifyAsync(
                "attendance", actor.UserId, actor.DeviceId, proof.Challenge ?? "", proof.CredentialId ?? "", CentralHostEndpoints.ClientText(proof.ClientDataJSON),
                proof.AuthenticatorData ?? "", proof.Signature ?? "", CentralHostEndpoints.RelyingParty(http), CentralHostEndpoints.PasskeyOrigins(http), cancellationToken);
            return true;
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

    private static Task<IResult> LeadAsync(HttpContext http, AuthService auth, PermissionService permissions, Func<PosDeviceContext, bool, Task<object>> action, CancellationToken cancellationToken) =>
        LeadAsync(http, auth, permissions, (actor, all, _) => action(actor, all), null, cancellationToken);

    /// <param name="approvers">ليس null: يدخل أيضاً «مسؤول بديل للموافقة»، بنطاق فروعه وللطلبات فقط (الوسيط الثالث true).</param>
    private static async Task<IResult> LeadAsync(
        HttpContext http, AuthService auth, PermissionService permissions, Func<PosDeviceContext, bool, bool, Task<object>> action, AttendanceService? approvers, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        // نفس تعريف المدير والمشرف في «أهداف البائعين» و«شكاوى الزبائن».
        var lead = SalesTargetEndpoints.LeadKind(codes, current.Roles.Select(role => (role.RoleCode, role.RoleName)));
        if (lead is null && approvers is null) return Results.Json(new { message = "إدارة الدوام للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (actor is null) return Results.Unauthorized();
        if (lead is bool all) return await RunAsync(() => action(actor, all, false));
        return await RunAsync(async () => await approvers!.IsApproverAsync(actor, cancellationToken)
            ? await action(actor, false, true)
            : throw new AttendanceException("إدارة الدوام للمدير والمشرف فقط.", StatusCodes.Status403Forbidden));
    }

    private static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            // صورة تسجيل أو إثبات: تُسلَّم كملف لا كبيانات، ولا تُحفظ في المتصفح.
            return await action() is var result && result is ValueTuple<byte[], string> image ? Results.File(image.Item1, image.Item2) : Results.Ok(result);
        }
        catch (AttendanceException exception)
        {
            return Results.Json(new { message = exception.Message, details = exception.Details }, statusCode: exception.StatusCode);
        }
    }
}
