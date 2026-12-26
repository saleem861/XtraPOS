namespace XtraPOS.Api.Offers;

public sealed record OfferItem(Guid? ItemId, string ItemNumber, string? ItemName);

/// <summary>جزء من العرض: كمية من أي صنف في المجموعة. صنف الميزان كميته بوحدة مالك المخزون (الوقية للمعسل).</summary>
public sealed record OfferComponent(decimal Quantity, IReadOnlyList<OfferItem> Items);

public sealed record OfferBranch(Guid BranchId, string? BranchName);

public sealed record BundleOffer(
    Guid OfferId,
    string Name,
    decimal Price,
    IReadOnlyList<OfferComponent> Components,
    IReadOnlyList<OfferBranch>? Branches,
    int? MaxPerSale,
    DateOnly StartDate,
    DateOnly EndDate,
    bool IsActive = true);

/// <summary>
/// حساب «العروض والحزم» على أسطر الفاتورة، بلا قاعدة بيانات. شاشة البيع تحسب بنفس الخوارزمية (cart/offers.ts)،
/// والخادم يعيد الحساب عند إتمام البيع. الملف المشترك tests/fixtures/bundle-offers.json يختبر الاثنين معاً،
/// فأي تعديل هنا يلزمه التعديل نفسه هناك. الحساب بأعداد صحيحة (4 منازل) ليتطابقا رقماً برقم.
///
/// القواعد: العرض لا يرفع سعراً أبداً؛ وزبون سعره الخاص يساوي سعر العرض تماماً يُحسب له العرض بخصم صفر
/// (بيعت الحزمة بسعرها، فتدخل في هدف البائع)؛ يُختار العرض الأكثر توفيراً أولاً؛
/// وتؤخذ أعلى الأصناف سعراً أولاً؛ والسطر معدّل السعر يدوياً لا يدخل في عرض؛ وأسطر المرتجع تُحسب وحدها بالعكس.
/// </summary>
public static class BundleOfferRules
{
    public const string PriceSource = "BundleOffer";
    public const int MaxComponents = 10;
    public const int MaxItemsPerComponent = 100;
    public const int MaxOffers = 200;
    private const int MaxApplications = 1000;
    private const long Unit = 10_000;

    /// <summary>أرقام السطر التي قد يذكرها العرض: الصنف نفسه، ولصنف الميزان مالك مخزونه أيضاً (1300 ← 1360).</summary>
    public sealed record Line(IReadOnlyList<string> Numbers, decimal Units, decimal Value, bool Weighed);

    public sealed record Applied(BundleOffer Offer, int Count, decimal Discount, decimal Regular);

    /// <summary>Discounts: خصم كل سطر (بإشارة قيمته). Used: ما دخل من كمية كل سطر في كل عرض مطبق.</summary>
    public sealed record Result(IReadOnlyList<Applied> Offers, decimal[] Discounts, IReadOnlyList<decimal[]> Used)
    {
        public decimal Total => Offers.Sum(offer => offer.Discount);
    }

    public static bool RunsOn(BundleOffer offer, DateOnly day, Guid branchId, string? branchName) =>
        offer.IsActive && offer.StartDate <= day && offer.EndDate >= day && InBranch(offer, branchId, branchName);

