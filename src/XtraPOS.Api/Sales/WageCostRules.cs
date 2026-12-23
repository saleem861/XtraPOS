namespace XtraPOS.Api.Sales;

/// <summary>«طبيعة العمل» لموظف من يوم معين. Order: ترتيب الحفظ، والأحدث يغلب في اليوم نفسه.</summary>
public sealed record StaffPayRate(Guid EmployeeId, string Type, decimal Amount, DateOnly From, long Order);

/// <summary>عمل موظف في يوم في فرع. BranchId null = فرع غير بيع (المخزن)، فتكلفته على الشركة.</summary>
public sealed record WorkedDay(Guid EmployeeId, string EmployeeName, Guid? BranchId, DateOnly Date, decimal Minutes, bool Incomplete);

/// <summary>باع في هذا اليوم، سجّل دوامه أم لا: من يعمل دون تسجيل لا تسقط تكلفته بصمت.</summary>
public sealed record SoldDay(Guid EmployeeId, string EmployeeName, DateOnly Date);

/// <param name="Days">أيام الراتب الشهري، أو أيام الحضور لأجر الساعة.</param>
/// <param name="Shares">تكلفة الموظف حسب الفرع الذي داوم فيه.</param>
public sealed record WageRow(Guid EmployeeId, string EmployeeName, string Type, decimal Rate, int Days, decimal Minutes, IReadOnlyList<(Guid? BranchId, decimal Cost)> Shares);

/// <param name="CoveredDays">أيام حُسبت رواتبها من الدوام. الباقي من المدفوع.</param>
/// <param name="Missing">داوموا أو باعوا في الفترة بلا «طبيعة عمل»، فبقيت أيامهم على المدفوع.</param>
/// <param name="Unpunched">أجرهم بالساعة وباعوا في يوم بلا تسجيل دوام، فبقي ذلك اليوم على المدفوع.</param>
/// <param name="Incomplete">أيام أجر ساعة فيها دوام بلا انصراف، فلا ساعات معروفة له.</param>
public sealed record WageCost(int CoveredDays, IReadOnlyList<WageRow> Rows, IReadOnlyList<string> Missing, IReadOnlyList<string> Unpunched, int Incomplete);

/// <summary>
/// تكلفة الرواتب واليوميات من الدوام (المالك 23 ديسمبر 2026): الراتب الشهري × 12 ÷ 365 عن كل يوم، وأجر الساعة × الساعات المسجلة.
/// يوم عمل فيه من لا تُعرف تكلفته (بلا «طبيعة عمل»، أو بالساعة ولم يسجّل دوامه) لا يُحسب من الدوام، حتى لا تظهر التكلفة أقل من حقيقتها. قواعد بحتة قابلة للاختبار.
/// </summary>
public static class WageCostRules
{
    public const string Monthly = "Monthly";
    public const string Hourly = "Hourly";
    /// <summary>لا يتقاضى راتباً (مثل المالك): دوامه لا يُحسب ولا يُطلب له راتب.</summary>
    public const string None = "None";

    public static StaffPayRate? RateOn(IEnumerable<StaffPayRate> rates, DateOnly day) =>
        rates.Where(rate => rate.From <= day).OrderByDescending(rate => rate.From).ThenByDescending(rate => rate.Order).FirstOrDefault();

    /// <summary>يتحقق من طبيعة العمل. يعيد نص الخطأ أو null.</summary>
    public static string? Check(string? type, decimal? amount, DateOnly? from, DateOnly today)
    {
        if (type is not (Monthly or Hourly or None)) return "اختر طبيعة العمل.";
        if (from is not DateOnly day) return "حدد من أي يوم تسري.";
        if (day < new DateOnly(2020, 1, 1) || day > today.AddYears(1)) return "تاريخ السريان غير صحيح.";
        if (type == None) return null;
        if (amount is not decimal value || value <= 0) return type == Monthly ? "أدخل قيمة الراتب الشهري." : "أدخل أجر الساعة.";
        if (decimal.Round(value, 2) != value) return "المبلغ لا يتجاوز منزلتين عشريتين.";
        if (value > (type == Monthly ? 100_000m : 1_000m)) return "المبلغ كبير جداً. تحقق منه.";
        return null;
    }

