using System.Text.RegularExpressions;

namespace XtraPOS.Api.Ai;

/// <summary>
/// حارس جمل SQL التي يكتبها المساعد الذكي. القراءة: جملة SELECT واحدة (أو WITH ... SELECT) بلا أي أمر تعديل.
/// الكتابة: جملة UPDATE / INSERT / DELETE واحدة على جدول من قائمة مسموحة، و UPDATE/DELETE بشرط WHERE.
/// القراءة تُنفّذ أيضاً داخل معاملة تُلغى دائماً، فالحارس طبقة أولى لا الوحيدة.
/// </summary>
public static partial class AiSqlGuard
{
    public const int MaxSqlLength = 4000;

    /// <summary>الجداول التي يسمح للمساعد بتعديلها (بعد موافقة المدير). لا مبيعات ولا ديون ولا مستخدمين ولا صلاحيات ولا ترحيل.</summary>
    public static readonly IReadOnlySet<string> WritableTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Items",
        "ItemPrices",
        "ItemUnits",
        "ItemInventorySettings",
        "Customers",
        "CustomerClassifications",
        "Suppliers",
        "PriceTypes",
        "FinanceFixedCosts",
        "CashExpenseDestinations",
        "QuickItemSets",
        "QuickItemSetLines",
        "CustomerStarThresholds",
    };

    private static readonly string[] ForbiddenEverywhere =
    [
        "DROP", "ALTER", "CREATE", "TRUNCATE", "EXEC", "EXECUTE", "GRANT", "REVOKE", "DENY", "BACKUP", "RESTORE",
        "SHUTDOWN", "DBCC", "WAITFOR", "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "OPENXML", "BULK", "RECONFIGURE",
        "KILL", "USE", "SETUSER", "MERGE", "GO", "DECLARE", "BEGIN", "COMMIT", "ROLLBACK", "SAVE", "TRAN", "TRANSACTION",
        "SP_EXECUTESQL", "XP_CMDSHELL",
    ];

    private static readonly string[] ForbiddenInRead = ["INSERT", "UPDATE", "DELETE", "INTO", "OUTPUT", "SET"];

    /// <summary>يعيد نص الخطأ بالعربية، أو null إذا كانت جملة قراءة مقبولة.</summary>
    public static string? CheckRead(string? sql)
    {
        var problem = CommonProblem(sql, out var clean, out var words);
        if (problem is not null) return problem;
        if (words[0] is not ("SELECT" or "WITH")) return "جملة القراءة يجب أن تبدأ بـ SELECT.";
        var bad = words.FirstOrDefault(word => ForbiddenInRead.Contains(word));
        if (bad is not null) return $"جملة القراءة لا تقبل {bad}.";
        return clean.Length == 0 ? "الجملة فارغة." : null;
    }

    /// <summary>يعيد نص الخطأ بالعربية، أو null إذا كانت جملة تعديل مقبولة. table = الجدول المستهدف.</summary>
    public static string? CheckWrite(string? sql, out string table)
    {
        table = "";
        var problem = CommonProblem(sql, out var clean, out var words);
        if (problem is not null) return problem;
        var verb = words[0];
        if (verb is not ("UPDATE" or "INSERT" or "DELETE")) return "التعديل يجب أن يكون جملة UPDATE أو INSERT أو DELETE واحدة.";
        if (words.Count(word => word is "UPDATE" or "INSERT" or "DELETE") > 1) return "جملة تعديل واحدة فقط في كل مرة.";

        var target = TargetPattern().Match(clean);
        if (!target.Success) return "لم أتعرف على الجدول المستهدف.";
        table = target.Groups["table"].Value;
        if (!WritableTables.Contains(table)) return $"لا يُسمح للمساعد بتعديل الجدول {table}.";
        if (verb is "UPDATE" or "DELETE" && !words.Contains("WHERE")) return "التعديل أو الحذف يحتاج شرط WHERE.";
        if (words.Contains("OUTPUT") || words.Contains("SET") && verb is not "UPDATE") return "صيغة التعديل غير مسموحة.";
        // خارج الأقواس: لا FROM ولا JOIN في UPDATE، و FROM واحدة فقط مباشرة بعد DELETE (فلا يُستهدف جدول آخر بالاسم المستعار).
        var top = Words(TopLevel(clean));
        if (top.Contains("JOIN")) return "استعمل جدولاً واحداً (بدون JOIN).";
        if (verb is "UPDATE" && top.Contains("FROM")) return "استعمل UPDATE بسيطاً على جدول واحد (بدون FROM).";
        if (verb is "DELETE" && top.Count(word => word == "FROM") > (top.Count > 1 && top[1] == "FROM" ? 1 : 0)) return "استعمل DELETE بسيطاً على جدول واحد.";
        return null;
    }

    private static string? CommonProblem(string? sql, out string clean, out List<string> words)
    {
        clean = (sql ?? "").Trim();
        words = [];
        if (clean.Length == 0) return "الجملة فارغة.";
        if (clean.Length > MaxSqlLength) return "الجملة طويلة جداً.";
        clean = clean.TrimEnd(';').TrimEnd();
        var code = StringLiteralPattern().Replace(clean, " ");
        if (code.Contains('\'', StringComparison.Ordinal)) return "نص مقتبس غير مكتمل.";
        if (code.Contains("--", StringComparison.Ordinal) || code.Contains("/*", StringComparison.Ordinal)) return "لا تكتب تعليقات داخل الجملة.";
        if (code.Contains(';', StringComparison.Ordinal)) return "جملة واحدة فقط.";
        words = Words(clean);
        if (words.Count == 0) return "الجملة فارغة.";
        var bad = words.FirstOrDefault(word => ForbiddenEverywhere.Contains(word) || word.StartsWith("XP_", StringComparison.Ordinal) || word.StartsWith("SP_", StringComparison.Ordinal));
        return bad is null ? null : $"الأمر {bad} غير مسموح.";
    }

    /// <summary>الجملة بعد حذف ما بين الأقواس والنصوص المقتبسة (المستوى الأعلى فقط).</summary>
    internal static string TopLevel(string sql)
    {
        var text = StringLiteralPattern().Replace(sql, " ");
        var builder = new System.Text.StringBuilder(text.Length);
        var depth = 0;
        foreach (var ch in text)
        {
            if (ch == '(') { depth++; builder.Append(' '); continue; }
            if (ch == ')') { depth = Math.Max(0, depth - 1); builder.Append(' '); continue; }
            builder.Append(depth == 0 ? ch : ' ');
        }

        return builder.ToString();
    }

    /// <summary>كلمات الجملة خارج النصوص المقتبسة، بأحرف كبيرة.</summary>
    internal static List<string> Words(string sql)
    {
        var withoutStrings = StringLiteralPattern().Replace(sql, " ");
        return WordPattern().Matches(withoutStrings).Select(match => match.Value.ToUpperInvariant()).ToList();
    }

    [GeneratedRegex(@"N?'(?:[^']|'')*'")]
    private static partial Regex StringLiteralPattern();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"^\s*(?:UPDATE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?|INSERT\s+(?:INTO\s+)?|DELETE\s+(?:TOP\s*\(\s*\d+\s*\)\s+)?(?:FROM\s+)?)(?:\[?dbo\]?\.)?\[?(?<table>[A-Za-z_][A-Za-z0-9_]*)\]?", RegexOptions.IgnoreCase)]
    private static partial Regex TargetPattern();
}
