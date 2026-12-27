using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Ai;

/// <summary>
/// أمر كما تعرضه الشاشة. Status كما في الجدول، ويُحسب عند القراءة: Expired (مضى يوم بلا قرار)، و Unknown (انقطع الخادم أثناء التنفيذ).
/// RequestedBy: الموظف الذي طلبه؛ يوافق عليه مدير النظام وحده. null = أمر المدير نفسه.
/// </summary>
public sealed record JaafarCommand(
    Guid Id, Guid ConversationId, long? MessageId, string Kind, string Title, IReadOnlyList<JaafarRow> Rows, string? Note,
    bool NeedsProof, string Status, bool CanUndo, string? Result, DateTime CreatedAt, DateTime? DecidedAt, string? RequestedBy = null);

/// <summary>ما يلزم للتراجع: القيمة القديمة والجديدة، وللسعر الخاص والسقف باقي ما كان.</summary>
public sealed record JaafarUndo(decimal? Old = null, decimal? New = null, decimal? OldMinQuantity = null, decimal? OldBundle = null, bool OldActive = false,
    DateTime? OldFrom = null, DateTime? OldTo = null, string? OldNotes = null, bool OldEnabled = false, int OldTerms = 0, string? OldStatus = null);

/// <summary>Owner: صاحب المحادثة، وباسمه تُنقل حالة البطاقة حتى لو وافق عليها غيره.</summary>
public sealed record JaafarStoredCommand(JaafarCommand View, JaafarOrder Order, string Before, JaafarUndo? Undo, AiCaller Owner);

