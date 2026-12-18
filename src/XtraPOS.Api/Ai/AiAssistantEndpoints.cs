using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Ai;

/// <summary>
/// «الذكاء الاصطناعي»: بطاقة في الرئيسية للمدير فقط (الحاسوب والموبايل). كل الطلبات تمر بالخادم (مفتاح Claude لا يصل المتصفح)،
/// والقراءة والتعديل على قاعدة المركز. كل عملية تُسجل في AiActivityLog باسم المستخدم.
/// </summary>
public static class AiAssistantEndpoints
{
    public const string CentralMissing = "المساعد الذكي يحتاج الاتصال بالمركز. تحقق من الإنترنت وحاول مرة أخرى.";
    public const string NotReady = "المساعد الذكي غير جاهز في المركز بعد. حدّث التطبيق ثم حاول مرة أخرى.";
    public const string NoKey = "لم يُضبط مفتاح الذكاء الاصطناعي بعد. يضبطه مدير النظام من «إعداد المفتاح».";
    public const int MaxQuestionLength = 1000;

    public sealed record QuestionRequest(string? Question);
    public sealed record AskRequest(string? Question, string? Mode);
    public sealed record KeyRequest(string? ApiKey);

    public static void MapAiAssistantEndpoints(this WebApplication app)
    {
        app.MapGet("/api/ai/status", StatusAsync);
        app.MapPut("/api/ai/settings", SaveKeyAsync);
        app.MapPost("/api/ai/estimate", Estimate);
        app.MapPost("/api/ai/analyze", AnalyzeAsync);
        app.MapPost("/api/ai/ask", AskAsync);
        app.MapPost("/api/ai/actions/{id:guid}/confirm", ConfirmAsync);
        app.MapPost("/api/ai/actions/{id:guid}/cancel", CancelAsync);
    }

    /// <summary>المدير فقط: مدير النظام أو دور «مدير».</summary>
    public static bool IsManager(CurrentUserResponse user) =>
        user.Permissions.Contains(PermissionCodes.SystemAdminister)
        || user.Roles.Any(role => role.RoleCode is "Admin" or "Manager" || role.RoleName is "مدير" or "مدير النظام");

    public static bool CanSetKey(CurrentUserResponse user) =>
        user.Permissions.Contains(PermissionCodes.SystemAdminister) || user.Roles.Any(role => role.RoleCode is "Admin");

    public static string KeyHint(string? key) =>
        string.IsNullOrWhiteSpace(key) ? "" : "…" + key.Trim()[^Math.Min(4, key.Trim().Length)..];

    public static string? CheckQuestion(string? question)
    {
        var text = (question ?? "").Trim();
        if (text.Length == 0) return "اكتب السؤال أولاً.";
        if (text.Length > MaxQuestionLength) return $"السؤال طويل. الحد {MaxQuestionLength} حرف.";
        return null;
    }

    private static async Task<IResult> StatusAsync(HttpContext http, AuthService auth, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        await using var central = await OpenCentralAsync(http, cancellationToken);
        if (central is null) return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        var settings = await ReadSettingsAsync(central, configuration, caller.Caller!.BusinessId, cancellationToken);
        return Results.Ok(new
        {
            ready = settings.Ready,
            configured = !string.IsNullOrWhiteSpace(settings.ApiKey),
            keyHint = KeyHint(settings.ApiKey),
            model = settings.Model,
            canSetKey = CanSetKey(caller.User!),
        });
    }

