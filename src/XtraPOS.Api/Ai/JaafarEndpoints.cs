using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Ai;

/// <summary>
/// «جعفر» لمدير النظام وحده. الرسالة تُحفظ ويُرد فوراً برقم الجواب، والجواب يُحضَّر في الخلفية ثم يُحفظ في المحادثة.
/// </summary>
public static class JaafarEndpoints
{
    public const int MaxMessageLength = 4000;
    private const string NotOwner = "جعفر لمدير النظام فقط.";
    private const string NoConversation = "المحادثة غير موجودة.";

    /// <summary>Retry: يعيد محاولة آخر رسالة بقيت بلا جواب، دون كتابتها مرة ثانية.</summary>
    public sealed record SendRequest(Guid? ConversationId, string? Text, bool Retry = false);
    public sealed record CapRequest(decimal CapUsd);

    public static void MapJaafarEndpoints(this WebApplication app)
    {
        app.MapGet("/api/ai/jaafar/status", StatusAsync);
        app.MapPut("/api/ai/jaafar/cap", SaveCapAsync);
        app.MapGet("/api/ai/jaafar/conversations", ConversationsAsync);
        app.MapGet("/api/ai/jaafar/conversations/{id:guid}", ConversationAsync);
        app.MapDelete("/api/ai/jaafar/conversations/{id:guid}", DeleteConversationAsync);
        app.MapGet("/api/ai/jaafar/memories", MemoriesAsync);
        app.MapDelete("/api/ai/jaafar/memories/{id:long}", ForgetAsync);
        app.MapPost("/api/ai/jaafar/messages", SendAsync);
        app.MapGet("/api/ai/jaafar/turns/{id:guid}", TurnAsync);
    }

    public static string? CheckMessage(string? text)
    {
        var length = (text ?? "").Trim().Length;
        return length == 0 ? "اكتب رسالتك أولاً." : length > MaxMessageLength ? $"الرسالة طويلة. الحد {MaxMessageLength} حرف." : null;
    }

    public static string? CheckCap(decimal cap) =>
        cap is < 1m or > AiPricing.MaxMonthlyCapUsd ? $"السقف بين 1 و{AiPricing.MaxMonthlyCapUsd:0} دولار." : null;

    private static async Task<IResult> StatusAsync(HttpContext http, AuthService auth, IConfiguration configuration, JaafarTurns turns, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        var settings = await AiAssistantEndpoints.ReadSettingsAsync(opened.Central, configuration, opened.Caller.BusinessId, cancellationToken);
        var running = turns.Running(opened.Caller.UserId);
        return Results.Ok(new
        {
            configured = !string.IsNullOrWhiteSpace(settings.ApiKey),
            keyHint = AiAssistantEndpoints.KeyHint(settings.ApiKey),
            spending = await JaafarStore.SpendingAsync(opened.Central, opened.Caller.BusinessId, cancellationToken),
            running = running is null ? null : new { turnId = running.Id, conversationId = running.ConversationId },
        });
    }

    private static async Task<IResult> SaveCapAsync(CapRequest request, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        if (CheckCap(request.CapUsd) is { } problem) return AiAssistantEndpoints.Message(problem, StatusCodes.Status400BadRequest);
        var cap = decimal.Round(request.CapUsd, 2);
        await JaafarStore.SaveCapAsync(opened.Central, opened.Caller, cap, cancellationToken);
        await AiAssistantEndpoints.LogAsync(opened.Central, opened.Caller, "SetCap", null, $"السقف الشهري {cap:0.##} دولار", null, null, null, cancellationToken);
        return Results.Ok(new { spending = await JaafarStore.SpendingAsync(opened.Central, opened.Caller.BusinessId, cancellationToken) });
    }

