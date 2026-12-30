using XtraPOS.Api.Catalog;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Purchases;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «الفواتير والتجار»، المرحلة 1. صلاحية واحدة على الخادم: Purchases.Manage (Admin وSupervisor)، أو System.Administer.
/// الفاتورة في قاعدة هذا الجهاز. التثبيت وإلغاؤه يقرآن كميات الشركة من المركز.
/// </summary>
public static class PurchaseEndpoints
{
    public const string Manage = "Purchases.Manage";

    public static void MapPurchaseEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/purchases");

        group.MapGet("/invoices", (DateOnly? from, DateOnly? to, string? supplier, string? status, string? search, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.ListAsync(actor, from, to, supplier, status, search, token)));
        group.MapGet("/invoices/{invoiceId:guid}", (Guid invoiceId, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.GetAsync(actor, invoiceId, token)));
        group.MapPost("/invoices/new", (HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.CreateAsync(actor, token)));
        // quick=true: الحفظ التلقائي من الشاشة، الرد بلا معلومات الأصناف من المركز (أسرع).
        group.MapPost("/invoices", (PurchaseService.SaveRequest? body, bool? quick, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.SaveAsync(actor, body ?? new(), token, quick == true)));
        group.MapDelete("/invoices/{invoiceId:guid}", (Guid invoiceId, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.DeleteAsync(actor, invoiceId, token)));
        group.MapPost("/invoices/{invoiceId:guid}/approve", (Guid invoiceId, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.ApproveAsync(actor, invoiceId, token)));
        group.MapPost("/invoices/{invoiceId:guid}/unapprove", (Guid invoiceId, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.UnapproveAsync(actor, invoiceId, token)));
        group.MapGet("/suppliers", (HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.SuppliersAsync(actor, token)));
        group.MapGet("/suppliers/balance", (string? name, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.SupplierBalanceAsync(actor, name, token)));
        group.MapGet("/returns/sources", (string? supplier, Guid? itemId, Guid? exclude, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.ReturnSourcesAsync(actor, supplier, itemId, exclude, token)));
        group.MapGet("/items", (string? search, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.ItemsAsync(actor, search, token)));
        // «الأصناف ← تكلفة صنف»: البحث (exact = «مطابقة»)، ثم توريدات الصنف، ثم «عرض الفاتورة».
        group.MapGet("/item-costs/search", (string? text, bool? exact, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, _ => service.ItemCostSearchAsync(text, exact != false, token)));
        group.MapGet("/item-costs", (Guid? itemId, string? number, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.ItemCostsAsync(actor, itemId, number, token)));
        group.MapGet("/item-costs/invoices/{invoiceId:guid}", (Guid invoiceId, HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, actor => service.ItemCostInvoiceAsync(actor, invoiceId, token)));
        group.MapPost("/central/retry", (HttpContext http, AuthService auth, PermissionService permissions, PurchaseService service, CancellationToken token) =>
            Run(http, auth, permissions, token, _ => service.RetryCentralAsync(token)));
    }

    private static async Task<IResult> Run(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken,
        Func<PosDeviceContext, Task<object>> action)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains(Manage))
        {
            return Results.Json(new { message = "ليست لديك صلاحية للفواتير والتجار." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        try
        {
            return Results.Ok(await action(context));
        }
        catch (PurchaseException exception)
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