    private static async Task<IResult> SaveKeyAsync(KeyRequest request, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        if (!CanSetKey(caller.User!)) return Message("ضبط المفتاح لمدير النظام فقط.", StatusCodes.Status403Forbidden);
        var key = (request.ApiKey ?? "").Trim();
        if (key.Length is < 20 or > 400 || key.Any(char.IsWhiteSpace)) return Message("المفتاح غير صحيح. انسخه كاملاً من حساب Claude.", StatusCodes.Status400BadRequest);
        await using var central = await OpenCentralAsync(http, cancellationToken);
        if (central is null) return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        if (!await TablesReadyAsync(central, cancellationToken)) return Message(NotReady, StatusCodes.Status503ServiceUnavailable);
        await using (var save = new SqlCommand(
            """
            MERGE dbo.AiSettings AS target
            USING (SELECT @business AS BusinessID) AS source ON target.BusinessID = source.BusinessID
            WHEN MATCHED THEN UPDATE SET ApiKey = @key, UpdatedAt = SYSUTCDATETIME(), UpdatedByUserID = @user
            WHEN NOT MATCHED THEN INSERT (BusinessID, ApiKey, UpdatedByUserID) VALUES (@business, @key, @user);
            """,
            central))
        {
            save.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.Caller!.BusinessId;
            save.Parameters.Add("@key", SqlDbType.NVarChar, 400).Value = key;
            save.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.Caller.UserId;
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        await LogAsync(central, caller.Caller, "SetKey", null, "ضبط مفتاح الذكاء الاصطناعي " + KeyHint(key), null, null, null, cancellationToken);
        return Results.Ok(new { message = "حُفظ المفتاح.", keyHint = KeyHint(key) });
    }

    /// <summary>تقدير سريع بلا ذكاء اصطناعي، قبل «أجب عن سؤالي بدون تعديل» إذا لم يُحلَّل السؤال.</summary>
    private static async Task<IResult> Estimate(QuestionRequest request, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        var problem = CheckQuestion(request.Question);
        if (problem is not null) return Message(problem, StatusCodes.Status400BadRequest);
        return Results.Ok(new { estimate = AiCostEstimator.Quick(request.Question) });
    }

    private static async Task<IResult> AnalyzeAsync(QuestionRequest request, HttpContext http, AuthService auth, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var prepared = await PrepareAsync(request.Question, http, auth, configuration, cancellationToken);
        if (prepared.Error is not null) return prepared.Error;
        await using var central = prepared.Central!;
        try
        {
            var analysis = await AiAssistantService.AnalyzeAsync(AiAssistantService.Client(prepared.Key!), prepared.Model!, prepared.Caller!, prepared.Question!, cancellationToken);
            await LogAsync(central, prepared.Caller!, "Analyze", prepared.Question, analysis.ProfessionalQuestion, null, null, analysis.Usage, cancellationToken);
            return Results.Ok(analysis);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Message(AiAssistantService.Explain(error), StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> AskAsync(AskRequest request, HttpContext http, AuthService auth, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var prepared = await PrepareAsync(request.Question, http, auth, configuration, cancellationToken);
        if (prepared.Error is not null) return prepared.Error;
        await using var central = prepared.Central!;
        var kind = request.Mode == "professional" ? "AskProfessional" : "AskOriginal";
        try
        {
            var answer = await AiAssistantService.AnswerAsync(
                AiAssistantService.Client(prepared.Key!),
                prepared.Model!,
                prepared.Caller!,
                prepared.Question!,
                async token => await OpenCentralAsync(http, token) ?? throw new AiAssistantException(CentralMissing),
                cancellationToken);
            await LogAsync(central, prepared.Caller!, kind, prepared.Question, answer.Answer, null, null, answer.Usage, cancellationToken);
            foreach (var write in answer.PendingWrites)
            {
                await LogAsync(central, prepared.Caller!, "ProposeWrite", prepared.Question, write.Description, write.Sql, write.AffectedRows, null, cancellationToken);
            }

            return Results.Ok(answer);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Message(AiAssistantService.Explain(error), StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> ConfirmAsync(Guid id, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        var pending = AiAssistantService.Take(id, caller.Caller!);
        if (pending is null) return Message("انتهت صلاحية هذا الاقتراح أو نُفذ من قبل. اسأل مرة أخرى.", StatusCodes.Status404NotFound);
        await using var central = await OpenCentralAsync(http, cancellationToken);
        if (central is null) return Message(CentralMissing, StatusCodes.Status503ServiceUnavailable);
        try
        {
            var rows = await AiAssistantService.ApplyAsync(central, pending, cancellationToken);
            await LogAsync(central, caller.Caller!, "ConfirmWrite", null, pending.Description, pending.Sql, rows, null, cancellationToken);
            return Results.Ok(new { message = $"تم التعديل: {pending.Description} ({rows} صف).", affectedRows = rows });
        }
        catch (AiAssistantException error)
        {
            await LogAsync(central, caller.Caller!, "FailedWrite", null, error.Message, pending.Sql, null, null, cancellationToken);
            return Message(error.Message, StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> CancelAsync(Guid id, HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return caller.Error;
        var pending = AiAssistantService.Take(id, caller.Caller!);
        if (pending is not null)
        {
            await using var central = await OpenCentralAsync(http, cancellationToken);
            if (central is not null) await LogAsync(central, caller.Caller!, "CancelWrite", null, pending.Description, pending.Sql, null, null, cancellationToken);
        }

        return Results.Ok(new { message = "أُلغي التعديل." });
    }

    // ---------- مشترك ----------

    private sealed record Prepared(AiCaller? Caller, string? Question, string? Key, string? Model, SqlConnection? Central, IResult? Error);

    private static async Task<Prepared> PrepareAsync(string? question, HttpContext http, AuthService auth, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, cancellationToken);
        if (caller.Error is not null) return new(null, null, null, null, null, caller.Error);
        var problem = CheckQuestion(question);
        if (problem is not null) return new(null, null, null, null, null, Message(problem, StatusCodes.Status400BadRequest));
        var central = await OpenCentralAsync(http, cancellationToken);
        if (central is null) return new(null, null, null, null, null, Message(CentralMissing, StatusCodes.Status503ServiceUnavailable));
        var settings = await ReadSettingsAsync(central, configuration, caller.Caller!.BusinessId, cancellationToken);
        if (!settings.Ready || string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            await central.DisposeAsync();
            return new(null, null, null, null, null, Message(settings.Ready ? NoKey : NotReady, StatusCodes.Status503ServiceUnavailable));
        }

        return new(caller.Caller, question!.Trim(), settings.ApiKey, settings.Model, central, null);
    }

    private sealed record Settings(bool Ready, string? ApiKey, string Model);

    /// <summary>المفتاح من قاعدة المركز (يضبطه مدير النظام مرة واحدة)، أو من إعداد الخادم Ai:ApiKey إن لم يُضبط.</summary>
    private static async Task<Settings> ReadSettingsAsync(SqlConnection central, IConfiguration configuration, Guid businessId, CancellationToken cancellationToken)
    {
        var fallbackKey = configuration["Ai:ApiKey"];
        var model = configuration["Ai:Model"] is { Length: > 0 } configured ? configured : AiCostEstimator.DefaultModel;
        if (!await TablesReadyAsync(central, cancellationToken)) return new(false, null, model);
        await using var command = new SqlCommand("SELECT ApiKey, Model FROM dbo.AiSettings WHERE BusinessID = @business;", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new(true, fallbackKey, model);
        var key = reader.IsDBNull(0) ? fallbackKey : reader.GetString(0);
        if (!reader.IsDBNull(1) && reader.GetString(1).Trim().Length > 0) model = reader.GetString(1).Trim();
        return new(true, key, model);
    }

    private static async Task<bool> TablesReadyAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.AiSettings', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.AiActivityLog', N'U') IS NOT NULL THEN 1 ELSE 0 END;", central);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task LogAsync(SqlConnection central, AiCaller caller, string kind, string? question, string? detail, string? sql, int? rows, AiUsage? usage, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand(
                """
                INSERT INTO dbo.AiActivityLog (BusinessID, UserID, UserName, Kind, Question, Detail, SqlText, AffectedRows, InputTokens, OutputTokens, CostUsd)
                VALUES (@business, @user, @name, @kind, @question, @detail, @sql, @rows, @in, @out, @cost);
                """,
                central);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.BusinessId;
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.UserId;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = caller.UserName.Length > 150 ? caller.UserName[..150] : caller.UserName;
            command.Parameters.Add("@kind", SqlDbType.NVarChar, 30).Value = kind;
            command.Parameters.Add("@question", SqlDbType.NVarChar, -1).Value = (object?)question ?? DBNull.Value;
            command.Parameters.Add("@detail", SqlDbType.NVarChar, -1).Value = (object?)detail ?? DBNull.Value;
            command.Parameters.Add("@sql", SqlDbType.NVarChar, -1).Value = (object?)sql ?? DBNull.Value;
            command.Parameters.Add("@rows", SqlDbType.Int).Value = (object?)rows ?? DBNull.Value;
            command.Parameters.Add("@in", SqlDbType.Int).Value = (int)Math.Min(int.MaxValue, usage?.InputTokens ?? 0);
            command.Parameters.Add("@out", SqlDbType.Int).Value = (int)Math.Min(int.MaxValue, usage?.OutputTokens ?? 0);
            var cost = command.Parameters.Add("@cost", SqlDbType.Decimal);
            cost.Precision = 19;
            cost.Scale = 6;
            cost.Value = usage?.CostUsd ?? 0m;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException)
        {
            // السجل لا يوقف الإجابة.
        }
    }

    private static async Task<SqlConnection?> OpenCentralAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        try
        {
            var identity = http.RequestServices.GetService<CentralHostIdentity>();
            var settings = identity is not null
                ? await identity.ReadSettingsAsync(cancellationToken)
                : await http.RequestServices.GetRequiredService<SyncEndpointStore>().ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
            if (settings is null) return null;
            var connection = new SqlConnection(settings.BuildConnectionString(settings.DatabaseName));
            try
            {
                await connection.OpenAsync(cancellationToken);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<(AiCaller? Caller, CurrentUserResponse? User, IResult? Error)> CallerAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (null, null, Results.Unauthorized());
        if (!IsManager(current)) return (null, null, Message("المساعد الذكي للمدير فقط.", StatusCodes.Status403Forbidden));
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (null, null, Results.Unauthorized()) : (new AiCaller(context.UserId, context.DisplayName, context.BusinessId), current, null);
    }

    private static IResult Message(string message, int status) => Results.Json(new { message }, statusCode: status);
}
