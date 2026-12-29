using System.Globalization;

namespace XtraPOS.Api.Sales;

/// <summary>مبيعات فرع في الفترة (من المركز). Earn = ربح الأسطر التي لها تكلفة؛ CostedSales = مبيعات تلك الأسطر.</summary>
public sealed record BranchSales(Guid BranchId, string BranchName, int SaleCount, decimal Sales, decimal CostedSales, decimal Earn);

/// <summary>بند تكلفة ثابتة دورية. BranchId null = على الشركة كلها (يُوزّع على الفروع بنسبة مبيعاتها).</summary>
public sealed record FixedCostItem(string Name, decimal Amount, string PeriodType, Guid? BranchId);

/// <summary>مجموع تكلفة متغيرة فعلية لفئة في أسبوع الحساب (أجور، رواتب، كهرباء...). BranchId null = على الشركة.</summary>
public sealed record VariableCostTotal(string Category, decimal Total, Guid? BranchId);

public sealed record ProfitLossInput(
    DateOnly From,
    DateOnly To,
    Guid? BranchId,
    IReadOnlyList<BranchSales> Branches,
    IReadOnlyList<FixedCostItem> FixedCosts,
    IReadOnlyList<VariableCostTotal> VariableCosts,
    DateOnly? BasisFrom,
    DateOnly? BasisTo,
    string VariableSource,
    WageCost? Wages = null,
    bool WageDetails = false);

/// <summary>تكلفة موظف في الفترة، للمدير وحده. Hours لأجر الساعة فقط.</summary>
public sealed record ProfitLossWage(string EmployeeName, string Type, decimal Rate, int Days, decimal? Hours, decimal Amount);

public sealed record ProfitLossExpense(string Name, string Kind, decimal Amount, decimal PerDay, string Basis);

public sealed record ProfitLossBranchRow(Guid BranchId, string BranchName, decimal Sales, decimal GrossProfit, decimal Expenses, decimal Net);

public sealed record ProfitLossReport(
    string From,
    string To,
    int Days,
    string BranchLabel,
    int SaleCount,
    decimal Sales,
    decimal CostOfGoods,
    decimal GrossProfit,
    decimal? GrossMarginPercent,
    decimal UncostedSales,
    decimal VariableExpenses,
    decimal FixedExpenses,
    decimal TotalExpenses,
    decimal NetProfit,
    string Result,
    decimal SalesPerDay,
    decimal ExpensesPerDay,
    decimal NetPerDay,
    decimal? BreakEvenSalesPerDay,
    IReadOnlyList<ProfitLossExpense> Expenses,
    IReadOnlyList<ProfitLossBranchRow> BranchRows,
    IReadOnlyList<string> Reasons,
    string Recommendation,
    IReadOnlyList<string> Actions,
    string? VariableBasis,
    IReadOnlyList<string> Notes,
    IReadOnlyList<ProfitLossWage>? Wages = null);

/// <summary>
/// «تقرير الربح والخسارة» (المالك 13 ديسمبر 2026): المبيعات والربح من المركز، والتكاليف الثابتة من «التكاليف الثابتة»،
/// والمتغيرة (يوميات، رواتب، كهرباء...) من متوسطها اليومي في آخر أسبوع (<see cref="VariableCostRules"/>). قواعد بحتة قابلة للاختبار.
/// </summary>
public static class ProfitLossRules
{
    public static readonly string[] Periods = ["Daily", "Weekly", "Monthly", "Yearly"];

    public static string PeriodLabel(string period) => period switch
    {
        "Daily" => "يومي",
        "Weekly" => "أسبوعي",
        "Monthly" => "شهري",
        "Yearly" => "سنوي",
        _ => period,
    };

    /// <summary>قيمة البند في اليوم الواحد.</summary>
    public static decimal PerDay(decimal amount, string period) => period switch
    {
        "Daily" => amount,
        "Weekly" => amount / 7m,
        "Monthly" => amount * 12m / 365m,
        "Yearly" => amount / 365m,
        _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown period"),
    };

