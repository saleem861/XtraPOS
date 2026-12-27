using System.Globalization;

namespace XtraPOS.Api.Purchases;

/// <summary>فلاتر شاشة «الدفعات». النصوص الفارغة = بلا فلتر.</summary>
public sealed record PaymentRegisterFilter(DateOnly From, DateOnly To)
{
    /// <summary>أساس الفترة: «Payment» تاريخ الدفع، أو «Due» تاريخ استحقاق الشيك.</summary>
    public string? DateBy { get; init; }
    public string? Kind { get; init; }
    public string? Method { get; init; }
    public string? Cheque { get; init; }
    public string? Bank { get; init; }
    public string? Branch { get; init; }
    public string? Point { get; init; }
    public string? User { get; init; }
    public string? Status { get; init; }
    public string? Due { get; init; }
    public string? Search { get; init; }
    public decimal? Min { get; init; }
    public decimal? Max { get; init; }
}

/// <summary>دفعة واحدة خرجت من الشركة (أو حركة داخلية بين نقاطها)، بمبلغ موجب دائماً.</summary>
public sealed record PaymentRegisterItem(
    Guid Id,
    string Kind,
    string Method,
    DateOnly Date,
    DateTime CreatedAt,
    string Party,
    decimal Amount,
    bool Cancelled)
{
    /// <summary>حركة داخلية (ميزانية أو تحويل نقاط): المال ما زال داخل الشركة، فلا يدخل في «إجمالي المدفوع».</summary>
    public bool Internal => PaymentRegisterRules.IsInternal(Kind);
    public string? BranchName { get; init; }
    public string? Point { get; init; }
    public string? UserName { get; init; }
    public string? ChequeNumber { get; init; }
    public string? BankName { get; init; }
    public DateOnly? DueDate { get; init; }
    public string? ChequeSource { get; init; }
    public string? ReceiverName { get; init; }
    public string? Note { get; init; }
    public string? Reference { get; init; }
    public string? CancelledBy { get; init; }
    public string? CancelReason { get; init; }
    public bool HasImage { get; init; }
    /// <summary>الفواتير التي سدّدتها دفعة التاجر، بمبلغ كل منها. فارغ = على الحساب.</summary>
    public IReadOnlyList<PaymentRegisterInvoice> Invoices { get; init; } = [];
}

public sealed record PaymentRegisterInvoice(int? InvoiceNumber, decimal Amount);

public sealed record PaymentRegisterSummary(
    int Count,
    decimal Total,
    decimal Cash,
    decimal Cheques,
    decimal ExternalCheques,
    int UpcomingCount,
    decimal Upcoming,
    int InternalCount,
    decimal Internal,
    int CancelledCount,
    decimal Cancelled);

/// <summary>
/// قواعد «الدفعات» بلا قاعدة بيانات، لتُختبر وحدها.
/// - كل دفعة سطر واحد. الملغاة تبقى ظاهرة ولا تُحسب.
/// - «إجمالي المدفوع» = ما خرج لطرف خارجي فقط (تاجر، نفقة، مرتجع زبون). الميزانية وتحويل النقاط انتقال
///   نقد داخل الشركة (IAS 7 الفقرة 9)، وحسابهما مع دفعات التجار يكرر المبلغ نفسه.
/// - الشيك الذي لم يحن استحقاقه يُحسب في المدفوع ويُعرض أيضاً وحده «لم يستحق بعد».
/// </summary>
public static class PaymentRegisterRules
{
    public const string Supplier = "Supplier";
    public const string Expense = "Expense";
    public const string Refund = "Refund";
    public const string Budget = "Budget";
    public const string Transfer = "Transfer";

    public const string DateByDue = "Due";
    public const string StatusActive = "Active";
    public const string StatusCancelled = "Cancelled";
    public const string DueUpcoming = "Upcoming";
    public const string DuePassed = "Passed";
    /// <summary>فلتر النوع: كل ما خرج لطرف خارجي، أو كل الحركات الداخلية.</summary>
    public const string KindExternal = "External";
    public const string KindInternal = "Internal";

    public static bool IsInternal(string kind) => kind is Budget or Transfer;

    public static bool KindMatches(string kind, string? filter) => filter switch
    {
        null or "" => true,
        KindExternal => !IsInternal(kind),
        KindInternal => IsInternal(kind),
        _ => kind == filter,
    };

    public static bool IsCheque(string method) => method is SupplierPaymentMethods.Cheque or SupplierPaymentMethods.ExternalCheque;

    /// <summary>شيك فعّال لم يحن استحقاقه. يوم الاستحقاق نفسه يُعد مستحقاً.</summary>
    public static bool IsUpcoming(PaymentRegisterItem item, DateOnly today) =>
        !item.Cancelled && IsCheque(item.Method) && item.DueDate is DateOnly due && due > today;

