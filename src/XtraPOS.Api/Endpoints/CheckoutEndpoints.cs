using XtraPOS.Api.Catalog;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

public static class CheckoutEndpoints
{
    public static void MapCheckoutEndpoints(this WebApplication app)
    {
        app.MapPost("/api/pos/checkout", CheckoutAsync);
        app.MapGet("/api/pos/checkout/offline-next-number", OfflineNextNumberAsync);
    }

    /// <summary>الحاسوب التابع: رقم الفاتورة التالي لنقطته، ليرقّم فواتيره دون اتصال. null لغيره.</summary>
    private static async Task<IResult> OfflineNextNumberAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (actor is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(new { next = await XtraPOS.Api.CentralHost.CentralFollowerRoute.NextSaleNumberAsync(actor.BranchId, cancellationToken) });
    }

    private static async Task<IResult> CheckoutAsync(
        CheckoutBody? request,
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CheckoutService checkout,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword)
        {
            return Results.Unauthorized();
        }

        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.PosSell, cancellationToken))
        {
            return Results.Forbid();
        }

        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (actor is null || request?.CartId is not Guid cartId || cartId == Guid.Empty)
        {
            return Results.Unauthorized();
        }

        OfflineSale? offline = null;
        if (request.Offline is { } sold && XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null)
        {
            offline = new OfflineSale(sold.SoldAt?.UtcDateTime ?? DateTime.UtcNow, sold.SaleNumber, sold.CashierUserId);
            // البيع دون اتصال يُسجَّل باسم من باع، ولو أرسله مستخدم آخر بعد عودة الاتصال، بشرط أن يملك صلاحية البيع.
            if (sold.CashierUserId is Guid cashier && cashier != actor.UserId)
            {
                if (!await permissions.HasPermissionAsync(cashier, PermissionCodes.PosSell, cancellationToken))
                {
                    return Results.Json(
                        new { code = "OFFLINE_CASHIER_FORBIDDEN", message = "من باع هذه الفاتورة دون اتصال لم يعد يملك صلاحية البيع." },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                actor = actor with { UserId = cashier };
            }
        }

        try
        {
            var result = await checkout.CheckoutAsync(
                actor,
                cartId,
                request.CustomerId,
                request.Lines ?? [],
                request.Payments ?? [],
                CheckoutFault.None,
                cancellationToken,
                request.PricingStepDown,
                offline,
                request.Offers,
                request.PricingStepDownLevels ?? 1);
            return result switch
            {
                CheckoutSucceeded succeeded => Results.Ok(succeeded.Sale),
                CheckoutPriceRejected changed => Results.Json(
                    new { code = CheckoutCodes.PriceChanged, message = "تغير سعر صنف أو أكثر", changes = changed.Changes },
                    statusCode: StatusCodes.Status409Conflict),
                _ => Results.StatusCode(StatusCodes.Status500InternalServerError),
            };
        }
        catch (CheckoutException exception)
        {
            return Results.Json(new { code = exception.Code, message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (AssortmentRuleException exception)
        {
            return Results.Json(
                new { code = exception.Code, message = exception.Message, itemId = exception.ItemId, itemNumber = exception.ItemNumber, itemName = exception.ItemName },
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (PricingException exception)
        {
            var status = exception.Code is PricingCodes.PriceNotFound or PricingCodes.ItemNotFound or PricingCodes.CustomerNotFound
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status409Conflict;
            return Results.Json(new { code = exception.Code, message = exception.Message }, statusCode: status);
        }
        catch (SalePaymentException exception)
        {
            return Results.Json(new { code = exception.Code, message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private sealed class CheckoutBody
    {
        public Guid? CartId { get; set; }
        public Guid? CustomerId { get; set; }
        public List<CheckoutLine>? Lines { get; set; }
        public List<CheckoutPaymentInput>? Payments { get; set; }
        public bool PricingStepDown { get; set; }
        /// <summary>درجات النزول حين PricingStepDown: 1 (رفض التحقق) أو 2 («متابعة البيع» برقم واتساب غير مسجل).</summary>
        public int? PricingStepDownLevels { get; set; }
        public OfflineBody? Offline { get; set; }
        public List<XtraPOS.Api.Offers.CheckoutOfferInput>? Offers { get; set; }
    }

    /// <summary>بيع تم على الحاسوب التابع دون اتصال: وقته الفعلي، ورقم فاتورته المطبوع، ومن باعه.</summary>
    private sealed class OfflineBody
    {
        public DateTimeOffset? SoldAt { get; set; }
        public long? SaleNumber { get; set; }
        public Guid? CashierUserId { get; set; }
    }
}
