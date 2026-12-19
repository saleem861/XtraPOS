namespace XtraPOS.Api.Purchases;

/// <summary>ربط كمية مرتجعة بفاتورة دخل فيها الصنف (بوحدة سطر المرتجع).</summary>
public sealed record PurchaseReturnLink(Guid SourceInvoiceId, decimal Quantity);

/// <summary>ما يُخصم من فاتورة أصلية واحدة عند تثبيت المرتجع: قيد «مرتجع» سالب على تلك الفاتورة في دفتر التاجر.</summary>
public sealed record PurchaseReturnCredit(Guid SourceInvoiceId, int SourceInvoiceNumber, string? SourceSupplierInvoiceNumber, decimal Amount);

/// <summary>
/// «مرتجع للتاجر» (قرار المالك 19 ديسمبر 2026) بلا قاعدة بيانات، لتُختبر وحدها:
/// سطر فاتورة الشراء بكمية سالبة يُربط بفاتورة أو أكثر من فواتير نفس التاجر التي دخل فيها الصنف، كما تُربط الدفعة بالفواتير.
/// </summary>
public static class PurchaseReturnRules
{
    /// <summary>الروابط بعد التنظيف: فاتورة واحدة مرة واحدة (تُجمع كمياتها)، كمية موجبة مقرَّبة، والترتيب كما أُدخل.</summary>
    public static IReadOnlyList<PurchaseReturnLink> Clean(IEnumerable<PurchaseReturnLink>? links, string itemNumber)
    {
        var result = new List<PurchaseReturnLink>();
        foreach (var link in links ?? [])
        {
            if (link.SourceInvoiceId == Guid.Empty)
            {
                throw new PurchaseException($"فاتورة غير صالحة في ربط مرتجع الصنف {itemNumber}.");
            }

            var quantity = PurchaseRules.Round4(link.Quantity);
            if (quantity <= 0 || quantity > PurchaseRules.MaxQuantity)
            {
                throw new PurchaseException($"كمية الربط يجب أن تكون أكبر من صفر ({itemNumber}).");
            }

            var index = result.FindIndex(existing => existing.SourceInvoiceId == link.SourceInvoiceId);
            if (index >= 0)
            {
                result[index] = result[index] with { Quantity = PurchaseRules.Round4(result[index].Quantity + quantity) };
            }
            else
            {
                result.Add(link with { Quantity = quantity });
            }
        }

        return result;
    }

    /// <summary>المسودة تقبل ربطاً ناقصاً (يُكمَل لاحقاً)، لا زائداً على الكمية المرتجعة.</summary>
    public static void RequireNotOver(decimal lineQuantity, IReadOnlyList<PurchaseReturnLink> links, string itemNumber)
    {
        var linked = links.Sum(link => link.Quantity);
        if (lineQuantity < 0 && linked > -lineQuantity)
        {
            throw new PurchaseException($"الكمية المربوطة بالفواتير ({Format(linked)}) أكبر من الكمية المرتجعة ({Format(-lineQuantity)}) للصنف {itemNumber}.");
        }
    }

    /// <summary>عند التثبيت: كل الكمية المرتجعة مربوطة بفواتيرها، لا أقل ولا أكثر.</summary>
    public static void RequireFullyLinked(decimal lineQuantity, IReadOnlyList<PurchaseReturnLink> links, string itemNumber)
    {
        var returned = -lineQuantity;
        var linked = PurchaseRules.Round4(links.Sum(link => link.Quantity));
        if (linked != PurchaseRules.Round4(returned))
        {
            throw new PurchaseException(
                links.Count == 0
                    ? $"حدد الفاتورة التي دخل فيها الصنف {itemNumber} (الكمية المرتجعة {Format(returned)}). اضغط Enter على الكمية أو زر «الفواتير» في السطر."
                    : $"الكمية المربوطة بالفواتير ({Format(linked)}) لا تساوي الكمية المرتجعة ({Format(returned)}) للصنف {itemNumber}.",
                StatusCodes.Status409Conflict);
        }
    }

    /// <summary>
    /// قيمة السطر (موجبة) موزعة على الروابط بنسبة كمياتها، مقرَّبة لأربع خانات، والفرق في آخر رابط،
    /// فالمجموع يساوي قيمة السطر تماماً ولا يضيع فلس في الدفتر.
    /// </summary>
    public static IReadOnlyList<decimal> SplitAmount(decimal total, IReadOnlyList<decimal> quantities)
    {
        if (quantities.Count == 0) return [];
        var sum = quantities.Sum();
        if (sum <= 0) throw new PurchaseException("كميات الربط غير صالحة.");
        var amounts = new decimal[quantities.Count];
        decimal given = 0;
        for (var index = 0; index < quantities.Count - 1; index++)
        {
            amounts[index] = PurchaseRules.Round4(total * quantities[index] / sum);
            given += amounts[index];
        }

        amounts[^1] = PurchaseRules.Round4(total - given);
        return amounts;
    }