    public static bool InBranch(BundleOffer offer, Guid branchId, string? branchName) =>
        offer.Branches is null || offer.Branches.Count == 0
        || offer.Branches.Any(branch => branch.BranchId == branchId
            || (!string.IsNullOrWhiteSpace(branchName) && string.Equals(branch.BranchName?.Trim(), branchName.Trim(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Units وValue سالبان لأسطر المرتجع.</summary>
    public static Result Evaluate(IEnumerable<BundleOffer> offers, IReadOnlyList<Line> lines)
    {
        var ordered = offers.Where(offer => offer.Components.Count > 0)
            .OrderBy(offer => offer.OfferId.ToString("D"), StringComparer.Ordinal).ToList();
        var applied = new List<Applied>();
        var used = new List<decimal[]>();
        var discounts = new decimal[lines.Count];
        foreach (var sign in new[] { 1, -1 })
        {
            RunSide(ordered, lines, sign, applied, used, discounts);
        }

        return new Result(applied, discounts, used);
    }

    private static void RunSide(List<BundleOffer> offers, IReadOnlyList<Line> lines, int sign, List<Applied> applied, List<decimal[]> used, decimal[] discounts)
    {
        var units = new long[lines.Count];
        var values = new long[lines.Count];
        for (var index = 0; index < lines.Count; index++)
        {
            units[index] = Math.Max(0, Scale(lines[index].Units) * sign);
            values[index] = units[index] == 0 ? 0 : Math.Max(0, Scale(lines[index].Value) * sign);
        }

        var tallies = new Dictionary<Guid, (int Count, long Discount, long Regular, long[] Used)>();
        for (var round = 0; round < MaxApplications; round++)
        {
            BundleOffer? best = null;
            Taken? bestTaken = null;
            long bestSaving = -1;
            foreach (var offer in offers)
            {
                if (offer.MaxPerSale is int max && tallies.TryGetValue(offer.OfferId, out var tally) && tally.Count >= max) continue;
                var taken = Take(offer, lines, units, values);
                if (taken is null) continue;
                var saving = taken.Total - Scale(offer.Price);
                if (saving > bestSaving) (best, bestTaken, bestSaving) = (offer, taken, saving);
            }

            if (best is null || bestTaken is null) break;
            var current = tallies.TryGetValue(best.OfferId, out var known) ? known : (0, 0L, 0L, new long[lines.Count]);
            // الخصم يُوزَّع على الأسطر بنسبة قيمتها، بتقريب تراكمي، فمجموعه يساوي التوفير تماماً.
            Int128 cumulative = 0;
            long given = 0;
            for (var index = 0; index < lines.Count; index++)
            {
                if (bestTaken.Units[index] == 0) continue;
                cumulative += bestTaken.Values[index];
                var share = Divide((Int128)bestSaving * cumulative, bestTaken.Total) - given;
                given += share;
                discounts[index] += sign * Unscale(share);
                units[index] -= bestTaken.Units[index];
                values[index] -= bestTaken.Values[index];
                current.Item4[index] += bestTaken.Units[index];
            }

            tallies[best.OfferId] = (current.Item1 + 1, current.Item2 + bestSaving, current.Item3 + bestTaken.Total, current.Item4);
        }

        foreach (var offer in offers)
        {
            if (!tallies.TryGetValue(offer.OfferId, out var tally)) continue;
            applied.Add(new Applied(offer, sign * tally.Count, sign * Unscale(tally.Discount), sign * Unscale(tally.Regular)));
            used.Add(tally.Used.Select(value => sign * Unscale(value)).ToArray());
        }
    }

    private sealed record Taken(long[] Units, long[] Values, long Total);

    /// <summary>عرض واحد من المتبقي، أو null إن نقص جزء منه.</summary>
    private static Taken? Take(BundleOffer offer, IReadOnlyList<Line> lines, long[] units, long[] values)
    {
        var leftUnits = (long[])units.Clone();
        var leftValues = (long[])values.Clone();
        foreach (var component in offer.Components)
        {
            var need = Scale(component.Quantity);
            if (need <= 0) return null;
            var matching = Enumerable.Range(0, lines.Count).Where(index => leftUnits[index] > 0 && Matches(component, lines[index])).ToList();
            var available = matching.Sum(index => leftUnits[index]);
            // الميزان لا يعطي الوزن تماماً: يُقبل نقص حتى 5%.
            var enough = matching.Any(index => lines[index].Weighed) ? need - need / 20 : need;
            if (available < enough) return null;
            matching.Sort((left, right) =>
            {
                var order = ((Int128)leftValues[right] * leftUnits[left]).CompareTo((Int128)leftValues[left] * leftUnits[right]);
                return order != 0 ? order : left.CompareTo(right);
            });
            var missing = Math.Min(need, available);
            foreach (var index in matching)
            {
                if (missing == 0) break;
                var part = Math.Min(missing, leftUnits[index]);
                var value = part == leftUnits[index] ? leftValues[index] : Divide((Int128)leftValues[index] * part, leftUnits[index]);
                // ما زاد من الوزن عن العرض يُدفع بسعره بالشيكل الكامل، كتقريب الميزان نفسه (إسقاط الكسر).
                if (lines[index].Weighed) value = leftValues[index] - (leftValues[index] - value) / Unit * Unit;
                leftUnits[index] -= part;
                leftValues[index] -= value;
                missing -= part;
            }
        }

        var takenUnits = new long[lines.Count];
        var takenValues = new long[lines.Count];
        long total = 0;
        for (var index = 0; index < lines.Count; index++)
        {
            takenUnits[index] = units[index] - leftUnits[index];
            takenValues[index] = values[index] - leftValues[index];
            total += takenValues[index];
        }

        return total <= 0 ? null : new Taken(takenUnits, takenValues, total);
    }

    public static bool Matches(OfferComponent component, Line line) =>
        component.Items.Any(item => line.Numbers.Any(number => string.Equals(number.Trim(), item.ItemNumber.Trim(), StringComparison.OrdinalIgnoreCase)));

    private static long Scale(decimal value) => (long)decimal.Round(value * Unit, 0, MidpointRounding.AwayFromZero);

    private static decimal Unscale(long value) => value / (decimal)Unit;

    /// <summary>قسمة موجبة، والنصف للأعلى.</summary>
    private static long Divide(Int128 top, long bottom) => (long)((top * 2 + bottom) / ((Int128)bottom * 2));

    /// <summary>خطأ التعريف بالعربية، أو null إن كان صالحاً.</summary>
    public static string? Validate(string? name, decimal? price, IReadOnlyList<OfferComponent>? components, int? maxPerSale, DateOnly start, DateOnly end)
    {
        if (string.IsNullOrWhiteSpace(name)) return "أدخل اسم العرض.";
        if (name.Trim().Length > 150) return "اسم العرض أطول من 150 حرفاً.";
        if (price is not decimal value || value < 0.01m || value > 1_000_000m) return "أدخل سعر العرض (أكبر من صفر).";
        if (components is null || components.Count == 0) return "أضف صنفاً واحداً على الأقل.";
        if (components.Count > MaxComponents) return $"أقصى عدد لأجزاء العرض {MaxComponents}.";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in components)
        {
            if (component.Items.Count == 0) return "كل جزء من العرض يحتاج صنفاً.";
            if (component.Items.Count > MaxItemsPerComponent) return $"أقصى عدد أصناف في الجزء الواحد {MaxItemsPerComponent}.";
            if (component.Quantity <= 0 || component.Quantity > 10_000m || decimal.Round(component.Quantity, 3) != component.Quantity) return "كمية كل جزء أكبر من صفر.";
            foreach (var item in component.Items)
            {
                if (string.IsNullOrWhiteSpace(item.ItemNumber)) return "صنف بلا رقم.";
                if (!seen.Add(item.ItemNumber.Trim())) return $"الصنف {item.ItemNumber} مكرر في العرض. زد كميته بدل تكراره.";
            }
        }

        if (maxPerSale is <= 0) return "أقصى عدد في الفاتورة أكبر من صفر.";
        if (end < start) return "تاريخ النهاية قبل تاريخ البداية.";
        return end.DayNumber - start.DayNumber > 366 ? "أقصى مدة للعرض سنة." : null;
    }
}
