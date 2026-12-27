using Anthropic.Models.Messages;

namespace XtraPOS.Api.Ai;

/// <summary>تكلفة كل طلب بالدولار حسب النموذج، والسقف الشهري لكل استهلاك الذكاء الاصطناعي في المنشأة.</summary>
public static class AiPricing
{
    /// <summary>نموذج «جعفر» (اختيار المالك 27 ديسمبر 2026).</summary>
    public const string JaafarModel = "claude-sonnet-5-6";

    /// <summary>السقف الشهري الذي اختاره المالك، حتى يغيّره من الشاشة.</summary>
    public const decimal DefaultMonthlyCapUsd = 100m;

    public const decimal MaxMonthlyCapUsd = 1000m;

    /// <summary>دولار لكل مليون رمز: داخل، خارج، كتابة الذاكرة المؤقتة (5 دقائق)، قراءتها.</summary>
    private sealed record Rates(decimal Input, decimal Output, decimal CacheWrite, decimal CacheRead);

    private static readonly Rates Haiku = new(AiCostEstimator.InputPerMillion, AiCostEstimator.OutputPerMillion, 0.125m, 0.01m);
    private static readonly Rates Sonnet = new(2m, 10m, 2.50m, 0.10m);

    // نموذج غير معروف يُحسب بسعر Sonnet: الخطأ نحو الأغلى يوقف قبل السقف لا بعده.
    private static Rates For(string model) => model.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? Haiku : Sonnet;

    public static decimal Cost(string model, long input, long output, long cacheWrite, long cacheRead)
    {
        var rates = For(model);
        return decimal.Round((input * rates.Input + output * rates.Output + cacheWrite * rates.CacheWrite + cacheRead * rates.CacheRead) / 1_000_000m, 6);
    }

    public static AiUsage UsageOf(string model, Usage usage)
    {
        var write = usage.CacheCreationInputTokens ?? 0;
        var read = usage.CacheReadInputTokens ?? 0;
        return new(usage.InputTokens + write + read, usage.OutputTokens, Cost(model, usage.InputTokens, usage.OutputTokens, write, read));
    }

    /// <summary>أول الشهر الحالي بتوقيت المحل، بتوقيت UTC كما هو في السجل.</summary>
    public static DateTime MonthStartUtc(DateTime utcNow, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone);
        return TimeZoneInfo.ConvertTimeToUtc(new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified), zone);
    }

    /// <summary>ok، أو warning من 80%، أو stopped عند السقف.</summary>
    public static string Level(decimal spent, decimal cap) =>
        spent >= cap ? "stopped" : spent >= cap * 0.8m ? "warning" : "ok";

    public static string CapReached(decimal cap) =>
        $"وصل استهلاك الذكاء الاصطناعي هذا الشهر إلى السقف (${cap:0.##}). يرفعه مدير النظام من إعدادات جعفر.";
}
