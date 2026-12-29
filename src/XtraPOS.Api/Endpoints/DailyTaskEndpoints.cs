using XtraPOS.Api.DailyTasks;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «سجل المهمات اليومية»: كل مستخدم لمهامه فقط. «متابعة المهمات»: المدير لكل الفروع والمشرف لفروعه. النماذج والإعدادات: المدير.
/// </summary>
public static class DailyTaskEndpoints
{
    public static void MapDailyTaskEndpoints(this WebApplication app)
    {
        var mine = app.MapGroup("/api/daily-tasks");
        mine.MapGet("/mine", (DateOnly? day, HttpContext http, AuthService auth, DailyTaskService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.MineAsync(actor, day, token), token));
        mine.MapPost("/items/{id:guid}", (Guid id, DailyTaskService.ActRequest body, HttpContext http, AuthService auth, DailyTaskService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.ActAsync(actor, id, body, token), token));

        mine.MapPost("/items/{id:guid}/files", (Guid id, DailyTaskService.FileRequest body, HttpContext http, AuthService auth, DailyTaskService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.UploadAsync(actor, id, body, token), token));
        mine.MapGet("/files/{id:guid}", (Guid id, bool? thumb, HttpContext http, AuthService auth, DailyTaskService service, CancellationToken token) =>
            SelfAsync(http, auth, async actor => await service.FileAsync(actor, null, id, thumb == true, token), token));

        mine.MapPost("/shift", (DailyTaskService.AnswerRequest body, HttpContext http, AuthService auth, DailyTaskService service, CancellationToken token) =>
            SelfAsync(http, auth, actor => service.AnswerShiftAsync(actor, body, token), token));

        var manage = app.MapGroup("/api/daily-tasks/manage");
        manage.MapGet("/day", (DateOnly? day, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.DayAsync(actor, all, day, token), token));
        manage.MapGet("/items/{id:guid}/events", (Guid id, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.EventsAsync(actor, all, id, token), token));
        manage.MapPost("/items/{id:guid}", (Guid id, DailyTaskService.ManageRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.ManageAsync(actor, all, id, body, token), token));
        manage.MapGet("/report", (DateOnly? from, DateOnly? to, Guid? branch, Guid? employee, int? priority, Guid? template, bool? detail, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.ReportAsync(actor, all, from, to, branch, employee, priority, template, detail == true, token), token));
        manage.MapGet("/alerts", (HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.AlertsAsync(actor, all, token), token));
        manage.MapPost("/absent", (DailyTaskService.AbsentRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.AbsentAsync(actor, all, body, token), token));
        manage.MapPost("/shift", (DailyTaskService.ShiftRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.ReviewShiftAsync(actor, all, body, token), token));
        manage.MapPost("/urgent", (DailyTaskService.UrgentRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.UrgentAsync(actor, all, body, token), token));
        manage.MapGet("/files/{id:guid}", (Guid id, bool? thumb, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, async (actor, all) => await service.FileAsync(actor, all, id, thumb == true, token), token));
        manage.MapGet("/setup", (HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SetupAsync(actor, all, token), token));
        manage.MapPut("/settings", (DailyTaskSettings body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SaveSettingsAsync(actor, all, body, token), token));
        manage.MapPost("/excluded", (DailyTaskService.ExcludeRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.ExcludeAsync(actor, all, body, token), token));
        manage.MapPut("/templates", (DailyTaskService.TemplateRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SaveTemplateAsync(actor, all, body, token), token));
        manage.MapPost("/templates/{id:guid}/state", (Guid id, DailyTaskService.StateRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.SetStateAsync(actor, all, id, body, token), token));
        manage.MapPost("/preview", (DailyTaskService.PreviewRequest body, HttpContext http, AuthService auth, PermissionService permissions, DailyTaskService service, CancellationToken token) =>
            LeadAsync(http, auth, permissions, (actor, all) => service.PreviewAsync(actor, all, body, token), token));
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
        if (SalesTargetEndpoints.LeadKind(codes, current.Roles.Select(role => (role.RoleCode, role.RoleName))) is not bool all)
        {
            return Results.Json(new { message = "متابعة المهمات للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return actor is null ? Results.Unauthorized() : await RunAsync(() => action(actor, all));
    }

    private static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return await action() is var result && result is DailyTaskService.FileContent file ? Results.File(file.Bytes, file.Type) : Results.Ok(result);
        }
        catch (DailyTaskException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }
}
