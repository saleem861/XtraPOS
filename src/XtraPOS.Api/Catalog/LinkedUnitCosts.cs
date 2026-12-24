namespace XtraPOS.Api.Catalog;

/// <summary>
/// قرار المالك (24 ديسمبر 2026): تغيير التكلفة من بطاقة أي وحدة يعدّل كل الوحدات المرتبطة بها، الداخلية والخارجية،
/// كما تفعل فاتورة الشراء: تكلفة كل وحدة = تكلفة الحبة × عدد الحبات فيها.
/// </summary>
public static class LinkedUnitCosts
{
    /// <summary>تكاليف الوحدات الأخرى التي تشترك مع الصنف في مالك المخزون نفسه (بدون الصنف نفسه).</summary>
    public static IReadOnlyList<(Guid ItemId, decimal UnitCost)> For(Guid itemId, decimal cost, IReadOnlyList<StockUnitLink> links)
    {
        var family = Family(itemId, links);
        if (family.Count == 0) return [];

        // الضرب قبل القسمة: 10 ÷ 3 × 6 تبقى 20 ولا تتأثر بتقريب تكلفة الحبة.
        var own = family.First(unit => unit.ItemId == itemId).Pieces;
        return family
            .Where(unit => unit.ItemId != itemId)
            .Select(unit => (unit.ItemId, decimal.Round(cost * unit.Pieces / own, 4, MidpointRounding.AwayFromZero)))
            .ToList();
    }

    /// <summary>الصنف وكل وحداته المرتبطة مع عدد الحبات في كل وحدة، من الأصغر. فارغة إن كان ربط الصنف دائرياً.</summary>
    public static IReadOnlyList<(Guid ItemId, decimal Pieces)> Family(Guid itemId, IReadOnlyList<StockUnitLink> links)
    {
        // صنف معطوب الربط (أكثر من وحدة داخلية أو معامل غير صالح) لا يوقف بقية الأصناف: يُستبعد هو وحده.
        var usable = links
            .Where(link => link.InternalUnitItemId != link.ItemId)
            .GroupBy(link => link.ItemId)
            .Where(group => group.All(link => link.UnitsPerPackage > 0)
                && group.Select(link => (link.InternalUnitItemId, link.UnitsPerPackage)).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First());

        (Guid Owner, decimal Factor)? Resolve(Guid id)
        {
            var factor = 1m;
            var seen = new HashSet<Guid>();
            while (usable.TryGetValue(id, out var link))
            {
                if (!seen.Add(id)) return null;
                factor *= link.UnitsPerPackage;
                id = link.InternalUnitItemId;
            }

            return (id, factor);
        }

        if (Resolve(itemId) is not { } own) return [];

        return usable.Values
            .SelectMany(link => new[] { link.ItemId, link.InternalUnitItemId })
            .Append(itemId)
            .Distinct()
            .Select(id => (Id: id, Unit: Resolve(id)))
            .Where(row => row.Unit is { } unit && unit.Owner == own.Owner)
            .Select(row => (row.Id, row.Unit!.Value.Factor))
            .OrderBy(row => row.Factor)
            .ThenBy(row => row.Id)
            .ToList();
    }
}
