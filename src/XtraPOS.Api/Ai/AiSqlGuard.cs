using System.Text.RegularExpressions;

namespace XtraPOS.Api.Ai;

/// <summary>
/// حارس جمل SQL التي يكتبها المساعد الذكي. القراءة: جملة SELECT واحدة (أو WITH ... SELECT) بلا أي أمر تعديل.
/// القراءة تُنفّذ أيضاً داخل معاملة تُلغى دائماً، فالحارس طبقة أولى لا الوحيدة.
/// </summary>
public static partial class AiSqlGuard
{
    public const int MaxSqlLength = 4000;

    private static readonly string[] ForbiddenEverywhere =
    [
        "DROP", "ALTER", "CREATE", "TRUNCATE", "EXEC", "EXECUTE", "GRANT", "REVOKE", "DENY", "BACKUP", "RESTORE",
        "SHUTDOWN", "DBCC", "WAITFOR", "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "OPENXML", "BULK", "RECONFIGURE",
        "KILL", "USE", "SETUSER", "MERGE", "GO", "DECLARE", "BEGIN", "COMMIT", "ROLLBACK", "SAVE", "TRAN", "TRANSACTION",
        "SP_EXECUTESQL", "XP_CMDSHELL",
    ];

    private static readonly string[] ForbiddenInRead = ["INSERT", "UPDATE", "DELETE", "INTO", "OUTPUT", "SET"];

    /// <summary>
    /// ما لا يخرج إلى Claude (وعد المالك 27 ديسمبر 2026): أرقام هواتف الزبائن وكلمات المرور والمفاتيح والرموز.
    /// يُمنع أي اسم فيه إحدى هذه الكلمات، عموداً كان أو جدولاً. JSON و PAYLOAD: نسخ المزامنة فيها أرقام الزبائن.
    /// </summary>
    private static readonly string[] PrivateParts =
    [
        "PHONE", "MOBILE", "E164", "WHATSAPP", "EMAIL", "PASSWORD", "HASH", "TOKEN", "SECRET", "APIKEY", "CREDENTIAL", "PASSKEY",
        "PUBLICKEY", "PROTECTED", "OTP", "ATTENDANCEPIN", "LICENSE", "JSON", "XML", "PAYLOAD",
        // القسائم والدفعات والتوقيعات وحسابات البنوك: لا تُقرأ ولا تُعدّل إلا من شاشاتها.
        "PAYROLL", "STAFFEMPLOYMENT", "STAFFALLOWANCES", "STAFFLEAVES",
    ];

    /// <summary>جداول لا يقرؤها المساعد: محادثات المديرين ومفتاحه، وإعدادات النظام، ونسخ المزامنة.</summary>
    private static readonly string[] PrivateTables =
    [
        "AISETTINGS", "AICONVERSATIONS", "AIMESSAGES", "AIMEMORIES", "AICOMMANDS", "AISTAFFACCESS", "AIACTIVITYLOG", "SYSTEMSETTINGS", "SYNCCHANGELOG", "SYNCINBOX", "SYNCOUTBOX",
        "SYNCENDPOINTS", "BRANCHSQLENDPOINTS",
    ];

    /// <summary>«الأصناف السرية» (SecretItemLimits) اسم ميزة في البرنامج، لا كلمة سر.</summary>
    public static bool IsPrivateName(string? name)
    {
        var upper = (name ?? "").Trim().ToUpperInvariant();
        return upper != "SECRETITEMLIMITS" && (PrivateTables.Contains(upper) || PrivateParts.Any(part => upper.Contains(part, StringComparison.Ordinal)));
    }

    /// <summary>يعيد نص الخطأ بالعربية، أو null إذا كانت جملة قراءة مقبولة.</summary>
    public static string? CheckRead(string? sql)
    {
        var problem = CommonProblem(sql, out var clean, out var words);
        if (problem is not null) return problem;
        if (words[0] is not ("SELECT" or "WITH")) return "جملة القراءة يجب أن تبدأ بـ SELECT.";
        var bad = words.FirstOrDefault(word => ForbiddenInRead.Contains(word));
        if (bad is not null) return $"جملة القراءة لا تقبل {bad}.";
        var hidden = words.FirstOrDefault(IsPrivateName);
        if (hidden is not null) return $"{hidden} بيانات خاصة لا يقرؤها المساعد.";
        // «*» قد تجلب عموداً خاصاً تحت اسم آخر (WITH أو UNION): الأعمدة تُكتب بأسمائها.
        return StarPattern().IsMatch(StringLiteralPattern().Replace(clean, " ")) ? "اكتب أسماء الأعمدة بدل «*»." : null;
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

    // COUNT(*) والضرب مسموحان؛ الممنوع «*» في قائمة الأعمدة.
    [GeneratedRegex(@"(?:\bSELECT(?:\s+(?:ALL|DISTINCT))?(?:\s+TOP\s*(?:\([^)]*\)|\d+)(?:\s+PERCENT)?(?:\s+WITH\s+TIES)?)?|,|\.)\s*\*", RegexOptions.IgnoreCase)]
    private static partial Regex StarPattern();
}
