namespace XtraPOS.Api.Sales;

/// <summary>
/// قواعد تحويل المال بين نقاط البيع (بديل BudgetTransferFormArabic / BudgetRecevingFormArabic في النظام القديم).
/// الإرسال يُخصم من جرار المرسل فوراً؛ القبول يضيف المبلغ لجرار المستلم؛ الرفض ينشئ تحويلاً معاكساً لا يُرفض.
/// </summary>
public static class CashTransferRules
{
    public const string Pending = "Pending";
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";
    public const string KindTransfer = "Transfer";
    public const string KindReturn = "Return";

    public const string SendOperation = "CashTransferSend";
    public const string AcceptOperation = "CashTransferAccept";
    public const string RejectOperation = "CashTransferReject";

    public const decimal MaxAmount = 1_000_000m;
    public const int MaxNote = 300;

    public static readonly string[] OperationTypes = [SendOperation, AcceptOperation, RejectOperation];

    /// <summary>null عند صحة المبلغين، وإلا نص الخطأ بالعربية.</summary>
    public static string? CheckAmount(decimal? amount, decimal? confirmAmount)
    {
        if (amount is null || confirmAmount is null)
        {
            return "أدخل المبلغ مرتين.";
        }

        if (amount.Value != confirmAmount.Value)
        {
            return "المبلغ الأول لا يطابق المبلغ الثاني. تحقق وأعد الإدخال.";
        }

        if (amount.Value <= 0m)
        {
            return "المبلغ يجب أن يكون أكبر من صفر.";
        }

        if (amount.Value > MaxAmount)
        {
            return "المبلغ أكبر من المسموح في تحويل واحد.";
        }

        if (decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero) != amount.Value)
        {
            return "المبلغ بخانتين عشريتين على الأكثر.";
        }

        return null;
    }

    public static string? CleanNote(string? note)
    {
        var text = note?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.Length > MaxNote ? text[..MaxNote] : text;
    }

    /// <summary>سبب الرفض إلزامي؛ null إن كان فارغاً.</summary>
    public static string? CleanReason(string? reason) => CleanNote(reason);

    public static string ReturnNote(string reason)
    {
        var text = "إرجاع تحويل مرفوض: " + reason;
        return text.Length > MaxNote ? text[..MaxNote] : text;
    }

    /// <summary>يمكن رفض التحويل العادي فقط؛ المرتجع يُقبل ليعود المبلغ إلى جرار صاحبه.</summary>
    public static bool CanReject(string kind) => kind == KindTransfer;

    public static bool IsKnownStatus(string status) => status is Pending or Accepted or Rejected;

    /// <summary>أثر التحويل على الرصيد المتوقع لوردية: المرسل يخسر كل ما أرسله، والمستلم يكسب ما قبله فقط.</summary>
    public static decimal DrawerEffect(decimal sent, decimal accepted) => accepted - sent;

    /// <summary>معرّف ثابت لنقطة معروفة بالفرع ورقمها فقط (من سجل نقاط المركز قبل أن تُرحّل أول عملية منها).</summary>
    public static Guid PointId(Guid branchId, int stationNumber)
    {
        var key = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"cash-transfer-point|{branchId:N}|{stationNumber}");
        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return new Guid(hash);
    }

    /// <summary>مفتاح «نقاط تحويل المال»: false مغلق؛ true أو null (غير معروف، قبل الترحيل 081) مفتوح كما كان.</summary>
    public static bool SwitchOn(bool? value) => value != false;

    public const string SendOff = "هذه النقطة غير مفعّلة لإرسال المال. يفعّلها المدير من الإعدادات ← نقاط إرسال واستقبال المال.";
    public const string ReceiveOff = "النقطة المختارة غير مفعّلة لاستقبال المال.";

    public static string StatusText(string status) => status switch
    {
        Pending => "بانتظار الاستلام",
        Accepted => "مستلم",
        Rejected => "مرفوض",
        _ => status,
    };
}
