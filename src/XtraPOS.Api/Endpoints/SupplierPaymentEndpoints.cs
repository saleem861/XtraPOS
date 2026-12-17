using Microsoft.AspNetCore.Http.HttpResults;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Purchases;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «دفع التجار»، المرحلة 2. الدفع والاستعلام بصلاحية Purchases.Manage، وإلغاء الدفعة بصلاحية مستقلة Purchases.ReversePayment.
/// System.Administer تشمل الاثنتين. الدفعات تُكتب على المركز وحده.
/// </summary>
public static class SupplierPaymentEndpoints
{
    public const string ReversePayment = "Purchases.ReversePayment";

    public static void MapSupplierPaymentEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/purchases/payments");

        group.MapGet("/statement", (string? supplier, HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
            Run(http, auth, permissions, PurchaseEndpoints.Manage, token, actor => service.StatementAsync(actor, supplier, token)));
        group.MapGet("/banks", (HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
            Run(http, auth, permissions, PurchaseEndpoints.Manage, token, actor => service.BanksAsync(actor, token)));
        group.MapPost("/banks", (SupplierPaymentService.BankRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
            Run(http, auth, permissions, PurchaseEndpoints.Manage, token, actor => service.AddBankAsync(actor, body ?? new(), token)));
        group.MapPost("/banks/{bankId:guid}/books", (Guid bankId, SupplierPaymentService.BookRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
            Run(http, auth, permissions, PurchaseEndpoints.Manage, token, actor => service.AddBookAsync(actor, bankId, body ?? new(), token)));
        group.MapPost("/{paymentId:guid}/image", (Guid paymentId, SupplierPaymentService.ImageRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
            Run(http, auth, permissions, PurchaseEndpoints.Manage, token, actor => service.SetImageAsync(actor, paymentId, body ?? new(), token)));
        group.MapGet("/{paymentId:guid}/image", async (Guid paymentId, HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
        {
            object? found = null;
            var result = await Run(http, auth, permissions, PurchaseEndpoints.Manage, token, async actor =>
            {
                found = await service.GetImageAsync(actor, paymentId, token);
                return new { };
            });
            if (found is ValueTuple<byte[], string> image) return Results.File(image.Item1, image.Item2);
            return result is Ok<object> ? Results.Json(new { message = "لا توجد صورة لهذه الدفعة." }, statusCode: StatusCodes.Status404NotFound) : result;
        });
        group.MapPost("/", (SupplierPaymentService.PayRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
            Run(http, auth, permissions, PurchaseEndpoints.Manage, token, actor => service.PayAsync(actor, body ?? new(), token)));
        group.MapPost("/{paymentId:guid}/reverse", (Guid paymentId, SupplierPaymentService.ReverseRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SupplierPaymentService service, CancellationToken token) =>
            Run(http, auth, permissions, ReversePayment, token, actor => service.ReverseAsync(actor, paymentId, body ?? new(), token)));
    }

    private static async Task<IResult> Run(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        string required,
        CancellationToken cancellationToken,
        Func<PosDeviceContext, Task<object>> action)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains(required))
        {
            var message = required == ReversePayment ? "ليست لديك صلاحية إلغاء دفعة تاجر." : "ليست لديك صلاحية للفواتير والتجار.";
            return Results.Json(new { message }, statusCode: StatusCodes.Status403Forbidden);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        try
        {
            return Results.Ok(await action(context));
        }
        catch (PurchaseException exception)
        {
            return exception.Code is null
                ? Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode)
                : Results.Json(new { message = exception.Message, code = exception.Code }, statusCode: exception.StatusCode);
        }
        catch (InventoryException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }
}
