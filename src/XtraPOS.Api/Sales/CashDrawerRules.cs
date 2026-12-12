namespace XtraPOS.Api.Sales;

public static class CashDrawerRules
{
    public const string Matched = "Matched";
    public const string Shortage = "Shortage";
    public const string Surplus = "Surplus";
    public const string KeepShortage = "KeepShortage";
    public const string KeepSurplus = "KeepSurplus";
    public const string Waive = "Waive";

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

    public static bool NeedsJustification(string status) => status != Matched;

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
