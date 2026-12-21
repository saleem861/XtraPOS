using XtraPOS.Api.Catalog;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;
using XtraPOS.Api.Transfers;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «تحويل بضاعة» بين الفروع. صلاحية Transfers.Manage (المدير والمشرف) أو System.Administer.
/// إعداد «تأكيد استلام التحويل» للمدير والمشرف فقط، وهو واحد للشركة كلها.
/// </summary>
public static class TransferEndpoints
{
    public const string Manage = "Transfers.Manage";

    public static void MapTransferEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/transfers");

        group.MapGet("/setup", (HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, access) => service.SetupAsync(actor, access.CanManageSettings, token)));
        group.MapGet("", (DateOnly? from, DateOnly? to, Guid? branchId, Guid? fromBranchId, Guid? toBranchId, string? status, bool? incoming, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, _) => service.ListAsync(actor, from, to, branchId, status, incoming == true, token, fromBranchId, toBranchId)));
        group.MapGet("/{transferId:guid}", (Guid transferId, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, access) => service.GetAsync(actor, transferId, access.IsAdmin, token)));
        group.MapPost("", (TransferService.SaveRequest? body, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, access) => service.SaveAsync(actor, body ?? new(), access.IsAdmin, token)));
        group.MapDelete("/{transferId:guid}", (Guid transferId, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, _) => service.DeleteAsync(actor, transferId, token)));
        group.MapPost("/{transferId:guid}/send", (Guid transferId, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, access) => service.SendAsync(actor, transferId, access.IsAdmin, token)));
        // تحويل ثُبّت دون اتصال على الجهاز التابع: حفظ وتثبيت معاً برقم من الجهاز (يُرسل من الصفحة أو في الخلفية).
        group.MapPost("/{transferId:guid}/offline-send", (Guid transferId, TransferService.SaveRequest? body, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, access) => service.OfflineSendAsync(actor, transferId, body ?? new(), access.IsAdmin, token)));
        group.MapPost("/{transferId:guid}/receive", (Guid transferId, TransferService.ReceiveRequest? body, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, access) => service.ReceiveAsync(actor, transferId, body ?? new(), access.IsAdmin, token)));
        group.MapPost("/{transferId:guid}/unsend", (Guid transferId, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, access) => service.UnsendAsync(actor, transferId, access.IsAdmin, token)));
        group.MapGet("/{transferId:guid}/export", async (Guid transferId, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
        {
            byte[]? bytes = null;
            string? fileName = null;
            var result = await Run(http, auth, permissions, token, async (actor, _) =>
            {
                (fileName, bytes) = await service.ExportAsync(actor, transferId, token);
                return new { };
            });
            if (bytes is null || fileName is null) return result;
            http.Response.Headers["X-Export-File-Name"] = Uri.EscapeDataString(fileName);
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
        });
        group.MapGet("/items", (string? search, Guid? fromBranchId, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, _) => service.ItemsAsync(actor, search, fromBranchId, token)));

        // كمية فرعٍ (المستلِم) لأصناف التحويل: تُطلب بالخلفية بعد إدخال الصنف فلا تؤخر الإدخال.
        group.MapGet("/quantities", (Guid? branchId, string? itemIds, HttpContext http, AuthService auth, PermissionService permissions, TransferService service, CancellationToken token) =>
            Run(http, auth, permissions, token, (actor, _) => service.QuantitiesAsync(actor, branchId, itemIds, token)));

        // الإعداد في «القيم الأولية»: القراءة لمن يفتح الشاشة، والتعديل للمدير والمشرف.
        group.MapGet("/settings", (HttpContext http, AuthService auth, TransferService service, CancellationToken token) =>
            RunSettings(http, auth, token, false, (actor, canManage) => service.SettingsAsync(actor, canManage, token)));
        group.MapPut("/settings", (TransferService.SettingsRequest? body, HttpContext http, AuthService auth, TransferService service, CancellationToken token) =>
            RunSettings(http, auth, token, true, (actor, _) => service.SaveSettingsAsync(actor, body ?? new(), token)));
    }

    private sealed record Access(bool IsAdmin, bool CanManageSettings);

    private static bool IsAdmin(CurrentUserResponse user) =>
        user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)
        || user.Roles.Any(role => role.RoleCode == RoleCodes.Admin);

    private static bool CanManageSettings(CurrentUserResponse user) =>
        IsAdmin(user) || user.Roles.Any(role => role.RoleCode == RoleCodes.Supervisor);

    private static async Task<IResult> Run(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken,
        Func<PosDeviceContext, Access, Task<object>> action)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains(Manage))
        {
            return Results.Json(new { message = "ليست لديك صلاحية لتحويل البضاعة." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        return await ExecuteAsync(() => action(context, new Access(IsAdmin(current), CanManageSettings(current))));
    }

    private static async Task<IResult> RunSettings(
        HttpContext http,
        AuthService auth,
        CancellationToken cancellationToken,
        bool write,
        Func<PosDeviceContext, bool, Task<object>> action)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var canManage = CanManageSettings(current);
        if (write && !canManage)
        {
            return Results.Json(new { message = "تغيير هذا الإعداد للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        return await ExecuteAsync(() => action(context, canManage));
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (TransferException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (InventoryException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (StockPostingException)
        {
            return Results.Json(new { message = "تعذر تحديث المخزون. لم يتغير شيء." }, statusCode: StatusCodes.Status409Conflict);
        }
    }
}
