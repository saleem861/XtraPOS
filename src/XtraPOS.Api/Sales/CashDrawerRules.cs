namespace XtraPOS.Api.Sales;

public static class CashDrawerRules
{
    public const string Matched = "Matched";
    public const string Shortage = "Shortage";
    public const string Surplus = "Surplus";
    public const string KeepShortage = "KeepShortage";
    public const string KeepSurplus = "KeepSurplus";
    public const string Waive = "Waive";

    /// <summary>نوع الجرد يختاره الموظف عند البدء (طلب المالك 16 ديسمبر 2026).</summary>
    public const string Periodic = "Periodic";
    public const string ShiftReceive = "ShiftReceive";
    public const string ShiftEnd = "ShiftEnd";

    /// <summary>نوع الجرد من الطلب: الفارغ = دوري (الشاشات القديمة)، وغير المعروف مرفوض.</summary>
    public static string CountType(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return Periodic;
        }

        foreach (var type in new[] { Periodic, ShiftReceive, ShiftEnd })
        {
            if (string.Equals(text, type, StringComparison.OrdinalIgnoreCase))
            {
                return type;
            }
        }

        throw new CashDrawerException("نوع الجرد غير معروف.", 400);
    }

    public static bool IsShift(string countType) => countType is ShiftReceive or ShiftEnd;

    public static string CountTypeLabel(string countType) => countType switch
    {
        ShiftReceive => "استلام شيفت",
        ShiftEnd => "إنهاء شيفت",
        _ => "جرد طبيعي دوري",
    };

    public static decimal Difference(decimal counted, decimal expected) =>
        decimal.Round(counted - expected, 4, MidpointRounding.AwayFromZero);

    public static string Status(decimal difference) =>
        difference == 0m ? Matched : difference < 0m ? Shortage : Surplus;

    /// <summary>أقصى مبلغ مؤجل (ورقة) في عد واحد.</summary>
    public const decimal MaxDeferred = 1_000_000m;

    /// <summary>المبلغ المؤجل على ورق: قيمة واحدة (ليست كمية × فئة)، لا سالبة، بخانتين عشريتين على الأكثر.</summary>
    public static decimal Deferred(decimal amount)
    {
        if (amount < 0m)
        {
            throw new CashDrawerException("المبلغ المؤجل لا يكون أقل من صفر.", 400);
        }

        if (amount > MaxDeferred)
        {
            throw new CashDrawerException("المبلغ المؤجل أكبر من المسموح.", 400);
        }

        if (decimal.Round(amount, 2) != amount)
        {
            throw new CashDrawerException("المبلغ المؤجل بخانتين عشريتين على الأكثر.", 400);
        }

        return amount;
    }

    /// <summary>مبلغ البطاقات في العد: يُدخل بقيمته مثل المؤجل، ولا يُقبل إلا إذا كانت فئة البطاقات مفعّلة.</summary>
    public static decimal Card(decimal amount, bool cardsEnabled)
    {
        if (amount == 0m)
        {
            return 0m;
        }

        if (!cardsEnabled)
        {
            throw new CashDrawerException("فئة البطاقات غير مفعّلة في فئات النقد.", 400);
        }

        if (amount < 0m)
        {
            throw new CashDrawerException("مبلغ البطاقات لا يكون أقل من صفر.", 400);
        }

        if (amount > MaxDeferred)
        {
            throw new CashDrawerException("مبلغ البطاقات أكبر من المسموح.", 400);
        }

        if (decimal.Round(amount, 2) != amount)
        {
            throw new CashDrawerException("مبلغ البطاقات بخانتين عشريتين على الأكثر.", 400);
        }

        return amount;
    }

    /// <summary>المتوقع: النقد المتوقع، وتُضاف إليه دفعات البطاقة إذا كانت فئة البطاقات مفعّلة.</summary>
    public static decimal Expected(decimal expectedCash, decimal cardPayments, bool cardsEnabled) =>
        cardsEnabled ? expectedCash + cardPayments : expectedCash;

    public static bool NeedsJustification(string status) => status != Matched;

    /// <summary>نص يُحفظ للفارق إذا لم يكتب الموظف تبريراً (التبرير اختياري).</summary>
    public const string NoJustification = "بدون تبرير";

    public static bool ChargesEmployee(string status) => status == Shortage;

    public static bool DecisionMatches(string status, string decisionCode) =>
        decisionCode switch
        {
            KeepShortage => status == Shortage,
            KeepSurplus => status == Surplus,
            Waive => status == Shortage,
            _ => false,
        };
}