    /// <summary>الكمية المتاحة للإرجاع من فاتورة: ما دخل فيها − ما أُرجع منها بمرتجعات مثبّتة أخرى (بوحدة المالك).</summary>
    public static decimal Available(decimal sourceQuantity, decimal alreadyReturned) =>
        PurchaseRules.Round4(Math.Max(0m, sourceQuantity - alreadyReturned));

    /// <summary>الصنف نفسه (أو وحدة أخرى له) لا يُشترى ويُرجع في فاتورة واحدة: التكلفة تُحسب لكل مالك مرة واحدة.</summary>
    public static void RequireOneDirectionPerOwner(IEnumerable<(Guid OwnerItemId, decimal Quantity, string ItemNumber)> lines)
    {
        foreach (var group in lines.GroupBy(line => line.OwnerItemId))
        {
            if (group.Any(line => line.Quantity > 0) && group.Any(line => line.Quantity < 0))
            {
                throw new PurchaseException($"الصنف {group.First().ItemNumber} مشترى ومرتجع في الفاتورة نفسها. أدخل المرتجع في فاتورة منفصلة.");
            }
        }
    }

    private static string Format(decimal value) => PurchaseRules.Round4(value).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>قيد «مرتجع» واحد على المركز: على الفاتورة الأصلية، بمبلغ سالب عند التثبيت وموجب عند إلغائه.</summary>
public sealed record PurchaseReturnLedgerRow(Guid EntryId, decimal Amount, Guid SourceInvoiceId, int SourceInvoiceNumber, string? SourceSupplierInvoiceNumber);

/// <summary>قيود الدفتر لرسالة تثبيت أو إلغاء تثبيت واحدة من الصندوق الصادر.</summary>
public sealed record PurchaseLedgerRows(Guid AnchorId, bool HasOwnRow, decimal OwnAmount, IReadOnlyList<PurchaseReturnLedgerRow> Returns);

public static class PurchaseReturnLedger
{
    /// <summary>
    /// net = مبلغ الرسالة كما كان دائماً: إجمالي الفاتورة عند التثبيت وسالبه عند الإلغاء (المرتجع داخله سالب).
    /// قيد الفاتورة نفسها = الجزء المشترى فقط (net + المرتجعات عند التثبيت)، وكل مرتجع قيد على فاتورته الأصلية،
    /// فمجموع القيود = net تماماً. الفاتورة المرتجعة كلها بلا قيد لنفسها. معرّف أول قيد = معرّف الرسالة (لمنع التكرار)،
    /// والباقي معرّفات ثابتة مشتقة منه، فإعادة الإرسال لا تكرر شيئاً.
    /// </summary>
    public static PurchaseLedgerRows Rows(Guid entryId, bool approve, decimal net, IReadOnlyList<PurchaseReturnCredit>? credits)
    {
        var list = credits?.Where(credit => credit.Amount != 0).ToList() ?? [];
        if (list.Count == 0)
        {
            return new PurchaseLedgerRows(entryId, true, net, []);
        }

        var returned = list.Sum(credit => credit.Amount);
        var own = PurchaseRules.Round4(approve ? net + returned : net - returned);
        var hasOwn = own != 0;
        var rows = list
            .Select((credit, index) => new PurchaseReturnLedgerRow(
                !hasOwn && index == 0 ? entryId : Derive(entryId, credit.SourceInvoiceId),
                approve ? -credit.Amount : credit.Amount,
                credit.SourceInvoiceId,
                credit.SourceInvoiceNumber,
                credit.SourceSupplierInvoiceNumber))
            .ToList();
        return new PurchaseLedgerRows(entryId, hasOwn, own, rows);
    }

    public static Guid Derive(Guid entryId, Guid sourceInvoiceId)
    {
        var bytes = new byte[32];
        entryId.TryWriteBytes(bytes.AsSpan(0, 16));
        sourceInvoiceId.TryWriteBytes(bytes.AsSpan(16, 16));
        var hash = System.Security.Cryptography.MD5.HashData(bytes);
        hash[7] = (byte)((hash[7] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash);
    }
}