    /// <summary>فلاتر تخص الشيكات وحدها: معها لا تُقرأ إلا دفعات التجار.</summary>
    public static bool ChequesOnly(PaymentRegisterFilter filter) =>
        filter.DateBy == DateByDue
        || SupplierPaymentRules.CleanChequeNumber(filter.Cheque).Length > 0
        || !string.IsNullOrWhiteSpace(filter.Bank)
        || !string.IsNullOrWhiteSpace(filter.Due)
        || (filter.Method is string method && IsCheque(method));

    public static bool Matches(PaymentRegisterItem item, PaymentRegisterFilter filter, DateOnly today)
    {
        if (!KindMatches(item.Kind, filter.Kind)) return false;
        if (ChequesOnly(filter) && !IsCheque(item.Method)) return false;
        if (!string.IsNullOrEmpty(filter.Method) && !MethodMatches(item.Method, filter.Method)) return false;
        var cheque = SupplierPaymentRules.CleanChequeNumber(filter.Cheque);
        if (cheque.Length > 0 && !(item.ChequeNumber ?? "").Contains(cheque, StringComparison.OrdinalIgnoreCase)) return false;
        if (!Same(filter.Bank, item.BankName) || !Same(filter.Branch, item.BranchName) || !Same(filter.Point, item.Point) || !Same(filter.User, item.UserName)) return false;
        if (filter.Status == StatusActive && item.Cancelled) return false;
        if (filter.Status == StatusCancelled && !item.Cancelled) return false;
        if (filter.Due == DueUpcoming && !IsUpcoming(item, today)) return false;
        if (filter.Due == DuePassed && (item.Cancelled || item.DueDate is not DateOnly due || due > today)) return false;
        if (filter.Min is decimal min && item.Amount < min) return false;
        if (filter.Max is decimal max && item.Amount > max) return false;
        return SearchMatches(item, filter.Search);
    }

    /// <summary>«نقدي» يشمل دفعات النظام القديم المسبقة من الدرج.</summary>
    private static bool MethodMatches(string method, string filter) =>
        method == filter || (filter == SupplierPaymentMethods.Cash && method == SupplierPaymentMethods.Prepaid);

    private static bool Same(string? filter, string? value) =>
        string.IsNullOrWhiteSpace(filter) || string.Equals(filter.Trim(), value?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>البحث في اسم الجهة والمستلم ومصدر الشيك والملاحظة والمرجع ورقم الفاتورة، بلا فرق بين أ/إ/ا.</summary>
    private static bool SearchMatches(PaymentRegisterItem item, string? search)
    {
        var key = PurchaseRules.SupplierKey(search);
        if (key.Length == 0) return true;
        bool Has(string? text) => !string.IsNullOrEmpty(text) && PurchaseRules.SupplierKey(text).Contains(key, StringComparison.Ordinal);
        return Has(item.Party) || Has(item.ReceiverName) || Has(item.ChequeSource) || Has(item.Note) || Has(item.Reference)
            || item.Invoices.Any(line => line.InvoiceNumber?.ToString(CultureInfo.InvariantCulture) == key);
    }

    public static PaymentRegisterSummary Summarize(IReadOnlyCollection<PaymentRegisterItem> items, DateOnly today)
    {
        var paid = items.Where(item => !item.Cancelled && !item.Internal).ToArray();
        var moved = items.Where(item => !item.Cancelled && item.Internal).ToArray();
        var cancelled = items.Where(item => item.Cancelled).ToArray();
        var upcoming = paid.Where(item => IsUpcoming(item, today)).ToArray();
        return new PaymentRegisterSummary(
            items.Count,
            paid.Sum(item => item.Amount),
            paid.Where(item => !IsCheque(item.Method)).Sum(item => item.Amount),
            paid.Where(item => item.Method == SupplierPaymentMethods.Cheque).Sum(item => item.Amount),
            paid.Where(item => item.Method == SupplierPaymentMethods.ExternalCheque).Sum(item => item.Amount),
            upcoming.Length,
            upcoming.Sum(item => item.Amount),
            moved.Length,
            moved.Sum(item => item.Amount),
            cancelled.Length,
            cancelled.Sum(item => item.Amount));
    }

    public static string KindText(string kind) => kind switch
    {
        Supplier => "دفعة تاجر",
        Expense => "نفقة",
        Refund => "مرتجع زبون",
        Budget => "ميزانية (داخلي)",
        Transfer => "تحويل نقاط (داخلي)",
        _ => kind,
    };

    public static string MethodText(string method) => method switch
    {
        SupplierPaymentMethods.Cheque => "شيك",
        SupplierPaymentMethods.ExternalCheque => "شيك خارجي",
        _ => "نقدي",
    };

    public static string StatusText(PaymentRegisterItem item, DateOnly today)
    {
        if (item.Cancelled) return "ملغاة";
        if (!IsCheque(item.Method) || item.DueDate is null) return "مدفوعة";
        return IsUpcoming(item, today) ? "لم يستحق بعد" : "مستحق";
    }
}
