using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Purchases;

public sealed class PurchaseException(string message, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    /// <summary>رمز تقرؤه الواجهة لتتصرف (مثلاً cheque-book-missing يفتح نافذة إدخال الدفتر).</summary>
    public string? Code { get; init; }
}

public static class PurchaseStatuses
{
    public const string Draft = "Draft";
    public const string Approved = "Approved";
}

public static class PurchasePaymentMethods
{
    public const string Cash = "Cash";
    public const string Credit = "Credit";
    public const string Cheque = "Cheque";

    public static string Normalize(string? value) => value?.Trim() switch
    {
        null or "" => Credit,
        var text when text.Equals(Cash, StringComparison.OrdinalIgnoreCase) => Cash,
        var text when text.Equals(Credit, StringComparison.OrdinalIgnoreCase) => Credit,
        var text when text.Equals(Cheque, StringComparison.OrdinalIgnoreCase) => Cheque,
        _ => throw new PurchaseException("طريقة الدفع غير صالحة."),
    };
}

/// <summary>سطر كما يُحسب عند التثبيت: الكمية والتكلفة محوَّلتان إلى وحدة مالك المخزون.</summary>
public sealed record PurchaseOwnerLine(Guid OwnerItemId, decimal OwnerQuantity, decimal LineTotal);

/// <summary>مجموع أسطر مالك واحد في الفاتورة: S = الكمية بوحدة المالك، A = متوسط تكلفتها.</summary>
public sealed record PurchaseOwnerTotal(Guid OwnerItemId, decimal Quantity, decimal Total, decimal AverageCost);

/// <summary>
/// قواعد فواتير الشراء بلا قاعدة بيانات، لتُختبر وحدها.
/// التكلفة واحدة للشركة لكل مالك مخزون: متوسط مرجح بين التكلفة الحالية على كمية كل الفروع، وتكلفة الفاتورة على كميتها.
/// </summary>
public static class PurchaseRules
{
    public const int MaxLines = 500;
    public const decimal MaxQuantity = 1_000_000_000m;
    public const decimal MaxCost = 100_000_000m;

    /// <summary>الاسم كما يُعرض: بلا مسافات زائدة.</summary>
    public static string CleanName(string? value) =>
        string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// مفتاح التاجر لمنع التكرار: «مؤسسة الأمل» و«مؤسسه  الامل» تاجر واحد.
    /// يوحّد الهمزات والتاء المربوطة والياء والمسافات وحالة الأحرف اللاتينية.
    /// </summary>
    public static string SupplierKey(string? name) =>
        ArabicSearchNormalizer.NormalizeLoose(CleanName(name)).ToUpperInvariant();

    public static decimal Round4(decimal value) => decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    public static decimal LineTotal(decimal quantity, decimal unitCost) => Round4(quantity * unitCost);

    /// <summary>
    /// إجمالي السطر: ما كتبه المستخدم يثبت كما هو (150 لا 149.9999)، والتكلفة هي المقرّبة منه.
    /// يُقبل فقط إن طابق الكمية × التكلفة ضمن فرق تقريب التكلفة إلى 4 خانات، وإلا يُحسب منهما.
    /// </summary>
    public static decimal LineTotal(decimal quantity, decimal unitCost, decimal? typedTotal)
    {
        var computed = LineTotal(quantity, unitCost);
        if (typedTotal is not decimal typed || Math.Abs(typed) > MaxQuantity * MaxCost)
        {
            return computed;
        }

        var total = Round4(typed);
        return Math.Abs(total - computed) <= (Math.Abs(quantity) + 1m) * 0.0001m ? total : computed;
    }

    public static void ValidateLine(decimal? quantity, decimal? unitCost, string itemNumber)
    {
        // الكمية السالبة = مرتجع للتاجر (كما في النظام القديم، قرار المالك 19 ديسمبر 2026). الصفر وحده ممنوع.
        if (quantity is not decimal amount || amount == 0)
        {
            throw new PurchaseException($"الكمية لا يمكن أن تكون صفراً ({itemNumber}).");
        }

        if (Math.Abs(amount) > MaxQuantity)
        {
            throw new PurchaseException($"الكمية كبيرة جداً ({itemNumber}).");
        }

        if (unitCost is not decimal cost || cost < 0)
        {
            throw new PurchaseException($"التكلفة لا يمكن أن تكون سالبة ({itemNumber}).");
        }

        if (cost > MaxCost)
        {
            throw new PurchaseException($"التكلفة كبيرة جداً ({itemNumber}).");
        }
    }

