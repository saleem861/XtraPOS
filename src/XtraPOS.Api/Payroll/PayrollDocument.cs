using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using XtraPOS.Api.Sales;

namespace XtraPOS.Api.Payroll;

public sealed record PayrollDocumentLine(string Kind, string Label, decimal? Quantity, decimal? Rate, decimal Amount);

/// <summary>قسيمة ضمن دفعة: ما سدّدته الدفعة منها، وما بقي عليها بعدها.</summary>
public sealed record PayrollDocumentPart(int SlipNumber, DateOnly From, DateOnly To, decimal Amount, decimal Remaining);

/// <summary>
/// محتوى قسيمة أو سند استلام كما صدر. ترتيب الحقول هنا هو الشكل المعياري: يُكتب نصاً مرة واحدة، والبصمة والتوقيع على هذا النص نفسه.
/// أي تغيير في الحقول أو ترتيبها يرفع <see cref="Schema"/>، والمحفوظ القديم يبقى كما كُتب.
/// </summary>
public sealed record PayrollDocument
{
    public const int CurrentSchema = 1;
    public const string Shekel = "₪";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [JsonPropertyOrder(1)] public int Schema { get; init; } = CurrentSchema;
    /// <summary>Slip أو Receipt.</summary>
    [JsonPropertyOrder(2)] public string Type { get; init; } = "";
    [JsonPropertyOrder(3)] public Guid DocumentId { get; init; }
    [JsonPropertyOrder(4)] public int Version { get; init; } = 1;
    [JsonPropertyOrder(5)] public Guid CompanyId { get; init; }
    [JsonPropertyOrder(6)] public string Company { get; init; } = "";
    /// <summary>القسيمة أو الدفعة.</summary>
    [JsonPropertyOrder(7)] public Guid SourceId { get; init; }
    [JsonPropertyOrder(8)] public int Number { get; init; }
    [JsonPropertyOrder(9)] public Guid EmployeeId { get; init; }
    [JsonPropertyOrder(10)] public string EmployeeName { get; init; } = "";
    [JsonPropertyOrder(11)] public string? EmployeeNumber { get; init; }
    [JsonPropertyOrder(12)] public string? JobTitle { get; init; }
    [JsonPropertyOrder(13)] public DateOnly IssuedOn { get; init; }
    [JsonPropertyOrder(14)] public string IssuedBy { get; init; } = "";
    [JsonPropertyOrder(15)] public string Currency { get; init; } = Shekel;

    // القسيمة
    [JsonPropertyOrder(20)] public string? PayType { get; init; }
    [JsonPropertyOrder(21)] public decimal? Rate { get; init; }
    [JsonPropertyOrder(22)] public string? Cycle { get; init; }
    [JsonPropertyOrder(23)] public DateOnly? From { get; init; }
    [JsonPropertyOrder(24)] public DateOnly? To { get; init; }
    [JsonPropertyOrder(25)] public IReadOnlyList<PayrollDocumentLine>? Lines { get; init; }
    [JsonPropertyOrder(26)] public decimal? Gross { get; init; }
    [JsonPropertyOrder(27)] public decimal? Deductions { get; init; }
    [JsonPropertyOrder(28)] public decimal? Net { get; init; }
    [JsonPropertyOrder(29)] public decimal? PreviousUnpaid { get; init; }
    [JsonPropertyOrder(30)] public decimal? AdvancesLeft { get; init; }

    // سند الاستلام
    [JsonPropertyOrder(40)] public string? Kind { get; init; }
    [JsonPropertyOrder(41)] public decimal? Amount { get; init; }
    [JsonPropertyOrder(42)] public string? Method { get; init; }
    [JsonPropertyOrder(43)] public string? Reference { get; init; }
    [JsonPropertyOrder(44)] public IReadOnlyList<PayrollDocumentPart>? Covers { get; init; }
    [JsonPropertyOrder(45)] public string? AckText { get; init; }

    public string ToCanonical() => JsonSerializer.Serialize(this, Json);

    public static PayrollDocument Read(string canonical) => JsonSerializer.Deserialize<PayrollDocument>(canonical, Json)!;

    public static byte[] HashOf(string canonical) => SHA256.HashData(Encoding.UTF8.GetBytes(canonical));

    /// <summary>نص الإقرار عن هذه الدفعة وحدها.</summary>
    public static string AckTextOf(string kind, decimal amount, DateOnly paidOn, IReadOnlyCollection<PayrollDocumentPart> covers)
    {
        var what = kind switch
        {
            "Advance" => "سلفة على الراتب",
            "Bonus" => "مكافأة",
            "Overtime" => "أجر عمل إضافي",
            _ when covers.Count == 1 && covers.First() is var part => $"{(part.Remaining > 0 ? "دفعة من " : "")}قسيمة رقم {part.SlipNumber} للفترة من {PayrollRules.Text(part.From)} إلى {PayrollRules.Text(part.To)}",
            _ => $"القسائم رقم {string.Join(" و", covers.Select(part => part.SlipNumber))} للفترة من {PayrollRules.Text(covers.Min(part => part.From))} إلى {PayrollRules.Text(covers.Max(part => part.To))}",
        };
        return $"أقر باستلام مبلغ {PayrollRules.Money(amount)} {Shekel} بتاريخ {PayrollRules.Text(paidOn)} عن {what}، دون أن يشكل ذلك تنازلاً عن أي مستحقات أو حقوق أخرى.";
    }
}
