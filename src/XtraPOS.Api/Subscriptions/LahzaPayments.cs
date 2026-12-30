using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace XtraPOS.Api.Subscriptions;

public sealed record CheckoutRequest(string Reference, long AmountMinor, string Currency, string? Email, string? Mobile, string CallbackUrl, Guid OrderId, long OrderNumber);

public sealed record ProviderTransaction(string? TransactionId, string? Reference, string? Status, long? AmountMinor, string? Currency, string? Domain, string? OrderId);

/// <summary>تعذر سؤال المزود (شبكة أو خلل عنده): النتيجة مجهولة، فيُعاد لاحقاً ولا يُفترض فشل ولا نجاح.</summary>
public sealed class PaymentProviderException(string message, bool rejected = false) : Exception(message)
{
    /// <summary>رفض صريح (4xx): لم يُنفَّذ الطلب.</summary>
    public bool Rejected { get; } = rejected;
}

public interface IPaymentProvider
{
    string Name { get; }
    bool IsConfigured { get; }
    bool EmailRequired { get; }
    Task<string> CreateCheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken);
    /// <summary>null = المزود لا يعرف هذا المرجع بعد.</summary>
    Task<ProviderTransaction?> VerifyAsync(string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProviderTransaction>> ListSuccessfulAsync(DateTime from, CancellationToken cancellationToken);
    Task RefundAsync(string reference, long amountMinor, string currency, CancellationToken cancellationToken);
    /// <summary>حالة الاسترداد عند المزود، أو null.</summary>
    Task<string?> RefundStatusAsync(string reference, CancellationToken cancellationToken);
    bool IsAuthentic(ReadOnlySpan<byte> body, string? signature);
}