    /// <summary>عند التثبيت فقط: سطر بتكلفة صفر يجعل متوسط الشركة خاطئاً، فيُرفض (ثغرة في النظام القديم).</summary>
    public static void RequireApprovable(IReadOnlyList<(string ItemNumber, decimal Quantity, decimal UnitCost)> lines)
    {
        if (lines.Count == 0)
        {
            throw new PurchaseException("لا يمكن تثبيت فاتورة بلا أصناف.");
        }

        var zero = lines.FirstOrDefault(line => line.UnitCost <= 0);
        if (zero.ItemNumber is not null)
        {
            throw new PurchaseException($"أدخل تكلفة الصنف {zero.ItemNumber} قبل التثبيت.");
        }
    }

    /// <summary>S وA لكل مالك. صنفان مختلفان لهما نفس المالك (الحبة والكرتونة) يُجمعان.</summary>
    public static IReadOnlyList<PurchaseOwnerTotal> OwnerTotals(IEnumerable<PurchaseOwnerLine> lines) =>
        lines
            .GroupBy(line => line.OwnerItemId)
            .Select(group =>
            {
                var quantity = group.Sum(line => line.OwnerQuantity);
                var total = group.Sum(line => line.LineTotal);
                return new PurchaseOwnerTotal(group.Key, quantity, total, quantity != 0 ? Round4(total / quantity) : 0m);
            })
            .ToList();

    /// <summary>
    /// تكلفة الشركة بعد الفاتورة.
    /// Q = كمية الشركة قبل الفاتورة (مجموع الأرصدة الموجبة في كل الفروع)، C = التكلفة الحالية، S وA من الفاتورة.
    /// شراء (S موجبة): إن لم توجد كمية أو تكلفة معروفة: التكلفة = A. وإلا (Q×C + S×A) ÷ (Q + S).
    /// مرتجع للتاجر (S سالبة، A = سعر الإرجاع): المتوسط المتحرك نفسه يُطرح منه ما خرج بقيمته، (Q×C − |S|×A) ÷ (Q − |S|).
    /// فإن لم يبقَ بعده مخزون (Q − |S| ≤ 0) أو لم تُعرف C أو خرج الناتج غير موجب، تبقى C كما هي: لا مخزون يحمل الفرق.
    /// </summary>
    public static decimal CompanyCost(decimal companyQuantity, decimal? currentCost, decimal invoiceQuantity, decimal invoiceCost)
    {
        if (invoiceQuantity == 0)
        {
            throw new PurchaseException("كمية الفاتورة لا يمكن أن تكون صفراً.");
        }

        if (invoiceQuantity < 0)
        {
            if (currentCost is not decimal held || held <= 0)
            {
                return Round4(invoiceCost);
            }

            var left = companyQuantity + invoiceQuantity;
            if (companyQuantity <= 0 || left <= 0)
            {
                return Round4(held);
            }

            var averaged = ((companyQuantity * held) + (invoiceQuantity * invoiceCost)) / left;
            return averaged > 0 && averaged <= MaxCost ? Round4(averaged) : Round4(held);
        }

        if (companyQuantity <= 0 || currentCost is not decimal cost || cost <= 0)
        {
            return Round4(invoiceCost);
        }

        return Round4(((companyQuantity * cost) + (invoiceQuantity * invoiceCost)) / (companyQuantity + invoiceQuantity));
    }

    /// <summary>
    /// التكلفة بعد إلغاء التثبيت.
    /// 1) إن لم تتغير التكلفة منذ التثبيت (= CostAfter) ولم تُثبَّت بعده فاتورة لنفس الصنف: تعود كما كانت تماماً (CostBefore).
    /// 2) وإلا يُعكس المتوسط على الكمية الحالية: (Cحالية×Qحالية − A×S) ÷ (Qحالية − S)، بشرط أن يكون المقام والناتج موجبين.
    /// 3) وإلا تبقى التكلفة الحالية: عكس المتوسط بعد مبيعات كثيرة يعطي رقماً مشوّهاً (ثغرة في النظام القديم).
    /// </summary>
    public static decimal? CostAfterUnapproval(
        decimal? currentCost,
        decimal? costBefore,
        decimal? costAfter,
        bool laterApproval,
        decimal currentCompanyQuantity,
        decimal invoiceQuantity,
        decimal invoiceCost)
    {
        if (!laterApproval && costAfter is decimal after && currentCost == after)
        {
            return costBefore is decimal before && before > 0 ? before : currentCost;
        }

        if (currentCost is decimal cost && cost > 0)
        {
            var remaining = currentCompanyQuantity - invoiceQuantity;
            if (remaining > 0)
            {
                var reversed = ((cost * currentCompanyQuantity) - (invoiceCost * invoiceQuantity)) / remaining;
                if (reversed > 0 && reversed <= MaxCost)
                {
                    return Round4(reversed);
                }
            }
        }

        return currentCost;
    }
}
