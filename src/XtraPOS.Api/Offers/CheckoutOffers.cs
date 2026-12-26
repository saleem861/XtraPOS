using Microsoft.Data.SqlClient;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Offers;

/// <summary>عرض طبّقته شاشة البيع على السلة، كما وصل في طلب البيع. العدد والخصم سالبان للمرتجع.</summary>
public sealed class CheckoutOfferInput
{
    public Guid OfferId { get; init; }
    public int Count { get; init; }
    public decimal Discount { get; init; }
}

/// <summary>
/// تطبيق العروض على أسطر البيع المسعّرة. الخادم يعيد الحساب من تعريف العرض: إن اختلف عمّا أرسلته الشاشة يُرفض البيع
/// لتُحدَّث السلة. بلا عروض في الطلب لا يُطبَّق شيء (المبلغ الذي رآه البائع هو المبلغ المسجل).
/// البيع دون اتصال تمّ وقُبض ثمنه: يُسجَّل بخصمه كما بيع ولو تغيّر العرض بعدها.
/// </summary>
public static class CheckoutOffers
{
    public const string ChangedCode = "OFFERS_CHANGED";
    public const string ChangedMessage = "تغيّرت العروض منذ فتح الفاتورة. حُدّثت السلة: راجع المجموع ثم أتمم البيع.";

    public sealed record Outcome(List<CheckoutService.PreparedLine> Lines, IReadOnlyList<BundleOfferStore.SaleOffer> Offers);

