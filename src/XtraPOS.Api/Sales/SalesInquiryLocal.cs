namespace XtraPOS.Api.Sales;

public static class SalesInquiryLocal
{
    public static (DateTime StartUtc, DateTime EndUtc) LocalDayBounds(DateOnly from, DateOnly to, TimeZoneInfo zone)
    {
        var start = DateTime.SpecifyKind(from.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        var end = DateTime.SpecifyKind(to.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        return (TimeZoneInfo.ConvertTimeToUtc(start, zone), TimeZoneInfo.ConvertTimeToUtc(end, zone));
    }

    public static int LocalOffsetMinutes(DateOnly day, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(12, 0)), DateTimeKind.Unspecified);
        return (int)zone.GetUtcOffset(local).TotalMinutes;
    }

    public static bool IsDeviceBranch(string? deviceBranch, string? requested) =>
        IsDeviceBranch(deviceBranch, null, requested, null);

    /// <summary>
    /// فرع الجهاز هو الفرع المطلوب: بالرمز إن عُرف للطرفين (لا يتأثر بتغيير الأسماء)، وإلا بالاسم بعد توحيد الهمزات والتاء المربوطة.
    /// </summary>
    public static bool IsDeviceBranch(string? deviceBranch, string? deviceCode, string? requested, string? requestedCode)
    {
        if (string.IsNullOrWhiteSpace(requested) && string.IsNullOrWhiteSpace(requestedCode)) return true;
        if (!string.IsNullOrWhiteSpace(deviceCode) && !string.IsNullOrWhiteSpace(requestedCode))
        {
            return string.Equals(deviceCode.Trim(), requestedCode.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (string.IsNullOrWhiteSpace(deviceBranch)) return true;
        return NormalizeBranchName(deviceBranch) == NormalizeBranchName(requested);
    }

    /// <summary>توحيد اسم الفرع للمقارنة: «الفرع الأول» = «الفرع الاول» = «الفرع  الاول».</summary>
    public static string NormalizeBranchName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var builder = new System.Text.StringBuilder(name.Length);
        var space = false;
        foreach (var raw in name.Trim())
        {
            if (char.IsWhiteSpace(raw))
            {
                space = true;
                continue;
            }

            if (space && builder.Length > 0) builder.Append(' ');
            space = false;
            builder.Append(raw switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ة' => 'ه',
                'ى' => 'ي',
                'ـ' => '\0',
                _ => char.ToLowerInvariant(raw),
            });
        }

        return builder.Replace("\0", "").ToString();
    }

    /// <summary>
    /// رمز الفرع المطلوب: الرمز المرسل من الشاشة، وإلا رمز أول فرع يطابق اسمه (من قوائم المركز ثم الجهاز).
    /// يبقى فارغاً إن لم يُعرف، فيُبحث بالاسم.
    /// </summary>
    public static string ResolveBranchCode(string? requested, string? requestedCode, IEnumerable<(string Name, string Code)> branches)
    {
        if (!string.IsNullOrWhiteSpace(requestedCode)) return requestedCode.Trim();
        var wanted = NormalizeBranchName(requested);
        if (wanted.Length == 0) return "";
        foreach (var (name, code) in branches)
        {
            if (!string.IsNullOrWhiteSpace(code) && NormalizeBranchName(name) == wanted) return code.Trim();
        }

        return "";
    }

    /// <summary>فرع محدد ومختار في الفلتر: المصدر الأول هو المركز (ثم قاعدة الفرع إن كان فرع الجهاز).</summary>
    public static bool ReadsCentralFirst(bool? useBranch, string? branchName) =>
        useBranch == true && !string.IsNullOrWhiteSpace(branchName);

    public const char ClassSeparator = '\u001e';

    public static string[] SplitClasses(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var separator = raw.Contains(ClassSeparator) ? ClassSeparator : ',';
        return raw.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static string CostSql(bool lineCost, bool unitCost, bool projected) =>
        CostSql(lineCost, unitCost, projected, false, null);

    public static string CostSql(bool lineCost, bool unitCost, bool projected, bool stockQuantity, string? catalogCost)
    {
        var quantity = stockQuantity ? "COALESCE(line.StockOwnerQuantity, line.Quantity)" : "line.Quantity";
        var parts = new List<string>();
        if (lineCost) parts.Add("line.LineCostSnapshot");
        if (unitCost) parts.Add("(line.UnitCostSnapshot * " + quantity + ")");
        if (projected) parts.Add("(line.ProjectedCostAtPricing * line.Quantity)");
        if (!string.IsNullOrWhiteSpace(catalogCost)) parts.Add(catalogCost);
        return parts.Count == 0 ? "CAST(NULL AS decimal(19, 4))" : "COALESCE(" + string.Join(", ", parts) + ")";
    }

    public static string WithJoins(string fromSql, string? joins)
    {
        if (string.IsNullOrWhiteSpace(joins)) return fromSql;
        var body = string.Join('\n', joins.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var index = fromSql.LastIndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return fromSql.TrimEnd() + "\n" + body + "\n";
        return fromSql[..index] + body + "\n" + fromSql[index..];
    }

    public static string Page(string query) =>
        "SELECT page.* FROM (" + query + ") AS page WHERE page.RowNum > @skip AND page.RowNum <= @skip + @take ORDER BY page.RowNum";

    public static IReadOnlyList<string> DistinctTexts(IEnumerable<string> values)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var value in values)
        {
            var text = value.Trim();
            if (text.Length == 0 || !seen.Add(text)) continue;
            result.Add(text);
        }

        return result;
    }

    public static string ExportFileName(string? branchName, string? branchCode)
    {
        var name = FileToken(branchName);
        var code = FileToken(branchCode);
        var label = code.Length == 0 ? name : name + "-" + code;
        if (label.Length == 0) label = "branch";
        return "مبيعات-" + label + ".xlsx";
    }

    public static string SqlFailure(int number, string? detail)
    {
        var text = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(detail))
        {
            text += " " + detail.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        return text.Length > 2000 ? text[..2000] : text;
    }

    private static string FileToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var chars = value.Trim().Select(ch => ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '-' : ch).ToArray();
        return new string(chars).Trim();
    }

    public static string FailureMessage(int number, string? detail = null)
    {
        if (number is 207 or 208) return "قاعدة هذا الجهاز لا تحتوي جداول المبيعات المحدّثة.";
        var hint = "";
        if (!string.IsNullOrWhiteSpace(detail))
        {
            hint = " " + detail.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (hint.Length > 140) hint = hint[..140];
        }

        return "تعذر قراءة المبيعات من قاعدة هذا الجهاز (" + number.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")." + hint;
    }
}