/// <summary>بطاقات أوامر «جعفر» وسجلها (الترحيل 105). كل انتقال بين الحالات بشرط الحالة السابقة، فلا يُنفَّذ أمر مرتين.</summary>
public static class JaafarCommands
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private sealed record Card(IReadOnlyList<JaafarRow> Rows, string? Note);

    private const string StatusNow =
        """
        CASE WHEN Status = N'Pending' AND CreatedAt < DATEADD(HOUR, -24, SYSUTCDATETIME()) THEN N'Expired'
             WHEN Status IN (N'Running', N'Undoing') AND DecidedAt < DATEADD(MINUTE, -5, SYSUTCDATETIME()) THEN N'Unknown' ELSE Status END
        """;

    private const string Columns = "CommandID, ConversationID, MessageID, Kind, Title, CardData, NeedsProof, " + StatusNow + ", UndoData, ResultText, CreatedAt, DecidedAt, OrderData, BeforeState, RequestedBy, UserID";

    public static async Task<Guid> ProposeAsync(SqlConnection central, AiCaller caller, Guid conversationId, JaafarPlan plan, CancellationToken cancellationToken, bool staffRequest = false)
    {
        var id = Guid.NewGuid();
        await using var command = new SqlCommand(
            """
            UPDATE dbo.AiCommands SET Status = N'Cancelled', ResultText = N'حلّت محلها بطاقة أحدث.', DecidedAt = SYSUTCDATETIME()
            WHERE ConversationID = @conversation AND UserID = @user AND Status = N'Pending' AND TargetKey = @target;
            INSERT INTO dbo.AiCommands (CommandID, BusinessID, UserID, ConversationID, Kind, TargetKey, Title, OrderData, CardData, BeforeState, NeedsProof, RequestedBy)
            VALUES (@id, @business, @user, @conversation, @kind, @target, @title, @order, @card, @before, @proof, @requested);
            """,
            central);
        Owner(command, caller, id);
        command.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = conversationId;
        command.Parameters.Add("@kind", SqlDbType.NVarChar, 20).Value = plan.Order.Kind;
        command.Parameters.Add("@target", SqlDbType.NVarChar, 400).Value = Cut(plan.Order.Target, 400);
        AddPlan(command, plan);
        command.Parameters.Add("@proof", SqlDbType.Bit).Value = JaafarKinds.NeedsProof(plan.Order.Kind);
        command.Parameters.Add("@requested", SqlDbType.NVarChar, 150).Value = staffRequest ? Cut(caller.UserName, 150) : DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    /// <summary>بعد حفظ الجواب: تظهر بطاقاته تحته. أمر بلا رسالة (انقطع الجواب) لا يظهر ولا يُنفَّذ.</summary>
    public static async Task<List<JaafarCommand>> AttachAsync(SqlConnection central, AiCaller caller, IReadOnlyCollection<Guid> ids, long messageId, CancellationToken cancellationToken)
    {
        foreach (var id in ids)
        {
            await using var command = new SqlCommand("UPDATE dbo.AiCommands SET MessageID = @message WHERE CommandID = @id AND UserID = @user AND BusinessID = @business;", central);
            Owner(command, caller, id);
            command.Parameters.Add("@message", SqlDbType.BigInt).Value = messageId;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return ids.Count == 0 ? [] : (await ReadAsync(central, caller, "MessageID = @value", messageId, 50, cancellationToken)).Select(item => item.View).ToList();
    }

    public static async Task<List<JaafarCommand>> OfConversationAsync(SqlConnection central, AiCaller caller, Guid conversationId, CancellationToken cancellationToken) =>
        (await ReadAsync(central, caller, "ConversationID = @value AND MessageID IS NOT NULL", conversationId, 500, cancellationToken)).Select(item => item.View).ToList();

    /// <summary>السجل: الأحدث أولاً.</summary>
    public static async Task<List<JaafarCommand>> LogAsync(SqlConnection central, AiCaller caller, CancellationToken cancellationToken) =>
        (await ReadAsync(central, caller, "MessageID IS NOT NULL", null, 100, cancellationToken)).Select(item => item.View).ToList();

    /// <summary>سجل مدير النظام: أوامره وطلبات الموظفين، وما ينتظر موافقته أولاً.</summary>
    public static async Task<List<JaafarCommand>> ManagerLogAsync(SqlConnection central, AiCaller manager, CancellationToken cancellationToken) =>
        (await ReadAsync(central, manager, "MessageID IS NOT NULL", null, 100, cancellationToken, staffToo: true)).Select(item => item.View).ToList();

    /// <summary>بطاقة لمدير النظام: من محادثته، أو طلب موظف.</summary>
    public static async Task<JaafarStoredCommand?> FindForManagerAsync(SqlConnection central, AiCaller manager, Guid id, CancellationToken cancellationToken) =>
        (await ReadAsync(central, manager, "CommandID = @value AND MessageID IS NOT NULL", id, 1, cancellationToken, staffToo: true)).FirstOrDefault();

    /// <summary>طلبات الموظفين التي تنتظر المدير.</summary>
    public static async Task<int> WaitingAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM dbo.AiCommands WHERE BusinessID = @business AND RequestedBy IS NOT NULL AND MessageID IS NOT NULL AND {StatusNow} = N'Pending';", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public static async Task<JaafarStoredCommand?> FindAsync(SqlConnection central, AiCaller caller, Guid id, CancellationToken cancellationToken) =>
        (await ReadAsync(central, caller, "CommandID = @value AND MessageID IS NOT NULL", id, 1, cancellationToken)).FirstOrDefault();

    /// <summary>ينقل الحالة إن كانت كما نظن؛ false إذا سبقه طلب آخر.</summary>
    public static async Task<bool> MoveAsync(SqlConnection central, AiCaller caller, Guid id, string from, string to, CancellationToken cancellationToken, string? result = null, JaafarUndo? undo = null)
    {
        await using var command = new SqlCommand(
            """
            UPDATE dbo.AiCommands
            SET Status = @to, ResultText = COALESCE(@result, ResultText), UndoData = COALESCE(@undo, UndoData),
                DecidedAt = CASE WHEN @to = N'Undoing' THEN SYSUTCDATETIME() ELSE COALESCE(DecidedAt, SYSUTCDATETIME()) END, UndoneAt = CASE WHEN @to = N'Undone' THEN SYSUTCDATETIME() ELSE UndoneAt END
            WHERE CommandID = @id AND UserID = @user AND BusinessID = @business AND Status = @from
              AND (Status <> N'Pending' OR @to = N'Cancelled' OR CreatedAt >= DATEADD(HOUR, -24, SYSUTCDATETIME()));
            """,
            central);
        Owner(command, caller, id);
        command.Parameters.Add("@from", SqlDbType.NVarChar, 20).Value = from;
        command.Parameters.Add("@to", SqlDbType.NVarChar, 20).Value = to;
        command.Parameters.Add("@result", SqlDbType.NVarChar, 500).Value = result is null ? DBNull.Value : Cut(result, 500);
        command.Parameters.Add("@undo", SqlDbType.NVarChar, -1).Value = undo is null ? DBNull.Value : JsonSerializer.Serialize(undo, Json);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>تغيّرت القيم بين الاقتراح والموافقة: البطاقة تعود بالأرقام الجديدة وتنتظر موافقة ثانية.</summary>
    public static async Task ReviseAsync(SqlConnection central, AiCaller caller, Guid id, JaafarPlan plan, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            UPDATE dbo.AiCommands SET Status = N'Pending', DecidedAt = NULL, Title = @title, OrderData = @order, CardData = @card, BeforeState = @before
            WHERE CommandID = @id AND UserID = @user AND BusinessID = @business AND Status = N'Running';
            """,
            central);
        Owner(command, caller, id);
        AddPlan(command, plan);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>ما يُضاف لجواب جعفر حين تُعاد المحادثة إلى النموذج، فيعرف ما صار بكل بطاقة.</summary>
    public static string HistoryNote(IEnumerable<JaafarCommand> commands) =>
        string.Concat(commands.Select(command => $"\n[بطاقة: {command.Title}. الحالة: {StatusText(command.Status)}]"));

    public static string StatusText(string status) => status switch
    {
        "Pending" => "تنتظر موافقة المدير",
        "Done" => "نُفّذت",
        "Failed" => "لم تُنفَّذ",
        "Cancelled" => "أُلغيت",
        "Expired" => "انتهت دون موافقة",
        "Unknown" => "انقطع تنفيذها ولا تُعرف نتيجتها",
        "Undone" => "نُفّذت ثم تراجع عنها",
        _ => "قيد التنفيذ",
    };

    private static async Task<List<JaafarStoredCommand>> ReadAsync(SqlConnection central, AiCaller caller, string where, object? value, int top, CancellationToken cancellationToken, bool staffToo = false)
    {
        var (whose, first) = staffToo ? ("(UserID = @user OR RequestedBy IS NOT NULL)", $"CASE WHEN RequestedBy IS NOT NULL AND {StatusNow} = N'Pending' THEN 0 ELSE 1 END, ") : ("UserID = @user", "");
        await using var command = new SqlCommand($"SELECT TOP ({top}) {Columns} FROM dbo.AiCommands WHERE {whose} AND BusinessID = @business AND {where} ORDER BY {first}CreatedAt DESC, CommandID;", central);
        Owner(command, caller, null);
        if (value is not null) command.Parameters.AddWithValue("@value", value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<JaafarStoredCommand>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var card = JsonSerializer.Deserialize<Card>(reader.GetString(5), Json)!;
            var status = reader.GetString(7);
            var undo = reader.IsDBNull(8) ? null : JsonSerializer.Deserialize<JaafarUndo>(reader.GetString(8), Json);
            var requested = reader.IsDBNull(14) ? null : reader.GetString(14);
            list.Add(new(
                new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetString(3), reader.GetString(4), card.Rows, card.Note,
                    reader.GetBoolean(6), status, status == "Done" && undo is not null, reader.IsDBNull(9) ? null : reader.GetString(9),
                    DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc), reader.IsDBNull(11) ? null : DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc), requested),
                JsonSerializer.Deserialize<JaafarOrder>(reader.GetString(12), Json)!, reader.GetString(13), undo,
                new(reader.GetGuid(15), requested ?? caller.UserName, caller.BusinessId)));
        }

        return list;
    }

    private static void AddPlan(SqlCommand command, JaafarPlan plan)
    {
        command.Parameters.Add("@title", SqlDbType.NVarChar, 300).Value = Cut(plan.Title, 300);
        command.Parameters.Add("@order", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(plan.Order, Json);
        command.Parameters.Add("@card", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(new Card(plan.Rows, plan.Note), Json);
        command.Parameters.Add("@before", SqlDbType.NVarChar, 400).Value = plan.Before;
    }

    private static void Owner(SqlCommand command, AiCaller caller, Guid? id)
    {
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.UserId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.BusinessId;
        if (id is { } value) command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = value;
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;
}