    /// <param name="started">أول يوم سُجّل فيه دوام في المنشأة. null = لم يبدأ الدوام.</param>
    /// <param name="stopped">آخر يوم عمل لموظف أُوقف حسابه: راتبه الشهري لا يستمر بعده.</param>
    public static WageCost Compute(
        DateOnly from, DateOnly to, DateOnly? started, IReadOnlyCollection<StaffPayRate> rates, IReadOnlyCollection<WorkedDay> worked, IReadOnlyCollection<SoldDay> sold,
        IReadOnlyDictionary<Guid, string> names, IReadOnlyDictionary<Guid, DateOnly> stopped)
    {
        var byEmployee = rates.ToLookup(rate => rate.EmployeeId);
        var byDay = worked.ToLookup(day => day.Date);
        var sellers = sold.ToLookup(day => day.Date);
        var parts = new List<(Guid Employee, string Type, decimal Rate, DateOnly Day, decimal Minutes, List<(Guid? BranchId, decimal Weight)> Places, decimal Cost)>();
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var unpunched = new SortedSet<string>(StringComparer.Ordinal);
        var covered = 0;
        var incomplete = 0;
        for (var day = started > from ? started.Value : from; started is not null && day <= to; day = day.AddDays(1))
        {
            var present = byDay[day].ToLookup(entry => entry.EmployeeId);
            var unknown = present.Select(entry => (Id: entry.Key, Name: entry.First().EmployeeName))
                .Concat(sellers[day].Select(entry => (Id: entry.EmployeeId, Name: entry.EmployeeName)))
                .Where(person => RateOn(byEmployee[person.Id], day) is null).Select(person => person.Name).ToList();
            var forgot = sellers[day].Where(entry => !present.Contains(entry.EmployeeId) && RateOn(byEmployee[entry.EmployeeId], day)?.Type == Hourly).Select(entry => entry.EmployeeName).ToList();
            missing.UnionWith(unknown);
            unpunched.UnionWith(forgot);
            var today = byEmployee
                .Select(own => RateOn(own, day))
                .Where(rate => rate is not null && rate.Type != None)
                .Select(rate => rate!)
                .ToList();
            if (unknown.Count > 0 || forgot.Count > 0 || today.Count == 0) continue;
            covered++;
            foreach (var rate in today)
            {
                var own = present[rate.EmployeeId].ToList();
                if (rate.Type == Hourly)
                {
                    if (own.Any(entry => entry.Incomplete)) incomplete++;
                    var minutes = own.Sum(entry => entry.Minutes);
                    if (minutes > 0) parts.Add((rate.EmployeeId, Hourly, rate.Amount, day, minutes, own.Select(entry => (entry.BranchId, entry.Minutes)).ToList(), rate.Amount * minutes / 60m));
                }
                else if (own.Count > 0 || !stopped.TryGetValue(rate.EmployeeId, out var last) || day <= last)
                {
                    parts.Add((rate.EmployeeId, Monthly, rate.Amount, day, own.Sum(entry => entry.Minutes), own.Select(entry => (entry.BranchId, 1m)).ToList(), ProfitLossRules.PerDay(rate.Amount, Monthly)));
                }
            }
        }

        var rows = parts.GroupBy(part => (part.Employee, part.Type, part.Rate)).Select(group =>
        {
            // فرع الموظف من أيام عمله في الفترة. من لم يداوم فيها: على الشركة كلها.
            var places = group.SelectMany(part => part.Places).GroupBy(place => place.BranchId).Select(place => (Branch: place.Key, Weight: place.Sum(entry => entry.Weight))).ToList();
            var weight = places.Sum(place => place.Weight);
            var cost = group.Sum(part => part.Cost);
            IReadOnlyList<(Guid? BranchId, decimal Cost)> shares = weight > 0 ? places.Select(place => (place.Branch, cost * place.Weight / weight)).ToList() : [(null, cost)];
            return new WageRow(group.Key.Employee, names.GetValueOrDefault(group.Key.Employee, "—"), group.Key.Type, group.Key.Rate, group.Count(), group.Sum(part => part.Minutes), shares);
        });
        return new(covered, rows.OrderByDescending(row => row.Shares.Sum(share => share.Cost)).ToList(), [.. missing], [.. unpunched], incomplete);
    }
}
