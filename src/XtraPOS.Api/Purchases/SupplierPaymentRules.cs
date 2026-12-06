using System.Text;

namespace XtraPOS.Api.Purchases;

public static class SupplierPaymentStatuses
{
    public const string Active = "Active";
    public const string Reversed = "Reversed";
}

public static class SupplierPaymentMethods
{
    public const string Cheque = "Cheque";
}

/// <summary>أنواع قيود دفتر التاجر. الفاتورة وإلغاؤها في المرحلة 1، والباقي في المرحلة 2.</summary>
public static class SupplierLedgerTypes
{
    public const string Invoice = "Invoice";
    public const string InvoiceReversal = "InvoiceReversal";
    public const string Payment = "Payment";
    public const string PaymentReversal = "PaymentReversal";
    public const string OpeningBalance = "OpeningBalance";
}

/// <summary>حالة تسديد الفاتورة: لم يُسدَّد منها شيء، أو جزء، أو كلها.</summary>
public static class InvoiceSettlement
{
    public const string Unpaid = "Unpaid";
    public const string Partial = "Partial";
    public const string Paid = "Paid";
}

/// <summary>جزء من دفعة مخصَّص لفاتورة واحدة.</summary>
public sealed record PaymentAllocationInput(Guid InvoiceId, decimal Amount);

/// <summary>رصيد فاتورة واحدة في دفتر التاجر: إجماليها الصافي (بعد الإلغاء) وما خُصِّص لها من دفعات نشطة.</summary>
public sealed record InvoiceBalance(Guid InvoiceId, decimal Total, decimal Allocated)
{
    public decimal Remaining => SupplierPaymentRules.Remaining(Total, Allocated);
}

/// <summary>الدفعة بعد التحقق: القيم منظَّفة ومقرَّبة، وما بقي بلا فاتورة يُحسب «على الحساب».</summary>
public sealed record ValidatedPayment(
    decimal Amount,
    string ChequeNumber,
    DateOnly PaymentDate,
    DateOnly DueDate,
    string? ReceiverName,
    IReadOnlyList<PaymentAllocationInput> Allocations,
    decimal OnAccount);

/// <summary>
/// قواعد دفع التجار بلا قاعدة بيانات، لتُختبر وحدها.
/// المتبقي على الفاتورة = إجماليها الصافي في الدفتر − مجموع ما خُصِّص لها من دفعات نشطة. الدفعة الملغاة لا تُحتسب.
/// </summary>
public static class SupplierPaymentRules
{
    public const decimal MaxAmount = 1_000_000_000m;
    public const int MaxChequeNumberLength = 30;
    public const int MaxBankNameLength = 100;
    public const int MaxReceiverLength = 200;
    public const int MaxReasonLength = 500;
    public const int MaxAllocations = 200;

    private static readonly DateOnly EarliestDate = new(2000, 1, 1);
    private static readonly DateOnly LatestDate = new(2100, 12, 31);

    public static decimal Remaining(decimal total, decimal allocated) =>
        PurchaseRules.Round4(Math.Max(0m, total - allocated));

    public static string Settlement(decimal total, decimal allocated)
    {
        if (allocated <= 0m) return InvoiceSettlement.Unpaid;
        return allocated < total ? InvoiceSettlement.Partial : InvoiceSettlement.Paid;
    }

    /// <summary>رقم الشيك كما يُخزَّن: بلا مسافات وبأرقام لاتينية، فلا يتكرر «١٢٣» و«123» كشيكين.</summary>
    public static string CleanChequeNumber(string? value)
    {
        var builder = new StringBuilder();
        foreach (var character in value ?? "")
        {
            if (char.IsWhiteSpace(character)) continue;
            builder.Append(character switch
            {
                >= '٠' and <= '٩' => (char)('0' + (character - '٠')),
                >= '۰' and <= '۹' => (char)('0' + (character - '۰')),
                _ => character,
            });
        }

        return builder.ToString();
    }