/// <summary>
/// Lahza (بنك فلسطين) بصفحة الدفع المستضافة: لا تمر أرقام البطاقات بنا إطلاقاً.
/// المرجع: api-docs.lahza.io (transactions, refunds) وdocs.lahza.io (webhooks, verify-payments)، قُرئ 24 ديسمبر 2026.
/// </summary>
public sealed class LahzaPaymentProvider(IHttpClientFactory clients, IOptions<SubscriptionOptions> options, SubscriptionEnvironment environment, ILogger<LahzaPaymentProvider> logger)
    : IPaymentProvider
{
    public const string HttpClientName = "Lahza";
    private const string Official = "https://api.lahza.io";
    private const int MaxPages = 40;

    private SubscriptionOptions.LahzaOptions Settings => options.Value.Lahza;

    public string Name => "Lahza";
    public bool IsConfigured => environment.AcceptsPaymentKey(Settings.SecretKey);
    public bool EmailRequired => Settings.EmailRequired;

    public async Task<string> CreateCheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = request.AmountMinor.ToString(CultureInfo.InvariantCulture),
            ["currency"] = request.Currency,
            ["reference"] = request.Reference,
            ["callback_url"] = request.CallbackUrl,
            ["metadata"] = JsonSerializer.Serialize(new { order_id = request.OrderId, order_number = request.OrderNumber }),
        };
        if (request.Email is not null) body["email"] = request.Email;
        if (request.Mobile is not null) body["mobile"] = request.Mobile;
        using var answer = await SendAsync(HttpMethod.Post, "/transaction/initialize", body, cancellationToken)
            ?? throw new PaymentProviderException("initialize: not found", rejected: true);
        var data = Data(answer);
        var url = Text(data, "authorization_url");
        var reference = Text(data, "reference");
        if (reference != request.Reference || !IsCheckoutUrl(url)) throw new PaymentProviderException("initialize: unexpected answer");
        return url!;
    }

    public async Task<ProviderTransaction?> VerifyAsync(string reference, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, "/transaction/verify/" + Uri.EscapeDataString(reference), null, cancellationToken);
        return answer is null ? null : Read(Data(answer));
    }

    public async Task<IReadOnlyList<ProviderTransaction>> ListSuccessfulAsync(DateTime from, CancellationToken cancellationToken)
    {
        var rows = new List<ProviderTransaction>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var query = $"/transaction?status=success&perPage=100&page={page}&from={Uri.EscapeDataString(from.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))}";
            using var answer = await SendAsync(HttpMethod.Get, query, null, cancellationToken);
            if (answer is null || Data(answer) is not { ValueKind: JsonValueKind.Array } data) break;
            var before = rows.Count;
            rows.AddRange(data.EnumerateArray().Select(Read));
            if (rows.Count - before < 100) break;
        }

        return rows;
    }

    public async Task RefundAsync(string reference, long amountMinor, string currency, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Post, "/refund", new Dictionary<string, object?>
        {
            ["transaction"] = reference, // لحظة ترفض رقم المعاملة (id) هنا وتقبل مرجعنا
            ["amount"] = amountMinor.ToString(CultureInfo.InvariantCulture),
            ["currency"] = currency,
        }, cancellationToken) ?? throw new PaymentProviderException("refund: transaction not found", rejected: true);
    }

    public async Task<string?> RefundStatusAsync(string reference, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, "/refund?reference=" + Uri.EscapeDataString(reference), null, cancellationToken);
        if (answer is null) return null;
        var data = Data(answer);
        if (data.ValueKind == JsonValueKind.Array) data = data.EnumerateArray().FirstOrDefault();
        return Text(data, "status");
    }

    /// <summary>x-lahza-signature = HMAC-SHA256 لنص الطلب الخام بالمفتاح السري، hex. المقارنة بزمن ثابت.</summary>
    public bool IsAuthentic(ReadOnlySpan<byte> body, string? signature)
    {
        if (!IsConfigured || signature is not { Length: 64 }) return false;
        byte[] presented;
        try
        {
            presented = Convert.FromHexString(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(presented, HMACSHA256.HashData(Encoding.UTF8.GetBytes(Settings.SecretKey!), body));
    }

    private bool IsCheckoutUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps && (uri.Host == "lahza.io" || uri.Host.EndsWith(".lahza.io", StringComparison.Ordinal))
            || !environment.IsPublicSite && uri.IsLoopback);

    private async Task<JsonDocument?> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        if (!IsConfigured) throw new PaymentProviderException("not configured", rejected: true);
        using var request = new HttpRequestMessage(method, environment.BaseUrl(Settings.BaseUrl, Official) + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Settings.SecretKey);
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Lahza answered {Status} to {Method} {Path}.", (int)response.StatusCode, method, path.Split('?')[0]);
                var rejected = (int)response.StatusCode is >= 400 and < 500 and not 408 and not 429;
                throw new PaymentProviderException($"HTTP {(int)response.StatusCode}", rejected);
            }

            var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("status", out var ok) && ok.ValueKind == JsonValueKind.True) return document;
            document.Dispose();
            throw new PaymentProviderException("status=false", rejected: true);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning("Lahza could not be reached for {Method} {Path}: {Error}.", method, path.Split('?')[0], exception.GetType().Name);
            throw new PaymentProviderException(exception.GetType().Name);
        }
    }

    private static JsonElement Data(JsonDocument document) => document.RootElement.TryGetProperty("data", out var data) ? data : default;

    public static ProviderTransaction Read(JsonElement data) => new(
        Text(data, "id"), Text(data, "reference"), Text(data, "status"),
        long.TryParse(Text(data, "amount"), NumberStyles.None, CultureInfo.InvariantCulture, out var amount) ? amount : null,
        Text(data, "currency"), Text(data, "domain"), OrderIdOf(data));

    internal static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch { JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetRawText(), _ => null }
            : null;

    private static string? OrderIdOf(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("metadata", out var metadata)) return null;
        // لحظة تعيد النص المرسل داخل مصفوفة من عنصر واحد.
        if (metadata.ValueKind == JsonValueKind.Array) metadata = metadata.EnumerateArray().FirstOrDefault();
        if (metadata.ValueKind == JsonValueKind.Object) return Text(metadata, "order_id");
        if (metadata.ValueKind != JsonValueKind.String) return null;
        try
        {
            using var inner = JsonDocument.Parse(metadata.GetString()!);
            return Text(inner.RootElement, "order_id");
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
