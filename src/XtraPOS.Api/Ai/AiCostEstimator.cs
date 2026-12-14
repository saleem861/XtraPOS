namespace XtraPOS.Api.Ai;

/// <summary>تقدير تكلفة السؤال قبل الإجابة (الخيار الاقتصادي: Claude Haiku 5.5).</summary>
public static class AiCostEstimator
{
    /// <summary>النموذج الاقتصادي: أرخص نموذج قادر.</summary>
    public const string DefaultModel = "claude-haiku-5-5";

    /// <summary>أسعار Haiku 5.5 بالدولار لكل مليون رمز (حتى 100 ألف رمز في الطلب).</summary>
    public const decimal InputPerMillion = 0.10m;
    public const decimal OutputPerMillion = 0.50m;

    /// <summary>رموز التعليمات والأدوات الثابتة في كل خطوة تقريباً.</summary>
    public const int BaseTokensPerStep = 1800;
    public const int TokensPerRow = 30;
    public const int OutputTokensPerStep = 180;
    public const int MaxRowsPerQuery = 50;

    /// <summary>فوق هذا العدد من الرموز يُنبَّه المستخدم أن السؤال مكلف.</summary>
    public const int ExpensiveTokens = 25_000;
    public const int MediumTokens = 8_000;

    public sealed record Estimate(int Queries, int Rows, int Tokens, decimal CostUsd, string Level, bool Expensive);

    public static decimal Cost(long inputTokens, long outputTokens) =>
        decimal.Round(inputTokens * InputPerMillion / 1_000_000m + outputTokens * OutputPerMillion / 1_000_000m, 6);

    /// <summary>
    /// كل استعلام خطوة: تُعاد التعليمات والمحادثة كلها مع نتائج الاستعلامات السابقة.
    /// rows = عدد الصفوف التي يحتاجها السؤال (يُقص كل استعلام عند 50 صفاً).
    /// </summary>
    public static Estimate For(int queries, int rows)
    {
        queries = Math.Clamp(queries, 1, 20);
        rows = Math.Clamp(rows, 0, 100_000);
        var steps = queries + 1;
        var rowsPerQuery = Math.Min(MaxRowsPerQuery, (int)Math.Ceiling(rows / (double)queries));
        var rowTokens = rowsPerQuery * TokensPerRow;
        long input = 0;
        for (var step = 0; step < steps; step++)
        {
            input += BaseTokensPerStep + step * (rowTokens + 120);
        }

        long output = steps * OutputTokensPerStep + 250;
        // سؤال يحتاج آلاف الصفوف لا يُجاب بدقة من 50 صفاً: المساعد يكرر الاستعلامات، فالتكلفة أكبر.
        if (rows > MaxRowsPerQuery * queries) input += Math.Min(200_000, (rows - MaxRowsPerQuery * queries) * 4L);
        var tokens = (int)Math.Min(int.MaxValue, input + output);
        var level = tokens >= ExpensiveTokens ? "high" : tokens >= MediumTokens ? "medium" : "low";
        return new Estimate(queries, rows, tokens, Cost(input, output), level, tokens >= ExpensiveTokens);
    }

    private static readonly string[] BroadWords =
    [
        "كل", "جميع", "كافة", "كامل", "تفصيل", "تفصيلي", "بالتفصيل", "سنة", "السنة", "سنوي", "شهور", "لكل", "قائمة", "اعرض", "all", "every", "list",
    ];

    /// <summary>تقدير سريع بلا ذكاء اصطناعي (قبل «حلل السؤال»): من طول السؤال وكلمات الشمول.</summary>
    public static Estimate Quick(string? question)
    {
        var text = (question ?? "").Trim();
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var broad = words.Count(word => BroadWords.Any(b => word.Equals(b, StringComparison.OrdinalIgnoreCase) || word.StartsWith("و" + b, StringComparison.Ordinal) || word.StartsWith("ال" + b, StringComparison.Ordinal)));
        var queries = 1 + Math.Min(4, words.Length / 12) + Math.Min(3, broad);
        var rows = broad == 0 ? 20 : broad == 1 ? 300 : 3000;
        return For(queries, rows);
    }
}
