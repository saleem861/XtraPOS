using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace XtraPOS.Api.Labels;

/// <summary>جواب أداة الطباعة على ويندوز. Printers تصل مع كل جواب، فتبقى قائمة الشاشة حديثة.</summary>
public sealed record LabelTicketResult(bool Ok, string? Message, string? Printer, IReadOnlyList<LabelTicketPrinter>? Printers);

public sealed record LabelTicketPrinter(string? Name, bool IsDefault);

/// <summary>
/// طباعة الباركود من محل سحابي: المتصفح لا يختار طابعة ولا يحفظ مقاس الرول (معاينة Chrome تقلب كل ورق عرضه أكبر من طوله).
/// الشاشة تضع الملصقات هنا وتأخذ رمزاً، وتفتح به أداة ويندوز (vellpos-labels:)، فتأخذ الملصقات مرة واحدة وتطبعها وتعيد الجواب.
/// ليست خدمة: الأداة تعمل عند الطباعة فقط ثم تُغلق (قرار المالك 30 ديسمبر 2026). الرموز في الذاكرة ولمدة قصيرة.
/// </summary>
public static class LabelTickets
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxLength = 1_000_000;
    private const int MaxTickets = 1000;
    private static readonly ConcurrentDictionary<string, Entry> Tickets = new(StringComparer.Ordinal);

    private sealed class Entry(string body, DateTime expiresAtUtc)
    {
        public string? Body = body;
        public DateTime ExpiresAtUtc { get; } = expiresAtUtc;
        public LabelTicketResult? Result;
    }

    /// <summary>null: الطلب فارغ أو أكبر من المسموح.</summary>
    public static string? Issue(JsonElement request, DateTime nowUtc)
    {
        if (request.ValueKind != JsonValueKind.Object || request.GetRawText() is not { Length: <= MaxLength } body) return null;
        foreach (var pair in Tickets) if (pair.Value.ExpiresAtUtc <= nowUtc) Tickets.TryRemove(pair.Key, out _);
        foreach (var pair in Tickets.OrderBy(item => item.Value.ExpiresAtUtc).Take(Math.Max(0, Tickets.Count - MaxTickets + 1))) Tickets.TryRemove(pair.Key, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        Tickets[token] = new Entry(body, nowUtc + Lifetime);
        return token;
    }

    /// <summary>الملصقات مرة واحدة فقط، فلا تُطبع مرتين.</summary>
    public static string? Take(string token, DateTime nowUtc) =>
        Find(token, nowUtc) is { } entry ? Interlocked.Exchange(ref entry.Body, null) : null;

    public static bool Finish(string token, LabelTicketResult result, DateTime nowUtc) =>
        Find(token, nowUtc) is { Body: null } entry && Interlocked.CompareExchange(ref entry.Result, result, null) is null;

    /// <summary>waiting: لم تأخذها الأداة. taken: أخذتها وتطبع. done: وصل الجواب. gone: انتهى الرمز.</summary>
    public static (string State, LabelTicketResult? Result) State(string token, DateTime nowUtc) =>
        Find(token, nowUtc) is not { } entry ? ("gone", null) : entry.Result is { } result ? ("done", result) : (entry.Body is null ? "taken" : "waiting", null);

    /// <summary>الشاشة يئست من الانتظار: لا تُطبع الملصقات بعدها فجأة. false: أخذتها الأداة قبل الإلغاء.</summary>
    public static bool Cancel(string token, DateTime nowUtc) => Take(token, nowUtc) is not null && Tickets.TryRemove(token, out _);

    private static Entry? Find(string token, DateTime nowUtc) => Tickets.TryGetValue(token, out var entry) && entry.ExpiresAtUtc > nowUtc ? entry : null;
}