    /// <summary>الرقم المقترح بعد آخر شيك للبنك: يزيد آخر مجموعة أرقام ويحفظ الأصفار الأولى. بلا أرقام: لا اقتراح.</summary>
    public static string? NextChequeNumber(string? last)
    {
        var text = CleanChequeNumber(last);
        var end = text.Length;
        while (end > 0 && !char.IsAsciiDigit(text[end - 1])) end--;
        if (end == 0) return null;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(text[start - 1])) start--;
        var digits = text[start..end];
        var next = (System.Numerics.BigInteger.Parse(digits) + 1).ToString().PadLeft(digits.Length, '0');
        return text[..start] + next + text[end..];
    }

    public static string CleanBankName(string? value)
    {
        var name = PurchaseRules.CleanName(value);
        if (name.Length == 0) throw new PurchaseException("اكتب اسم البنك.");
        if (name.Length > MaxBankNameLength) throw new PurchaseException("اسم البنك طويل جداً.");
        return name;
    }

    public static string CleanReason(string? value)
    {
        var reason = PurchaseRules.CleanName(value);
        if (reason.Length == 0) throw new PurchaseException("اكتب سبب الإلغاء.");
        if (reason.Length > MaxReasonLength) throw new PurchaseException("سبب الإلغاء طويل جداً.");
        return reason;
    }

    /// <summary>
    /// يتحقق من الدفعة قبل أي كتابة: المبلغ موجب، رقم الشيك وتاريخه، وتوزيع على فواتير مختلفة لا يتجاوز المبلغ.
    /// ما لم يُخصَّص لفاتورة يبقى «على الحساب»، ولا يُقبل إلا بتأكيد صريح.
    /// </summary>
    public static ValidatedPayment Validate(
        decimal? amount,
        string? chequeNumber,
        DateOnly? paymentDate,
        DateOnly? dueDate,
        string? receiverName,
        IReadOnlyList<PaymentAllocationInput>? allocations,
        bool allowOnAccount,
        DateOnly today)
    {
        if (amount is not decimal rawAmount || rawAmount <= 0m) throw new PurchaseException("مبلغ الدفعة يجب أن يكون أكبر من صفر.");
        var total = PurchaseRules.Round4(rawAmount);
        if (total <= 0m) throw new PurchaseException("مبلغ الدفعة يجب أن يكون أكبر من صفر.");
        if (total > MaxAmount) throw new PurchaseException("مبلغ الدفعة كبير جداً.");

        var cheque = CleanChequeNumber(chequeNumber);
        if (cheque.Length == 0) throw new PurchaseException("اكتب رقم الشيك.");
        if (cheque.Length > MaxChequeNumberLength) throw new PurchaseException("رقم الشيك طويل جداً.");

        var paid = paymentDate ?? today;
        var due = dueDate ?? paid;
        if (paid < EarliestDate || paid > LatestDate) throw new PurchaseException("تاريخ الدفعة غير صالح.");
        if (due < EarliestDate || due > LatestDate) throw new PurchaseException("تاريخ الشيك غير صالح.");

        var receiver = PurchaseRules.CleanName(receiverName);
        if (receiver.Length > MaxReceiverLength) throw new PurchaseException("اسم المستلم طويل جداً.");

        var items = allocations ?? [];
        if (items.Count > MaxAllocations) throw new PurchaseException("عدد الفواتير كبير جداً في دفعة واحدة.");
        var seen = new HashSet<Guid>();
        var normalized = new List<PaymentAllocationInput>(items.Count);
        decimal allocated = 0m;
        foreach (var item in items)
        {
            if (item.InvoiceId == Guid.Empty) throw new PurchaseException("فاتورة غير صالحة في التوزيع.");
            if (!seen.Add(item.InvoiceId)) throw new PurchaseException("الفاتورة نفسها مكررة في التوزيع.");
            var part = PurchaseRules.Round4(item.Amount);
            if (part <= 0m) throw new PurchaseException("مبلغ كل فاتورة في التوزيع يجب أن يكون أكبر من صفر.");
            allocated += part;
            normalized.Add(new PaymentAllocationInput(item.InvoiceId, part));
        }

        if (allocated > total) throw new PurchaseException("مجموع المخصَّص للفواتير أكبر من مبلغ الدفعة.");
        var onAccount = PurchaseRules.Round4(total - allocated);
        if (onAccount > 0m && !allowOnAccount)
        {
            throw new PurchaseException($"بقي {onAccount:0.####} بلا فاتورة، وسيُسجَّل على حساب التاجر. أكّد ذلك أو وزّعه على فواتير.", StatusCodes.Status409Conflict);
        }

        return new ValidatedPayment(total, cheque, paid, due, receiver.Length == 0 ? null : receiver, normalized, onAccount);
    }

    /// <summary>كل فاتورة في التوزيع يجب أن تكون لهذا التاجر ولا يتجاوز ما يُخصَّص لها متبقيها.</summary>
    public static void CheckAllocations(IReadOnlyList<PaymentAllocationInput> allocations, IReadOnlyDictionary<Guid, InvoiceBalance> balances)
    {
        foreach (var allocation in allocations)
        {
            if (!balances.TryGetValue(allocation.InvoiceId, out var balance) || balance.Total <= 0m)
            {
                throw new PurchaseException("إحدى الفواتير غير موجودة عند هذا التاجر أو لم تعد مثبّتة. حدّث الشاشة.", StatusCodes.Status409Conflict);
            }

            if (allocation.Amount > balance.Remaining)
            {
                throw new PurchaseException("مبلغ إحدى الفواتير أكبر من متبقيها. حدّث الشاشة وأعد التوزيع.", StatusCodes.Status409Conflict);
            }
        }
    }
}
