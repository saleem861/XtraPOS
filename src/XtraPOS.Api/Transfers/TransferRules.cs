using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Transfers;

public sealed class TransferException(string message, int statusCode = StatusCodes.Status400BadRequest) : InvalidOperationException(message)
{
    public int StatusCode { get; } = statusCode;
}

public static class TransferStatuses
{
    public const string Draft = "Draft";
    public const string InTransit = "InTransit";
    public const string Received = "Received";

    public static bool IsKnown(string? status) => status is Draft or InTransit or Received;
}

/// <summary>سطر مطلوب من الشاشة: الصنف وكميته فقط (التحويل مستند كميات، بلا تكلفة ولا أسعار).</summary>
public sealed record TransferLineInput(Guid ItemId, decimal Quantity);

/// <summary>سطر محفوظ بما يلزم لحساب الحركات: الكمية تُرحَّل على مالك المخزون × عدد الوحدات.</summary>
public sealed record TransferLineState(Guid LineId, Guid OwnerItemId, string OwnerItemNumber, decimal OwnerFactor, decimal Quantity, decimal? ReceivedQuantity);

/// <summary>حركة يطبّقها فرع واحد: موجبة تزيد رصيده وسالبة تنقصه.</summary>
public sealed record TransferPostingPlan(Guid BranchId, Guid ItemId, string ItemNumber, string SourceType, decimal QuantityDelta, Guid? LineId);

/// <summary>
/// قواعد التحويل بين الفروع (قرارات المالك 9 ديسمبر 2026):
/// - من أي فرع إلى أي فرع آخر في المنشأة نفسها، والمستودع فرع كغيره.
/// - كميات فقط: لا تكلفة ولا أسعار. الكمية المجهولة صفر.
/// - العبوة تُرحَّل على صنف وحدتها الداخلية × عدد الوحدات.
/// - بلا تأكيد استلام (الافتراضي): التثبيت يخصم من المرسِل ويضيف للمستلِم معاً.
///   مع التأكيد: التثبيت يخصم من المرسِل، والاستلام يضيف ما وصل فعلاً، والفرق عجز أو زيادة.
/// - إلغاء التثبيت يعكس كل ما طُبّق ويعيد التحويل مسودة.
/// </summary>
public static class TransferRules
{
    public const int MaxLines = 500;
    public const int MaxNotes = 1000;

    public static IReadOnlyList<TransferLineInput> CleanLines(IEnumerable<TransferLineInput>? lines)
    {
        var list = (lines ?? []).ToList();
        if (list.Count > MaxLines) throw new TransferException($"الحد الأقصى {MaxLines} صنف في التحويل الواحد.");
        var seen = new HashSet<Guid>();
        var clean = new List<TransferLineInput>(list.Count);
        foreach (var line in list)
        {
            if (line.ItemId == Guid.Empty) throw new TransferException("سطر بلا صنف.");
            if (!seen.Add(line.ItemId)) throw new TransferException("الصنف مكرر في التحويل. اجمع كميته في سطر واحد.");
            if (line.Quantity <= 0) throw new TransferException("الكمية يجب أن تكون أكبر من صفر.");
            if (decimal.Round(line.Quantity, 4) != line.Quantity) throw new TransferException("الكمية بأربع خانات عشرية على الأكثر.");
            if (line.Quantity > 1_000_000m) throw new TransferException("الكمية كبيرة جداً.");
            clean.Add(line);
        }

        return clean;
    }

    public static string? CleanNotes(string? notes)
    {
        var text = notes?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= MaxNotes ? text : text[..MaxNotes];
    }

    public static void CheckBranches(Guid fromBranchId, Guid toBranchId)
    {
        if (fromBranchId == Guid.Empty) throw new TransferException("اختر الفرع المرسِل.");
        if (toBranchId == Guid.Empty) throw new TransferException("اختر الفرع المستلِم.");
        if (fromBranchId == toBranchId) throw new TransferException("الفرع المرسِل والمستلِم لا يكونان الفرع نفسه.");
    }

    /// <summary>كمية مالك المخزون: كمية السطر × عدد الوحدات، بأربع خانات.</summary>
    public static decimal OwnerQuantity(decimal quantity, decimal factor) => decimal.Round(quantity * factor, 4, MidpointRounding.AwayFromZero);

    /// <summary>الكمية بوحدة الصنف المعروض: كمية المالك ÷ عدد الوحدات.</summary>
    public static decimal SellableQuantity(decimal ownerQuantity, decimal factor) =>
        factor <= 0 ? ownerQuantity : decimal.Round(ownerQuantity / factor, 4, MidpointRounding.AwayFromZero);