    /// <summary>نهاية التقرير لا تتجاوز اليوم (لا مبيعات ولا مصاريف في المستقبل).</summary>
    public static DateOnly ClampTo(DateOnly to, DateOnly today) => to > today ? today : to;

    public static ProfitLossReport Build(ProfitLossInput input)
    {
        var days = Math.Max(1, input.To.DayNumber - input.From.DayNumber + 1);
        var totalSalesAll = input.Branches.Sum(branch => branch.Sales);
        var selected = input.BranchId is Guid id ? input.Branches.Where(branch => branch.BranchId == id).ToList() : input.Branches.ToList();
        var branchLabel = input.BranchId is null ? "كل الفروع" : selected.FirstOrDefault()?.BranchName ?? "الفرع";

        // حصة الفرع من تكاليف الشركة: نسبة مبيعاته. بلا مبيعات: بالتساوي بين الفروع.
        decimal ShareOf(Guid branchId)
        {
            if (input.Branches.Count == 0) return 1m;
            if (totalSalesAll > 0) return input.Branches.Where(b => b.BranchId == branchId).Sum(b => b.Sales) / totalSalesAll;
            return 1m / input.Branches.Count;
        }

        decimal ScopeShare(Guid? costBranch) => (input.BranchId, costBranch) switch
        {
            (null, _) => 1m,
            (Guid scope, null) => ShareOf(scope),
            (Guid scope, Guid owner) => scope == owner ? 1m : 0m,
        };

        decimal BranchShare(Guid branchId, Guid? costBranch) => costBranch is null ? ShareOf(branchId) : costBranch == branchId ? 1m : 0m;

        var basisDays = input.BasisFrom is DateOnly bf && input.BasisTo is DateOnly bt ? Math.Max(1, bt.DayNumber - bf.DayNumber + 1) : 0;
        // أيام رواتبها محسوبة من الدوام: «رواتب ويوميات» المدفوعة لا تُحسب عليها ثانية.
        var wages = input.Wages is { CoveredDays: > 0 } known ? known : null;
        var wageDays = wages?.CoveredDays ?? 0;
        int PaidDays(string category) => category == VariableCostRules.Wages ? days - wageDays : days;
        var expenses = new List<ProfitLossExpense>();
        var basisText = basisDays > 0 ? $"من {Iso(input.BasisFrom!.Value)} إلى {Iso(input.BasisTo!.Value)}" : "";
        foreach (var group in input.VariableCosts.GroupBy(cost => cost.Category).OrderByDescending(g => g.Sum(c => c.Total)))
        {
            if (basisDays == 0) break;
            var total = group.Sum(cost => cost.Total * ScopeShare(cost.BranchId));
            var perDay = total / basisDays;
            var paidDays = PaidDays(group.Key);
            if (perDay == 0 || paidDays == 0) continue;
            var paidOnly = paidDays < days;
            expenses.Add(new ProfitLossExpense(paidOnly ? $"{group.Key} (من المدفوع)" : group.Key, "متغيرة", Round(perDay * paidDays), Round(perDay * paidDays / days),
                (paidOnly ? $"{paidDays} من {days} أيام: " : "") + $"{Money(total)} ÷ {basisDays} أيام ({basisText})"));
        }

        var wageRows = (wages?.Rows ?? []).Select(row => (Row: row, Cost: row.Shares.Sum(share => share.Cost * ScopeShare(share.BranchId)))).Where(row => row.Cost > 0).ToList();
        var wageTotal = wageRows.Sum(row => row.Cost);
        if (input.WageDetails)
        {
            foreach (var type in wageRows.GroupBy(row => row.Row.Type).OrderByDescending(group => group.Key == WageCostRules.Monthly))
            {
                var people = type.Select(row => row.Row.EmployeeId).Distinct().Count();
                var cost = type.Sum(row => row.Cost);
                expenses.Add(type.Key == WageCostRules.Monthly
                    ? new ProfitLossExpense("رواتب شهرية", "رواتب", Round(cost), Round(cost / days), $"{people} موظف")
                    : type.Key == WageCostRules.Daily
                        ? new ProfitLossExpense("أجور يومية", "رواتب", Round(cost), Round(cost / days), $"{people} موظف، {type.Sum(row => row.Row.Days)} يوم عمل")
                        : new ProfitLossExpense("أجور بالساعة", "رواتب", Round(cost), Round(cost / days), $"{people} موظف، {Hours(type.Sum(row => row.Row.Minutes)):0.#} ساعة"));
            }
        }
        else if (wageTotal > 0)
        {
            expenses.Add(new ProfitLossExpense(VariableCostRules.Wages, "رواتب", Round(wageTotal), Round(wageTotal / days), "حسب الدوام"));
        }

        foreach (var cost in input.FixedCosts)
        {
            var perDay = PerDay(cost.Amount, cost.PeriodType) * ScopeShare(cost.BranchId);
            if (perDay == 0) continue;
            var basis = $"{Money(cost.Amount)} {PeriodLabel(cost.PeriodType)}" + (cost.BranchId is null && input.BranchId is not null ? " (حصة الفرع)" : "");
            expenses.Add(new ProfitLossExpense(cost.Name, "ثابتة", Round(perDay * days), Round(perDay), basis));
        }

        var sales = selected.Sum(b => b.Sales);
        var costedSales = selected.Sum(b => b.CostedSales);
        var earn = selected.Sum(b => b.Earn);
        var uncosted = sales - costedSales;
        decimal? margin = costedSales > 0 ? earn / costedSales : null;
        // مبيعات بلا تكلفة مسجلة: يُقدّر ربحها بنفس هامش المبيعات المسعّرة.
        var gross = earn + (margin is decimal m ? uncosted * m : 0m);
        var cogs = sales - gross;
        var variable = expenses.Where(e => e.Kind != "ثابتة").Sum(e => e.Amount);
        var fixedTotal = expenses.Where(e => e.Kind == "ثابتة").Sum(e => e.Amount);
        var totalExpenses = variable + fixedTotal;
        var net = gross - totalExpenses;
        var expensesPerDay = totalExpenses / days;
        decimal? breakEven = margin is decimal mm && mm > 0 ? expensesPerDay / mm : null;
        var result = sales == 0 && totalExpenses == 0 ? "لا بيانات"
            : Math.Abs(net) <= Math.Max(1m, sales * 0.01m) ? "تعادل"
            : net > 0 ? "ربح" : "خسارة";

        var branchRows = new List<ProfitLossBranchRow>();
        if (input.BranchId is null)
        {
            foreach (var branch in input.Branches.OrderByDescending(b => b.Sales))
            {
                var bMargin = branch.CostedSales > 0 ? branch.Earn / branch.CostedSales : margin ?? 0m;
                var bGross = branch.Earn + (branch.Sales - branch.CostedSales) * bMargin;
                var bExpenses = days * (
                    input.FixedCosts.Sum(c => PerDay(c.Amount, c.PeriodType) * BranchShare(branch.BranchId, c.BranchId))
                    + (basisDays > 0 ? input.VariableCosts.Sum(c => c.Total * BranchShare(branch.BranchId, c.BranchId) * PaidDays(c.Category)) / basisDays / days : 0m))
                    + (wages?.Rows.Sum(row => row.Shares.Sum(share => share.Cost * BranchShare(branch.BranchId, share.BranchId))) ?? 0m);
                branchRows.Add(new ProfitLossBranchRow(branch.BranchId, branch.BranchName, Round(branch.Sales), Round(bGross), Round(bExpenses), Round(bGross - bExpenses)));
            }
        }

        var reasons = new List<string>();
        var actions = new List<string>();
        var notes = new List<string>();
        string recommendation;
        var marginPct = margin is decimal mp ? Math.Round(mp * 100m, 1) : (decimal?)null;
        var biggest = expenses.OrderByDescending(e => e.Amount).FirstOrDefault();

        if (sales == 0)
        {
            reasons.Add("لا توجد مبيعات مسجلة في المركز لهذه الفترة.");
            recommendation = totalExpenses > 0
                ? $"لا مبيعات في هذه الفترة والمصاريف التقديرية {Money(totalExpenses)} ₪. اختر فترة فيها مبيعات."
                : "اختر فترة فيها مبيعات.";
        }
        else
        {
            reasons.Add(net >= 0
                ? $"مجمل الربح من البيع {Money(gross)} ₪ غطّى المصاريف {Money(totalExpenses)} ₪."
                : $"مجمل الربح من البيع {Money(gross)} ₪ أقل من المصاريف {Money(totalExpenses)} ₪.");
            if (marginPct is decimal pct)
            {
                reasons.Add(pct < 15m
                    ? $"هامش الربح على البضاعة منخفض: {pct.ToString(CultureInfo.InvariantCulture)}% من سعر البيع."
                    : $"هامش الربح على البضاعة {pct.ToString(CultureInfo.InvariantCulture)}% من سعر البيع.");
            }

            if (breakEven is decimal be)
            {
                var perDaySales = sales / days;
                reasons.Add(perDaySales < be
                    ? $"البيع اليومي {Money(perDaySales)} ₪ أقل من نقطة التعادل {Money(be)} ₪ في اليوم."
                    : $"البيع اليومي {Money(perDaySales)} ₪ فوق نقطة التعادل {Money(be)} ₪ في اليوم.");
            }

            if (biggest is not null && totalExpenses > 0)
            {
                reasons.Add($"أكبر مصروف «{biggest.Name}»: {Math.Round(biggest.Amount / totalExpenses * 100m)}% من المصاريف.");
            }

            foreach (var losing in branchRows.Where(row => row.Net < 0 && branchRows.Count > 1))
            {
                reasons.Add($"«{losing.BranchName}» خاسر في هذه الفترة: {Money(losing.Net)} ₪.");
            }

            if (net < 0)
            {
                var gapPerDay = -net / days;
                if (breakEven is decimal target)
                {
                    recommendation = $"خسارة {Money(-net)} ₪. ارفع البيع اليومي إلى {Money(target)} ₪ على الأقل (زيادة {Money(target - sales / days)} ₪ في اليوم)، أو خفّض المصاريف {Money(gapPerDay)} ₪ في اليوم.";
                    var neededMargin = Math.Round(totalExpenses / sales * 100m, 1);
                    if (neededMargin < 100m)
                    {
                        actions.Add($"راجع أسعار البيع: هامش {neededMargin.ToString(CultureInfo.InvariantCulture)}% يغطي المصاريف بنفس المبيعات الحالية.");
                    }
                }
                else
                {
                    recommendation = $"خسارة {Money(-net)} ₪. خفّض المصاريف {Money(gapPerDay)} ₪ في اليوم وراجع تكلفة البضاعة.";
                }

                if (biggest is not null) actions.Add($"ابدأ ببند «{biggest.Name}» لأنه الأكبر ({Money(biggest.PerDay)} ₪ في اليوم).");
                var worst = branchRows.Where(row => row.Net < 0).OrderBy(row => row.Net).FirstOrDefault();
                if (worst is not null && branchRows.Count > 1) actions.Add($"ركّز على «{worst.BranchName}»: مصاريفه أكبر من ربحه.");
            }
            else if (result == "تعادل")
            {
                recommendation = $"المحل على حافة التعادل. أي زيادة في المصاريف تحوّله لخسارة؛ ارفع البيع اليومي فوق {Money(breakEven ?? sales / days)} ₪ أو هامش الربح.";
            }
            else
            {
                recommendation = $"ربح {Money(net)} ₪ ({Money(net / days)} ₪ في اليوم). حافظ على هامش الربح، ولا تزد المصاريف اليومية فوق {Money(gross / days)} ₪.";
                if (marginPct is decimal low && low < 15m) actions.Add("الهامش منخفض؛ أي خصم إضافي يأكل الربح بسرعة.");
            }
        }

        if (uncosted > 0 && sales > 0)
        {
            notes.Add($"{Math.Round(uncosted / sales * 100m)}% من المبيعات ({Money(uncosted)} ₪) بلا تكلفة مسجلة؛ قُدّر ربحها بنفس الهامش.");
        }

        if (input.FixedCosts.Count == 0)
        {
            notes.Add("لم تُدخل التكاليف الثابتة (إيجار، اتصالات، ضريبة...) بعد. أدخلها من «التكاليف الثابتة» ليكون التقرير دقيقاً.");
        }

        if (wages is not null)
        {
            notes.Add((wageDays == days ? "الرواتب واليوميات محسوبة من الدوام" : $"الرواتب واليوميات محسوبة من الدوام عن {wageDays} من {days} أيام، والباقي من المدفوع")
                + $" ({Money(wageTotal / wageDays)} ₪ في اليوم)."
                + (basisDays > 0 ? $" للمقارنة، المدفوع فعلياً {Money(input.VariableCosts.Where(c => c.Category == VariableCostRules.Wages).Sum(c => c.Total * ScopeShare(c.BranchId)) / basisDays)} ₪ في اليوم." : ""));
            if (wages.Incomplete > 0) notes.Add($"{wages.Incomplete} يوم عمل بالساعة فيه دوام بلا انصراف أو ينتظر الموافقة، فساعاته غير محسوبة. أكمله أو وافق عليه من «إدارة الدوام».");
        }

        if (input.Wages is { Missing.Count: > 0 } lacking)
        {
            notes.Add($"عملوا بلا «طبيعة عمل» سارية في الفترة: {string.Join("، ", lacking.Missing)}. أجرهم غير محسوب من الدوام حتى تُحدد من «إدارة المستخدمين».");
        }

        if (input.Wages is { Unpunched.Count: > 0 } forgetful)
        {
            notes.Add($"باعوا بلا تسجيل دوام وأجرهم بالساعة أو اليوم: {string.Join("، ", forgetful.Unpunched)}. أجر تلك الأيام غير محسوب حتى يُضاف دوامهم من «إدارة الدوام».");
        }

        if (basisDays == 0)
        {
            notes.Add("لا توجد بيانات سابقة للأجور والرواتب والكهرباء، فلم تُحسب المصاريف المتغيرة.");
        }

        return new ProfitLossReport(
            Iso(input.From),
            Iso(input.To),
            days,
            branchLabel,
            selected.Sum(b => b.SaleCount),
            Round(sales),
            Round(cogs),
            Round(gross),
            marginPct,
            Round(uncosted),
            Round(variable),
            Round(fixedTotal),
            Round(totalExpenses),
            Round(net),
            result,
            Round(sales / days),
            Round(expensesPerDay),
            Round(net / days),
            breakEven is decimal b2 ? Round(b2) : null,
            expenses.OrderByDescending(e => e.Amount).ToList(),
            branchRows,
            reasons,
            recommendation,
            actions,
            basisDays > 0 ? $"المصاريف المتغيرة = المدفوع فعلياً {basisText} ÷ {basisDays} أيام ({(wageDays == days ? "النفقات والمواصلات، دون الرواتب" : input.VariableSource)})." : null,
            notes,
            input.WageDetails && wages is not null
                ? wageRows.Select(row => new ProfitLossWage(row.Row.EmployeeName, row.Row.Type, row.Row.Rate, row.Row.Days, row.Row.Type == WageCostRules.Hourly ? Hours(row.Row.Minutes) : null, Round(row.Cost))).ToList()
                : null);
    }

    private static decimal Hours(decimal minutes) => Math.Round(minutes / 60m, 1, MidpointRounding.AwayFromZero);

    public static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string Money(decimal value) => Math.Round(value, 0, MidpointRounding.AwayFromZero).ToString("#,##0", CultureInfo.InvariantCulture);

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