    private static async Task<IResult> ConversationsAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        return opened.Error ?? Results.Ok(new { conversations = await JaafarStore.ConversationsAsync(opened.Central, opened.Caller, cancellationToken) });
    }

    private static async Task<IResult> ConversationAsync(Guid id, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        var messages = await JaafarStore.MessagesAsync(opened.Central, opened.Caller, id, cancellationToken);
        return messages is null ? AiAssistantEndpoints.Message(NoConversation, StatusCodes.Status404NotFound) : Results.Ok(new { messages });
    }

    private static async Task<IResult> DeleteConversationAsync(Guid id, HttpContext http, AuthService auth, JaafarTurns turns, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        if (turns.Running(opened.Caller.UserId)?.ConversationId == id) return AiAssistantEndpoints.Message("جعفر ما زال يجيب في هذه المحادثة. انتظر حتى ينتهي.", StatusCodes.Status409Conflict);
        await JaafarStore.DeleteConversationAsync(opened.Central, opened.Caller, id, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> MemoriesAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        return opened.Error ?? Results.Ok(new { memories = await JaafarStore.MemoriesAsync(opened.Central, opened.Caller, cancellationToken) });
    }

    private static async Task<IResult> ForgetAsync(long id, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        await JaafarStore.ForgetAsync(opened.Central, opened.Caller, id, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> TurnAsync(Guid id, HttpContext http, AuthService auth, JaafarTurns turns, CancellationToken cancellationToken)
    {
        var caller = await OwnerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        return turns.Find(id, caller.Caller!.UserId) is not { } turn
            ? AiAssistantEndpoints.Message("انقطع الجواب. حاول مرة ثانية.", StatusCodes.Status404NotFound)
            : Results.Ok(new { done = turn.Outcome is not null, step = turn.Step, message = turn.Outcome?.Message, error = turn.Outcome?.Error });
    }

    private static async Task<IResult> SendAsync(SendRequest request, HttpContext http, AuthService auth, IConfiguration configuration, JaafarTurns turns, ILogger<JaafarTurns> logger, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        var (caller, central) = (opened.Caller, opened.Central);
        if (!request.Retry && CheckMessage(request.Text) is { } problem) return AiAssistantEndpoints.Message(problem, StatusCodes.Status400BadRequest);
        var settings = await AiAssistantEndpoints.ReadSettingsAsync(central, configuration, caller.BusinessId, cancellationToken);
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return AiAssistantEndpoints.Message(AiAssistantEndpoints.NoKey, StatusCodes.Status503ServiceUnavailable);
        var spending = await JaafarStore.SpendingAsync(central, caller.BusinessId, cancellationToken);
        if (spending.Level == "stopped") return AiAssistantEndpoints.Message(AiPricing.CapReached(spending.CapUsd), StatusCodes.Status409Conflict);

        List<JaafarMessage>? conversation = null;
        if (request.ConversationId is { } existing)
        {
            conversation = await JaafarStore.MessagesAsync(central, caller, existing, cancellationToken);
            if (conversation is null) return AiAssistantEndpoints.Message(NoConversation, StatusCodes.Status404NotFound);
        }

        if (request.Retry && conversation is not [.., { Author: "user" }]) return AiAssistantEndpoints.Message("لا توجد رسالة بلا جواب.", StatusCodes.Status409Conflict);
        var conversationId = request.ConversationId ?? await JaafarStore.CreateConversationAsync(central, caller, request.Text!, cancellationToken);
        if (turns.TryStart(caller.UserId, conversationId) is not { } turn)
        {
            if (request.ConversationId is null) await JaafarStore.DeleteConversationAsync(central, caller, conversationId, CancellationToken.None);
            return AiAssistantEndpoints.Message("جعفر ما زال يجيب عن رسالتك السابقة.", StatusCodes.Status409Conflict);
        }

        try
        {
            if (!request.Retry) await JaafarStore.AddMessageAsync(central, conversationId, "user", request.Text!.Trim(), cancellationToken);
            conversation = await JaafarStore.MessagesAsync(central, caller, conversationId, cancellationToken) ?? [];
            var memories = await JaafarStore.MemoriesAsync(central, caller, cancellationToken);
            var connectionString = await AiAssistantEndpoints.CentralConnectionStringAsync(http, cancellationToken) ?? throw new AiAssistantException(AiAssistantEndpoints.CentralMissing);
            var model = configuration["Ai:JaafarModel"] is { Length: > 0 } configured ? configured : AiPricing.JaafarModel;
            // لا شيء من الطلب نفسه يدخل الخلفية (خدماته تُغلق مع نهايته): النصوص والاتصال فقط.
            var work = new Work(caller, settings.ApiKey, model, conversation, memories, spending.CapUsd - spending.SpentUsd, connectionString);
            _ = Task.Run(() => RunAsync(turn, work, logger), CancellationToken.None);
        }
        catch
        {
            turn.Outcome = new(null, "تعذر إرسال الرسالة. حاول مرة ثانية.");
            throw;
        }

        return Results.Ok(new { conversationId, turnId = turn.Id });
    }

    private sealed record Work(AiCaller Caller, string ApiKey, string Model, IReadOnlyList<JaafarMessage> Conversation, IReadOnlyList<JaafarMemory> Memories, decimal BudgetLeft, string ConnectionString);

    private static async Task RunAsync(JaafarTurn turn, Work work, ILogger logger)
    {
        using var timeout = new CancellationTokenSource(JaafarTurns.MaxDuration);
        AiUsage? usage = null;
        JaafarOutcome outcome;
        try
        {
            var answer = await JaafarService.AnswerAsync(
                AiAssistantService.Client(work.ApiKey), work.Model, work.Caller, work.Conversation, work.Memories, work.BudgetLeft,
                token => AiAssistantEndpoints.OpenAsync(work.ConnectionString, token),
                step => turn.Step = step,
                total => usage = total,
                timeout.Token);
            await using var central = await AiAssistantEndpoints.OpenAsync(work.ConnectionString, CancellationToken.None);
            var id = await JaafarStore.AddMessageAsync(central, turn.ConversationId, "jaafar", answer, CancellationToken.None);
            outcome = new(new JaafarMessage(id, "jaafar", answer, DateTime.UtcNow), null);
        }
        catch (Exception error)
        {
            if (error is not AiAssistantException) logger.LogWarning(error, "Jaafar turn {TurnId} failed.", turn.Id);
            outcome = new(null, timeout.IsCancellationRequested ? "أخذ الجواب وقتاً طويلاً وتوقف. جرّب سؤالاً أقصر." : AiAssistantService.Explain(error));
        }

        try
        {
            if (usage is not null)
            {
                // نص الرسالة يبقى في المحادثة وحدها، فحذفها يحذفه.
                await using var central = await AiAssistantEndpoints.OpenAsync(work.ConnectionString, CancellationToken.None);
                await AiAssistantEndpoints.LogAsync(central, work.Caller, "Jaafar", null, work.Model, null, null, usage, CancellationToken.None);
            }
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Jaafar usage for turn {TurnId} was not recorded.", turn.Id);
        }
        finally
        {
            // بعد تسجيل التكلفة: الشاشة تقرأ الاستهلاك الجديد فور ظهور الجواب.
            turn.Outcome = outcome;
        }
    }

    // ---------- مشترك ----------

    private sealed class Opened(AiCaller? caller, SqlConnection? central, IResult? error) : IAsyncDisposable
    {
        public IResult? Error { get; } = error;
        public AiCaller Caller => caller!;
        public SqlConnection Central => central!;
        public ValueTask DisposeAsync() => central?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private static async Task<(AiCaller? Caller, IResult? Error)> OwnerAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var caller = await AiAssistantEndpoints.CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return (null, caller.Error);
        return AiAssistantEndpoints.CanSetKey(caller.User!) ? (caller.Caller, null) : (null, AiAssistantEndpoints.Message(NotOwner, StatusCodes.Status403Forbidden));
    }

    private static async Task<Opened> OpenAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var owner = await OwnerAsync(http, auth, cancellationToken);
        if (owner.Error is not null) return new(null, null, owner.Error);
        var central = await AiAssistantEndpoints.OpenCentralAsync(http, cancellationToken);
        if (central is null) return new(null, null, AiAssistantEndpoints.Message(AiAssistantEndpoints.CentralMissing, StatusCodes.Status503ServiceUnavailable));
        if (await JaafarStore.ReadyAsync(central, cancellationToken)) return new(owner.Caller, central, null);
        await central.DisposeAsync();
        return new(null, null, AiAssistantEndpoints.Message(AiAssistantEndpoints.NotReady, StatusCodes.Status503ServiceUnavailable));
    }
}
