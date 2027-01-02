using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Ai;

/// <summary>
/// «جعفر» لمدير النظام، ولمن يسمح له من الموظفين (JaafarAccess) على فرعه وبلا موافقة على الأوامر. الرسالة تُحفظ ويُرد فوراً برقم الجواب، والجواب يُحضَّر في الخلفية ثم يُحفظ في المحادثة.
/// </summary>
public static class JaafarEndpoints
{
    public const int MaxMessageLength = 4000;
    private const string NotOwner = "جعفر لمدير النظام فقط.";
    private const string StaffStopped = "جعفر متوقف الآن. راجع المدير.";
    private const string NoConversation = "المحادثة غير موجودة.";

    /// <summary>Retry: يعيد محاولة آخر رسالة بقيت بلا جواب، دون كتابتها مرة ثانية.</summary>
    public sealed record SendRequest(Guid? ConversationId, string? Text, bool Retry = false);
    public sealed record CapRequest(decimal CapUsd);

    public sealed record GrantRequest(bool Enabled, decimal LimitUsd, DateOnly? StartsOn, DateOnly? EndsOn, bool CanCommand, bool FullData = false);

    /// <summary>أوامر المال: بصمة الهاتف، أو كلمة المرور على جهاز بلا بصمة.</summary>
    public sealed record DecideRequest(AttendanceService.PunchPasskey? Passkey = null, string? Password = null);

    public static void MapJaafarEndpoints(this WebApplication app)
    {
        app.MapGet("/api/ai/jaafar/status", StatusAsync);
        app.MapPut("/api/ai/jaafar/cap", SaveCapAsync);
        app.MapGet("/api/ai/jaafar/plan", PlanAsync);
        app.MapGet("/api/ai/jaafar/mine", MineAsync);
        app.MapGet("/api/ai/jaafar/staff", StaffAsync);
        app.MapPut("/api/ai/jaafar/staff/{userId:guid}", SaveStaffAsync);
        app.MapGet("/api/ai/jaafar/conversations", ConversationsAsync);
        app.MapGet("/api/ai/jaafar/conversations/{id:guid}", ConversationAsync);
        app.MapDelete("/api/ai/jaafar/conversations/{id:guid}", DeleteConversationAsync);
        app.MapGet("/api/ai/jaafar/memories", MemoriesAsync);
        app.MapDelete("/api/ai/jaafar/memories/{id:long}", ForgetAsync);
        app.MapPost("/api/ai/jaafar/messages", SendAsync);
        app.MapGet("/api/ai/jaafar/commands", CommandLogAsync);
        app.MapPost("/api/ai/jaafar/commands/proof", ProofAsync);
        app.MapPost("/api/ai/jaafar/commands/{id:guid}/confirm", (Guid id, DecideRequest? body, HttpContext http, AuthService auth, CancellationToken token) => DecideAsync(id, body, false, http, auth, token));
        app.MapPost("/api/ai/jaafar/commands/{id:guid}/undo", (Guid id, DecideRequest? body, HttpContext http, AuthService auth, CancellationToken token) => DecideAsync(id, body, true, http, auth, token));
        app.MapPost("/api/ai/jaafar/commands/{id:guid}/cancel", CancelAsync);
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
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Error;
        var settings = await AiAssistantEndpoints.ReadSettingsAsync(opened.Central, configuration, opened.Caller.BusinessId, cancellationToken);
        var running = turns.Running(opened.Caller.UserId);
        var turn = running is null ? null : new { turnId = running.Id, conversationId = running.ConversationId };
        var configured = !string.IsNullOrWhiteSpace(settings.ApiKey);
        var spending = await JaafarStore.SpendingAsync(opened.Central, opened.Caller.BusinessId, cancellationToken);
        if (opened.Grant is { } grant)
        {
            // الموظف يرى رصيده هو، لا استهلاك المنشأة ولا مفتاحها.
            var spent = await JaafarAccess.SpentAsync(opened.Central, opened.Caller, cancellationToken);
            var blocked = JaafarAccess.Blocked(JaafarAccess.State(grant, spent, JaafarAccess.Today()), grant)
                ?? (!configured || spending.Level == "stopped" ? StaffStopped : null);
            return Results.Ok(new
            {
                staff = true, configured, keyHint = "", spending = new JaafarSpending(grant.LimitUsd, spent), running = turn,
                blocked, endsOn = grant.EndsOn, canCommand = grant.CanCommand, fullData = grant.FullData, waiting = 0,
                plan = SeesPlan(grant) && await JaafarPurchasePlan.ExistsAsync(opened.Central, opened.Caller.BusinessId, cancellationToken),
            });
        }

        return Results.Ok(new
        {
            staff = false, configured, keyHint = AiAssistantEndpoints.KeyHint(settings.ApiKey), spending, running = turn,
            blocked = (string?)null, endsOn = (DateOnly?)null, canCommand = true, fullData = true, waiting = await JaafarCommands.WaitingAsync(opened.Central, opened.Caller.BusinessId, cancellationToken),
            plan = await JaafarPurchasePlan.ExistsAsync(opened.Central, opened.Caller.BusinessId, cancellationToken),
        });
    }