    public static async Task<Outcome> ApplyAsync(
        SqlConnection connection,
        PosDeviceContext actor,
        List<CheckoutService.PreparedLine> lines,
        IReadOnlyList<CheckoutOfferInput>? claimed,
        OfflineSale? offline,
        CancellationToken cancellationToken)
    {
        if (claimed is null || claimed.Count == 0) return new Outcome(lines, []);
        if (!await BundleOfferStore.ReadyAsync(connection, cancellationToken)) throw Changed();
        var all = (await BundleOfferStore.ReadAsync(connection, actor.BusinessId, cancellationToken, withDeleted: offline is not null)).Select(row => row.Offer).ToList();
        var branchName = await BundleOfferStore.BranchNameAsync(connection, actor.BranchId, cancellationToken);
        var utc = offline?.SoldAt(DateTime.UtcNow) ?? DateTime.UtcNow;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Endpoints.SalesInquiryEndpoints.BusinessZone()));
        var running = offline is null
            ? all.Where(offer => BundleOfferRules.RunsOn(offer, day, actor.BranchId, branchName))
            // قد يكون العرض أُوقف بعد البيع وقبل وصول الفاتورة: يُحسب ما ذكرته الفاتورة نفسها.
            : all.Where(offer => claimed.Any(entry => entry.OfferId == offer.OfferId));
        var engine = lines.Select(ToLine).ToList();
        var result = BundleOfferRules.Evaluate(running, engine);
        if (Same(result, claimed)) return Priced(lines, engine, result);
        if (offline is null) throw Changed();
        return Kept(lines, claimed, all);
    }

    public static CheckoutException Changed() => new(ChangedCode, ChangedMessage, StatusCodes.Status409Conflict);

    public static BundleOfferRules.Line ToLine(CheckoutService.PreparedLine line)
    {
        // السطر معدّل السعر يدوياً يبقى بسعره: لا يدخل في عرض.
        if (PriceOverrideModes.IsManual(line.PriceOverrideMode)) return new BundleOfferRules.Line([], 0m, 0m, false);
        var weighed = line.PricingMode == Catalog.VariableValuePricing.Mode;
        return new BundleOfferRules.Line(
            weighed ? [line.ItemNumber, line.StockOwnerNumber] : [line.ItemNumber],
            weighed ? line.StockOwnerQuantity : line.Quantity,
            line.LineTotal,
            weighed);
    }

    public static bool Same(BundleOfferRules.Result result, IReadOnlyList<CheckoutOfferInput> claimed) =>
        claimed.All(entry => result.Offers.Any(offer => Matches(offer, entry)))
        // عرض بخصم صفر لا يغيّر المبلغ: شاشة لم تُحدَّث بعد لا تذكره، فلا يُرفض بيعها.
        && result.Offers.All(offer => offer.Discount == 0m || claimed.Any(entry => Matches(offer, entry)));

    private static bool Matches(BundleOfferRules.Applied offer, CheckoutOfferInput entry) =>
        entry.OfferId == offer.Offer.OfferId && entry.Count == offer.Count && entry.Discount == offer.Discount;

    private static Outcome Priced(List<CheckoutService.PreparedLine> lines, List<BundleOfferRules.Line> engine, BundleOfferRules.Result result)
    {
        var offers = result.Offers.Select((applied, index) =>
        {
            decimal? cost = 0m;
            for (var line = 0; line < lines.Count; line++)
            {
                var used = result.Used[index][line];
                if (used == 0m) continue;
                cost += lines[line].LineCost * used / engine[line].Units;
            }

            return new BundleOfferStore.SaleOffer(
                applied.Offer.OfferId, applied.Offer.Name, applied.Offer.Price, applied.Count, applied.Regular, applied.Discount,
                cost is decimal known ? decimal.Round(known, 4, MidpointRounding.AwayFromZero) : null);
        }).ToList();
        return new Outcome(lines.Select((line, index) => Discounted(line, result.Discounts[index])).ToList(), offers);
    }

    /// <summary>بيع دون اتصال لم يعد حسابه مطابقاً: الخصم المقبوض يُوزَّع على الأسطر بنسبة قيمتها، ولا يتجاوزها.</summary>
    private static Outcome Kept(List<CheckoutService.PreparedLine> lines, IReadOnlyList<CheckoutOfferInput> claimed, List<BundleOffer> all)
    {
        var discounts = new decimal[lines.Count];
        foreach (var sign in new[] { 1, -1 })
        {
            var discount = claimed.Where(entry => Math.Sign(entry.Discount) == sign).Sum(entry => entry.Discount);
            if (discount == 0m) continue;
            var open = Enumerable.Range(0, lines.Count)
                .Where(index => Math.Sign(lines[index].LineTotal) == sign && !PriceOverrideModes.IsManual(lines[index].PriceOverrideMode)).ToList();
            var total = open.Sum(index => lines[index].LineTotal);
            if (Math.Abs(discount) > Math.Abs(total)) throw Changed();
            decimal cumulative = 0m, given = 0m;
            foreach (var index in open)
            {
                cumulative += lines[index].LineTotal;
                var share = decimal.Round(discount * cumulative / total, 4, MidpointRounding.AwayFromZero) - given;
                given += share;
                discounts[index] = share;
            }
        }

        var offers = claimed.Where(entry => entry.Count != 0).Select(entry =>
        {
            var offer = all.FirstOrDefault(candidate => candidate.OfferId == entry.OfferId);
            var price = offer?.Price ?? 0m;
            return new BundleOfferStore.SaleOffer(entry.OfferId, offer?.Name ?? "عرض", price, entry.Count, price * entry.Count + entry.Discount, entry.Discount, null);
        }).ToList();
        return new Outcome(lines.Select((line, index) => Discounted(line, discounts[index])).ToList(), offers);
    }

    private static CheckoutService.PreparedLine Discounted(CheckoutService.PreparedLine line, decimal discount)
    {
        if (discount == 0m) return line;
        var total = line.LineTotal - discount;
        var unit = decimal.Round(total / line.Quantity, 4, MidpointRounding.AwayFromZero);
        var money = SaleLineEconomics.FromQuantityCost(unit, line.Quantity, total, line.LineCost);
        return line with
        {
            UnitPrice = unit,
            LineTotal = total,
            PriceSource = BundleOfferRules.PriceSource,
            UnitProfit = money.UnitProfit,
            LineProfit = money.QuantityProfit,
        };
    }
}
