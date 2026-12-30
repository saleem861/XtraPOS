using System.Text.Json;

namespace XtraPOS.Api.Labels;

/// <summary>حدود «طباعة الباركود» والتحقق من سطر السجل قبل حفظه.</summary>
public static class LabelRules
{
    public const int MaxPerItem = 999;
    public const int MaxLabels = 5000;
    public const int MaxItems = 500;

    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal) { "Sent", "Window", "Failed" };

    /// <summary>عدد الملصقات من كمية التوريد: عدد صحيح بين 1 و999. الكمية الكسرية (بالوزن) تُنزل إلى أقل عدد صحيح.</summary>
    public static int CountFromSupply(decimal quantity, decimal factor)
    {
        if (factor <= 0) factor = 1;
        return (int)Math.Clamp(decimal.Floor(quantity / factor), 1m, MaxPerItem);
    }

    /// <summary>رسالة الخطأ بالعربية، أو null إن كان سطر السجل سليماً.</summary>
    public static string? Validate(LabelJobRequest job)
    {
        if (job.JobId == Guid.Empty) return "رقم عملية الطباعة ناقص.";
        if (!Statuses.Contains(job.Status ?? "")) return "حالة الطباعة غير معروفة.";
        if (string.IsNullOrWhiteSpace(job.PaperName)) return "نوع الورق ناقص.";
        if (job.Lines is not { Count: > 0 and <= MaxItems }) return "قائمة الملصقات فارغة أو أطول من المسموح.";
        if (job.Lines.Any(line => line.ItemId == Guid.Empty || line.Count is < 1 or > MaxPerItem)) return $"عدد الملصقات لكل صنف من 1 إلى {MaxPerItem}.";
        return job.Lines.Sum(line => line.Count) > MaxLabels ? $"أقصى عدد في المرة الواحدة {MaxLabels} ملصق." : null;
    }

    public static string? Cut(string? text, int length)
    {
        var clean = text?.Trim();
        return string.IsNullOrEmpty(clean) ? null : clean.Length > length ? clean[..length] : clean;
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

public sealed record LabelJobLine(Guid ItemId, string? ItemNumber, string? ItemName, string? Details, int Count);

/// <summary>Status: Sent أُرسلت إلى الطابعة، Window فُتحت نافذة الطباعة، Failed لم تُرسل.</summary>
public sealed record LabelJobRequest(Guid JobId, string? Status, string? StatusNote, string? PaperName, string? PrinterName, IReadOnlyList<LabelJobLine>? Lines);
