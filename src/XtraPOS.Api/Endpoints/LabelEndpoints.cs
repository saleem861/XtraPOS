using System.Text.Json;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Labels;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «طباعة الباركود»، لمن يرى الأصناف.
/// GET  /api/labels/items?text=  بحث بالرقم أو الاسم
/// POST /api/labels/items        أصناف بمعرّفاتها وبسعر اليوم
/// GET  /api/labels/jobs         سجل الطباعة
/// POST /api/labels/jobs         تسجيل ما أُرسل إلى الطابعة
/// /api/labels/tickets           تسليم الملصقات لأداة ويندوز (LabelTickets). بعد الإنشاء يكفي الرمز السري، لأن الأداة بلا دخول.
/// </summary>
public static class LabelEndpoints
{
    public static void MapLabelEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/labels");
        group.MapGet("/items", (string? text, HttpContext http, AuthService auth, PermissionService permissions, LabelService labels, CancellationToken token) =>
            ViewerAsync(http, auth, permissions, actor => labels.SearchAsync(actor, text, token), token));
        group.MapPost("/items", (ItemsBody? body, HttpContext http, AuthService auth, PermissionService permissions, LabelService labels, CancellationToken token) =>
            ViewerAsync(http, auth, permissions, actor => labels.ItemsAsync(actor, body?.ItemIds, token), token));
        group.MapGet("/jobs", (DateTime? before, HttpContext http, AuthService auth, PermissionService permissions, LabelService labels, CancellationToken token) =>
            ViewerAsync(http, auth, permissions, actor => labels.JobsAsync(actor, before, token), token));
        group.MapPost("/jobs", (LabelJobRequest? body, HttpContext http, AuthService auth, PermissionService permissions, LabelService labels, CancellationToken token) =>
            ViewerAsync(http, auth, permissions, actor => labels.SaveJobAsync(actor, body ?? new(Guid.Empty, null, null, null, null, null), token), token));
        group.MapPost("/tickets", (JsonElement body, HttpContext http, AuthService auth, PermissionService permissions, CancellationToken token) =>
            ViewerAsync(http, auth, permissions, _ => LabelTickets.Issue(body, DateTime.UtcNow) is { } ticket
                ? Task.FromResult<object>(new { ticket })
                : throw new InventoryException("الملصقات أكثر من المسموح في المرة الواحدة. اطبعها على دفعات.", StatusCodes.Status400BadRequest), token));
        MapTicketEndpoints(group);
    }

    public static void MapTicketEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/tickets/{ticket}", (string ticket) =>
            LabelTickets.Take(ticket, DateTime.UtcNow) is { } body ? Results.Text(body, "application/json", System.Text.Encoding.UTF8) : Results.NotFound());
        group.MapPost("/tickets/{ticket}/result", (string ticket, LabelTicketResult body) =>
            LabelTickets.Finish(ticket, body, DateTime.UtcNow) ? Results.NoContent() : Results.NotFound());
        group.MapGet("/tickets/{ticket}/state", (string ticket) =>
        {
            var (state, result) = LabelTickets.State(ticket, DateTime.UtcNow);
            return Results.Ok(new { state, result });
        });
        group.MapPost("/tickets/{ticket}/cancel", (string ticket) => Results.Ok(new { cancelled = LabelTickets.Cancel(ticket, DateTime.UtcNow) }));
    }

    public sealed record ItemsBody(IReadOnlyList<Guid>? ItemIds);

    private static async Task<IResult> ViewerAsync(
        HttpContext http, AuthService auth, PermissionService permissions, Func<PosDeviceContext, Task<object>> action, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.ItemsView) && !codes.Contains(PermissionCodes.SystemAdminister))
        {
            return Results.Json(new { message = "ليست لديك صلاحية عرض الأصناف." }, statusCode: StatusCodes.Status403Forbidden);
        }

        if (await auth.GetPosDeviceContextAsync(http, cancellationToken) is not { } actor) return Results.Unauthorized();
        try
        {
            return Results.Ok(await action(actor));
        }
        catch (InventoryException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (Microsoft.Data.SqlClient.SqlException)
        {
            return Results.Json(new { message = "تعذر الوصول إلى قاعدة البيانات الآن. أعد المحاولة." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
