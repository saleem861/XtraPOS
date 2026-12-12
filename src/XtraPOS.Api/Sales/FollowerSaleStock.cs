using System.Security.Cryptography;
using System.Text;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Sales;

/// <summary>
/// بيع من حاسوب «الفرع التابع» على قاعدة المركز (قرار المالك 12 ديسمبر 2026: «على المركز فوراً، والفرع يأخذ الفرق»).
/// لكل صنف مالك للمخزون في الفاتورة: حركة بيع على رصيد المركز للفرع (BranchStockSnapshots)، وطلب تصحيح
/// بالفارق يأخذه حاسوب الفرع في أول مزامنة، كما في تصحيحات المركز. لا حركة مخزون فرعية على المركز.
/// </summary>
public static class FollowerSaleStock
{
    public sealed record StockChange(Guid ItemId, decimal Delta);

    /// <summary>فارق المخزون لكل صنف مالك: البيع يُنقص، والإرجاع داخل الفاتورة (كمية سالبة) يزيد.</summary>
    public static IReadOnlyList<StockChange> Changes(IEnumerable<CheckoutService.PreparedLine> lines) =>
        lines
            .GroupBy(line => line.StockOwnerItemId)
            .Select(group => new StockChange(group.Key, -group.Sum(line => line.StockOwnerQuantity)))
            .Where(change => change.Delta != 0m)
            .OrderBy(change => change.ItemId)
            .ToArray();

    /// <summary>
    /// طلب التصحيح لا يقبل كمية سالبة: المعدودة والمفترضة تُختاران بحيث يكون الفارق هو فارق البيع.
    /// بيع 3: مفترض 3، معدود 0 ← الفارق −3. إرجاع 2: مفترض 0، معدود 2 ← الفارق +2.
    /// </summary>
    public static (decimal Counted, decimal Expected) CorrectionFor(decimal delta) =>
        delta < 0m ? (0m, -delta) : (delta, 0m);

    /// <summary>معرّف ثابت لكل صنف في الفاتورة: إعادة المحاولة لا تكرر الخصم.</summary>
    public static Guid RequestId(Guid saleId, Guid itemId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"follower-sale|{saleId:N}|{itemId:N}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    public static string Reason(int posNumber, long saleNumber) =>
        $"بيع من النقطة التابعة {posNumber} (فاتورة {saleNumber})";

    public static async Task PostAsync(
        StockPostingSession session,
        PosDeviceContext actor,
        Guid saleId,
        long saleNumber,
        int posNumber,
        IEnumerable<CheckoutService.PreparedLine> lines,
        CancellationToken cancellationToken)
    {
        await CentralStock.RequireReadyAsync(session.Connection, session.Transaction, cancellationToken);
        foreach (var change in Changes(lines))
        {
            var (counted, expected) = CorrectionFor(change.Delta);
            await CentralStock.PostCorrectionAsync(
                session.Connection,
                session.Transaction,
                new CentralStock.CorrectionInput(
                    actor.BranchId,
                    change.ItemId,
                    RequestId(saleId, change.ItemId),
                    change.Delta < 0m ? StockSourceTypes.Sale : StockSourceTypes.SaleReturn,
                    saleId,
                    counted,
                    expected,
                    Reason(posNumber, saleNumber),
                    actor.UserId,
                    actor.DisplayName),
                cancellationToken);
        }
    }
}