    /// <summary>التثبيت: خصم من المرسِل، وإضافة للمستلِم معه إن لم يلزم تأكيد الاستلام.</summary>
    public static IReadOnlyList<TransferPostingPlan> PlanSend(Guid fromBranchId, Guid toBranchId, IEnumerable<TransferLineState> lines, bool requiresReceipt)
    {
        var plans = new List<TransferPostingPlan>();
        foreach (var line in lines)
        {
            var owner = OwnerQuantity(line.Quantity, line.OwnerFactor);
            plans.Add(new TransferPostingPlan(fromBranchId, line.OwnerItemId, line.OwnerItemNumber, StockSourceTypes.TransferOut, -owner, line.LineId));
            if (!requiresReceipt)
            {
                plans.Add(new TransferPostingPlan(toBranchId, line.OwnerItemId, line.OwnerItemNumber, StockSourceTypes.TransferIn, owner, line.LineId));
            }
        }

        return plans;
    }

    /// <summary>الاستلام: يُضاف للمستلِم ما وصل فعلاً. سطر بلا كمية مستلمة = الكمية المرسلة.</summary>
    public static IReadOnlyList<TransferPostingPlan> PlanReceive(Guid toBranchId, IEnumerable<TransferLineState> lines)
    {
        var plans = new List<TransferPostingPlan>();
        foreach (var line in lines)
        {
            var received = line.ReceivedQuantity ?? line.Quantity;
            if (received <= 0) continue;
            plans.Add(new TransferPostingPlan(toBranchId, line.OwnerItemId, line.OwnerItemNumber, StockSourceTypes.TransferIn, OwnerQuantity(received, line.OwnerFactor), line.LineId));
        }

        return plans;
    }

    /// <summary>إلغاء التثبيت: كل حركة طُبّقت تُعكس بحركة «عكس تحويل» على الفرع نفسه.</summary>
    public static IReadOnlyList<TransferPostingPlan> PlanReverse(IEnumerable<TransferPostingPlan> applied) =>
        applied
            .Where(posting => posting.SourceType != StockSourceTypes.TransferReversal && posting.QuantityDelta != 0)
            .Select(posting => posting with { SourceType = StockSourceTypes.TransferReversal, QuantityDelta = -posting.QuantityDelta })
            .ToList();

    /// <summary>الكميات المستلمة: لكل سطر كمية صفر أو أكثر، والسطر غير المذكور = الكمية المرسلة.</summary>
    public static IReadOnlyDictionary<Guid, decimal> CleanReceived(IEnumerable<TransferLineState> lines, IEnumerable<(Guid LineId, decimal Quantity)>? received)
    {
        var known = lines.ToDictionary(line => line.LineId);
        var result = known.Values.ToDictionary(line => line.LineId, line => line.Quantity);
        foreach (var (lineId, quantity) in received ?? [])
        {
            if (!known.ContainsKey(lineId)) throw new TransferException("سطر غير موجود في التحويل.");
            if (quantity < 0) throw new TransferException("الكمية المستلمة لا تكون سالبة.");
            if (decimal.Round(quantity, 4) != quantity) throw new TransferException("الكمية بأربع خانات عشرية على الأكثر.");
            if (quantity > 1_000_000m) throw new TransferException("الكمية كبيرة جداً.");
            result[lineId] = quantity;
        }

        return result;
    }

    public static bool HasDifference(IEnumerable<TransferLineState> lines) =>
        lines.Any(line => line.ReceivedQuantity is decimal received && received != line.Quantity);

    /// <summary>
    /// من يستلم (قرار المالك 17 ديسمبر 2026): النقطة التي اختارها المرسِل فقط، ولا استثناء للمدير من جهاز آخر.
    /// تحويل قديم بلا نقطة: أي نقطة في الفرع المستلِم. null = مسموح، وإلا سبب المنع.
    /// </summary>
    public static string? ReceiveProblem(Guid toBranchId, int? toPosNumber, string? toPosName, Guid actorBranchId, int actorPosNumber)
    {
        if (actorBranchId != toBranchId) return "الاستلام من نقطة في الفرع المستلِم فقط.";
        if (toPosNumber is int wanted && wanted != actorPosNumber)
        {
            return $"هذا التحويل يُستلم من نقطة «{PointText(toPosNumber, toPosName)}» فقط.";
        }

        return null;
    }

    public static string PointText(int? posNumber, string? posName) =>
        posNumber is not int number ? "" : string.IsNullOrWhiteSpace(posName) ? $"نقطة {number}" : $"{posName.Trim()} ({number})";

    public static string StatusText(string status, bool requiresReceipt) => status switch
    {
        TransferStatuses.Draft => "مسودة",
        TransferStatuses.InTransit => "مرسلة، بانتظار الاستلام",
        TransferStatuses.Received => requiresReceipt ? "مستلمة" : "مثبتة",
        _ => status,
    };
}