    /// <summary>الخطة فيها النقد والتكلفة: للمدير، ولمن فُتحت له كل البيانات ما دامت مدته سارية (رصيد الأسئلة لا يلزمها).</summary>
    public static bool SeesPlan(JaafarGrant? grant) => grant is null || (grant.FullData && JaafarAccess.State(grant, 0m, JaafarAccess.Today()) == "active");

    private static async Task<IResult> PlanAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Error;
        if (!SeesPlan(opened.Grant)) return AiAssistantEndpoints.Message("خطة الشراء غير متاحة لك. راجع المدير.", StatusCodes.Status403Forbidden);
        try
        {
            return await JaafarPurchasePlan.ReadAsync(opened.Central, opened.Caller.BusinessId, cancellationToken) is { } plan
                ? Results.Ok(plan)
                : AiAssistantEndpoints.Message(JaafarPurchasePlan.None, StatusCodes.Status404NotFound);
        }
        catch (AiAssistantException error)
        {
            return AiAssistantEndpoints.Message(error.Message, StatusCodes.Status409Conflict);
        }
    }

    /// <summary>للشاشة الرئيسية: هل تظهر بطاقة جعفر، وكم طلباً ينتظر المدير. ليس لي = جواب عادي لا خطأ.</summary>
    private static async Task<IResult> MineAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Unauthorized ? opened.Error : Results.Ok(new { allowed = false, waiting = 0 });
        return Results.Ok(new { allowed = true, waiting = opened.Grant is null ? await JaafarCommands.WaitingAsync(opened.Central, opened.Caller.BusinessId, cancellationToken) : 0 });
    }

    // ---------- الموظفون المسموح لهم ----------

    private static async Task<IResult> StaffAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        return opened.Error ?? Results.Ok(new { today = JaafarAccess.Today(), staff = await JaafarAccess.ListAsync(opened.Central, opened.Caller.BusinessId, cancellationToken) });
    }

    private static async Task<IResult> SaveStaffAsync(Guid userId, GrantRequest request, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        var (central, caller) = (opened.Central, opened.Caller);
        var grant = new JaafarGrant(request.Enabled, request.LimitUsd, request.StartsOn ?? JaafarAccess.Today(), request.EndsOn, request.CanCommand, request.FullData);
        var cap = (await JaafarStore.SpendingAsync(central, caller.BusinessId, cancellationToken)).CapUsd;
        if (JaafarAccess.Check(grant, cap) is { } problem) return AiAssistantEndpoints.Message(problem, StatusCodes.Status400BadRequest);
        if (!await JaafarAccess.SaveAsync(central, caller, userId, grant, cancellationToken)) return AiAssistantEndpoints.Message("الموظف غير موجود أو موقوف.", StatusCodes.Status404NotFound);
        var staff = await JaafarAccess.ListAsync(central, caller.BusinessId, cancellationToken);
        var name = staff.FirstOrDefault(member => member.UserId == userId)?.Name;
        await AiAssistantEndpoints.LogAsync(central, caller, "StaffAccess", null,
            $"{name}: {(grant.Enabled ? "مفعّل" : "مطفي")}، {grant.LimitUsd:0.##} دولار بالشهر، من {grant.StartsOn:yyyy-MM-dd} {(grant.EndsOn is { } ends ? $"إلى {ends:yyyy-MM-dd}" : "بلا نهاية")}، {(grant.CanCommand ? "سؤال وأوامر" : "سؤال فقط")}{(grant.FullData ? "، كل البيانات" : "")}", null, null, null, cancellationToken);
        return Results.Ok(new { today = JaafarAccess.Today(), staff });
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
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        return opened.Error ?? Results.Ok(new { conversations = await JaafarStore.ConversationsAsync(opened.Central, opened.Caller, cancellationToken) });
    }

    private static async Task<IResult> ConversationAsync(Guid id, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Error;
        var messages = await JaafarStore.MessagesAsync(opened.Central, opened.Caller, id, cancellationToken);
        return messages is null ? AiAssistantEndpoints.Message(NoConversation, StatusCodes.Status404NotFound) : Results.Ok(new { messages, commands = await JaafarCommands.OfConversationAsync(opened.Central, opened.Caller, id, cancellationToken) });
    }

    private static async Task<IResult> DeleteConversationAsync(Guid id, HttpContext http, AuthService auth, JaafarTurns turns, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Error;
        if (turns.Running(opened.Caller.UserId)?.ConversationId == id) return AiAssistantEndpoints.Message("جعفر ما زال يجيب في هذه المحادثة. انتظر حتى ينتهي.", StatusCodes.Status409Conflict);
        await JaafarStore.DeleteConversationAsync(opened.Central, opened.Caller, id, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> MemoriesAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        return opened.Error ?? Results.Ok(new { memories = await JaafarStore.MemoriesAsync(opened.Central, opened.Caller, cancellationToken) });
    }

    private static async Task<IResult> ForgetAsync(long id, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Error;
        await JaafarStore.ForgetAsync(opened.Central, opened.Caller, id, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> TurnAsync(Guid id, HttpContext http, AuthService auth, JaafarTurns turns, CancellationToken cancellationToken)
    {
        // جوابه هو فقط (بمعرّفه)، فيصله حتى لو انتهى رصيده أو مدته أثناء تحضيره.
        var person = await PersonAsync(http, auth, cancellationToken);
        if (person.Error is not null) return person.Error;
        return turns.Find(id, person.Caller!.UserId) is not { } turn
            ? AiAssistantEndpoints.Message("انقطع الجواب. حاول مرة ثانية.", StatusCodes.Status404NotFound)
            : Results.Ok(new { done = turn.Outcome is not null, step = turn.Step, message = turn.Outcome?.Message, commands = turn.Outcome?.Commands ?? [], error = turn.Outcome?.Error });
    }

    private static async Task<IResult> SendAsync(SendRequest request, HttpContext http, AuthService auth, IConfiguration configuration, JaafarTurns turns, ILogger<JaafarTurns> logger, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Error;
        var (caller, central) = (opened.Caller, opened.Central);
        if (!request.Retry && CheckMessage(request.Text) is { } problem) return AiAssistantEndpoints.Message(problem, StatusCodes.Status400BadRequest);
        var settings = await AiAssistantEndpoints.ReadSettingsAsync(central, configuration, caller.BusinessId, cancellationToken);
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return AiAssistantEndpoints.Message(AiAssistantEndpoints.NoKey, StatusCodes.Status503ServiceUnavailable);
        var spending = await JaafarStore.SpendingAsync(central, caller.BusinessId, cancellationToken);
        if (spending.Level == "stopped") return AiAssistantEndpoints.Message(opened.Grant is null ? AiPricing.CapReached(spending.CapUsd) : StaffStopped, StatusCodes.Status409Conflict);
        var left = spending.CapUsd - spending.SpentUsd;
        JaafarStaff? staff = null;
        if (opened.Grant is { } grant)
        {
            var spent = await JaafarAccess.SpentAsync(central, caller, cancellationToken);
            if (JaafarAccess.Blocked(JaafarAccess.State(grant, spent, JaafarAccess.Today()), grant) is { } blocked) return AiAssistantEndpoints.Message(blocked, StatusCodes.Status409Conflict);
            left = Math.Min(left, grant.LimitUsd - spent);
            staff = new(opened.Person.BranchId, await JaafarAccess.BranchNameAsync(central, caller, opened.Person.BranchId, cancellationToken), grant.CanCommand, opened.Person.Permissions, opened.Person.Lead, grant.FullData);
        }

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
            var commands = await JaafarCommands.OfConversationAsync(central, caller, conversationId, cancellationToken);
            var memories = await JaafarStore.MemoriesAsync(central, caller, cancellationToken);
            var connectionString = await AiAssistantEndpoints.CentralConnectionStringAsync(http, cancellationToken) ?? throw new AiAssistantException(AiAssistantEndpoints.CentralMissing);
            var model = configuration["Ai:JaafarModel"] is { Length: > 0 } configured ? configured : AiPricing.JaafarModel;
            // لا شيء من الطلب نفسه يدخل الخلفية (خدماته تُغلق مع نهايته): النصوص والاتصال فقط.
            var work = new Work(caller, settings.ApiKey, model, conversation, commands, memories, left, connectionString, staff);
            _ = Task.Run(() => RunAsync(turn, work, logger), CancellationToken.None);
        }
        catch
        {
            turn.Outcome = new(null, "تعذر إرسال الرسالة. حاول مرة ثانية.");
            throw;
        }

        return Results.Ok(new { conversationId, turnId = turn.Id });
    }

    private sealed record Work(AiCaller Caller, string ApiKey, string Model, IReadOnlyList<JaafarMessage> Conversation, IReadOnlyList<JaafarCommand> Commands, IReadOnlyList<JaafarMemory> Memories, decimal BudgetLeft, string ConnectionString, JaafarStaff? Staff);

    private static async Task RunAsync(JaafarTurn turn, Work work, ILogger logger)
    {
        using var timeout = new CancellationTokenSource(JaafarTurns.MaxDuration);
        AiUsage? usage = null;
        var proposed = new List<Guid>();
        JaafarOutcome outcome;
        try
        {
            var answer = await JaafarService.AnswerAsync(
                AiAssistantService.Client(work.ApiKey), work.Model, work.Caller, turn.ConversationId, work.Conversation, work.Commands, work.Memories, work.BudgetLeft,
                token => AiAssistantEndpoints.OpenAsync(work.ConnectionString, token),
                step => turn.Step = step,
                total => usage = total,
                proposed.Add,
                timeout.Token,
                work.Staff);
            await using var central = await AiAssistantEndpoints.OpenAsync(work.ConnectionString, CancellationToken.None);
            var id = await JaafarStore.AddMessageAsync(central, turn.ConversationId, "jaafar", answer, CancellationToken.None);
            var commands = await JaafarCommands.AttachAsync(central, work.Caller, proposed, id, CancellationToken.None);
            outcome = new(new JaafarMessage(id, "jaafar", answer, DateTime.UtcNow), null, commands);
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

    // ---------- الأوامر ----------

    private static async Task<IResult> CommandLogAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        return opened.Error ?? Results.Ok(new { commands = opened.Grant is null ? await JaafarCommands.ManagerLogAsync(opened.Central, opened.Caller, cancellationToken) : await JaafarCommands.LogAsync(opened.Central, opened.Caller, cancellationToken) });
    }

    private static async Task<IResult> ProofAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var person = await PersonAsync(http, auth, cancellationToken);
        if (person.Error is not null) return person.Error;
        if (!person.IsManager) return AiAssistantEndpoints.Message(NotOwner, StatusCodes.Status403Forbidden);
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return actor is null ? Results.Unauthorized() : Results.Ok(await JaafarProof.OptionsAsync(http, actor, cancellationToken));
    }

    private static async Task<IResult> CancelAsync(Guid id, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken, manager: false);
        if (opened.Error is not null) return opened.Error;
        if (await FindAsync(opened, id, cancellationToken) is not { } stored) return AiAssistantEndpoints.Message("البطاقة غير موجودة.", StatusCodes.Status404NotFound);
        var refused = opened.Grant is null && stored.View.RequestedBy is not null;
        var cancelled = await JaafarCommands.MoveAsync(opened.Central, stored.Owner, id, "Pending", "Cancelled", cancellationToken, refused ? "رفضه المدير." : "أُلغيت.");
        return await DecidedAsync(opened, id, new(cancelled, cancelled ? refused ? "رُفض الطلب." : "أُلغيت." : "قُرِّر في هذه البطاقة من قبل."), cancellationToken);
    }

    private static async Task<IResult> DecideAsync(Guid id, DecideRequest? body, bool undo, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        await using var opened = await OpenAsync(http, auth, cancellationToken);
        if (opened.Error is not null) return opened.Error;
        if (await FindAsync(opened, id, cancellationToken) is not { } stored) return AiAssistantEndpoints.Message("البطاقة غير موجودة.", StatusCodes.Status404NotFound);
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        var catalog = await auth.GetCatalogCallerAsync(http, cancellationToken);
        if (actor is null || catalog is null) return Results.Unauthorized();
        if (stored.View.NeedsProof)
        {
            if (await JaafarProof.CheckAsync(http, opened.Central, actor, body?.Passkey, body?.Password, cancellationToken) is { } problem) return AiAssistantEndpoints.Message(problem, StatusCodes.Status403Forbidden);
        }

        var hand = new JaafarHand(http.RequestServices, actor, catalog);
        var decision = undo
            ? await JaafarExecutor.UndoAsync(hand, opened.Central, opened.Caller, stored, cancellationToken)
            : await JaafarExecutor.ConfirmAsync(hand, opened.Central, opened.Caller, stored, cancellationToken);
        return await DecidedAsync(opened, id, decision, CancellationToken.None);
    }

    private static Task<JaafarStoredCommand?> FindAsync(Opened opened, Guid id, CancellationToken cancellationToken) => opened.Grant is null
        ? JaafarCommands.FindForManagerAsync(opened.Central, opened.Caller, id, cancellationToken)
        : JaafarCommands.FindAsync(opened.Central, opened.Caller, id, cancellationToken);

    /// <summary>البطاقة كما صارت، ومعها ما حصل: تُعرض حتى حين لا يُنفَّذ الأمر.</summary>
    private static async Task<IResult> DecidedAsync(Opened opened, Guid id, JaafarDecision decision, CancellationToken cancellationToken) =>
        await FindAsync(opened, id, cancellationToken) is { } stored
            ? Results.Ok(new { ok = decision.Ok, message = decision.Message, changed = decision.Changed, command = stored.View })
            : AiAssistantEndpoints.Message("البطاقة غير موجودة.", StatusCodes.Status404NotFound);

    // ---------- مشترك ----------

    /// <summary>صاحب الجلسة وفرع جهازه. IsManager: مدير النظام.</summary>
    private sealed record Person(AiCaller? Caller, Guid BranchId, IReadOnlyCollection<string> Permissions, bool? Lead, bool IsManager, IResult? Error);

    /// <summary>Grant: الموظف المسموح له، و null لمدير النظام.</summary>
    private sealed class Opened(Person person, SqlConnection? central, JaafarGrant? grant, IResult? error) : IAsyncDisposable
    {
        public IResult? Error { get; } = error;
        public bool Unauthorized => person.Error is not null;
        public Person Person => person;
        public AiCaller Caller => person.Caller!;
        public SqlConnection Central => central!;
        public JaafarGrant? Grant => grant;
        public ValueTask DisposeAsync() => central?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private static async Task<Person> PersonAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        var context = current is null || current.MustChangePassword ? null : await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null
            ? new(null, default, [], null, false, Results.Unauthorized())
            : new(new(context.UserId, context.DisplayName, context.BusinessId), context.BranchId, current!.Permissions,
                SalesTargetEndpoints.LeadKind(current.Permissions, current.Roles.Select(role => (role.RoleCode, role.RoleName))), AiAssistantEndpoints.CanSetKey(current), null);
    }

    /// <summary>manager: لمدير النظام وحده. وإلا فللموظف الذي فُتح له أيضاً: يقرأ محادثاته حتى لو انتهى رصيده أو مدته، والسؤال يُفحص عند الإرسال.</summary>
    private static async Task<Opened> OpenAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken, bool manager = true)
    {
        var person = await PersonAsync(http, auth, cancellationToken);
        if (person.Error is not null) return new(person, null, null, person.Error);
        if (manager && !person.IsManager) return new(person, null, null, AiAssistantEndpoints.Message(NotOwner, StatusCodes.Status403Forbidden));
        var central = await AiAssistantEndpoints.OpenCentralAsync(http, cancellationToken);
        if (central is null) return new(person, null, null, AiAssistantEndpoints.Message(AiAssistantEndpoints.CentralMissing, StatusCodes.Status503ServiceUnavailable));
        IResult? error = null;
        JaafarGrant? grant = null;
        if (!await JaafarStore.ReadyAsync(central, cancellationToken)) error = AiAssistantEndpoints.Message(AiAssistantEndpoints.NotReady, StatusCodes.Status503ServiceUnavailable);
        else if (!person.IsManager)
        {
            grant = await JaafarAccess.ReadAsync(central, person.Caller!, cancellationToken);
            if (grant is not { Enabled: true }) error = AiAssistantEndpoints.Message(JaafarAccess.Blocked("off", null)!, StatusCodes.Status403Forbidden);
        }

        if (error is null) return new(person, central, grant, null);
        await central.DisposeAsync();
        return new(person, null, null, error);
    }
}
