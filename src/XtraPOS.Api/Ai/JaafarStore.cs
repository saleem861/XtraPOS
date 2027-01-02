using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Ai;

public sealed record JaafarConversation(Guid Id, string Title, DateTime UpdatedAt);

/// <summary>Author: user أو jaafar.</summary>
public sealed record JaafarMessage(long Id, string Author, string Body, DateTime CreatedAt);

public sealed record JaafarMemory(long Id, string Body, DateTime CreatedAt);

public sealed record JaafarSpending(decimal CapUsd, decimal SpentUsd)
{
    public string Level => AiPricing.Level(SpentUsd, CapUsd);
}

/// <summary>محادثات «جعفر» وذاكرته وسقفه على المركز (الترحيل 103). كل قراءة وكتابة بصاحبها ومنشأته: لا يرى مدير محادثة غيره.</summary>
public static class JaafarStore
{
    public const int MaxMemories = 60;
    public const int MaxMemoryLength = 300;
    public const int MaxTitleLength = 60;

    public static async Task<bool> ReadyAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN OBJECT_ID(N'dbo.AiMessages', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.AiMemories', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.AiCommands', N'RequestedBy') IS NOT NULL AND COL_LENGTH(N'dbo.AiStaffAccess', N'FullData') IS NOT NULL AND OBJECT_ID(N'dbo.PurchasePlans', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.AiBriefings', N'U') IS NOT NULL
                         AND COL_LENGTH(N'dbo.AiSettings', N'MonthlyCapUsd') IS NOT NULL THEN 1 ELSE 0 END;
            """,
            central);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    // ---------- السقف ----------

    public static async Task<JaafarSpending> SpendingAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT ISNULL((SELECT MonthlyCapUsd FROM dbo.AiSettings WHERE BusinessID = @business), @default),
                   ISNULL((SELECT SUM(CostUsd) FROM dbo.AiActivityLog WHERE CreatedAt >= @from AND BusinessID = @business), 0);
            """,
            central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@default", SqlDbType.Money).Value = AiPricing.DefaultMonthlyCapUsd;
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = AiPricing.MonthStartUtc(DateTime.UtcNow, Endpoints.SalesInquiryEndpoints.BusinessZone());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new(reader.GetDecimal(0), reader.GetDecimal(1));
    }

    public static async Task SaveCapAsync(SqlConnection central, AiCaller caller, decimal cap, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            MERGE dbo.AiSettings WITH (HOLDLOCK) AS target
            USING (SELECT @business AS BusinessID) AS source ON target.BusinessID = source.BusinessID
            WHEN MATCHED THEN UPDATE SET MonthlyCapUsd = @cap, UpdatedAt = SYSUTCDATETIME(), UpdatedByUserID = @user
            WHEN NOT MATCHED THEN INSERT (BusinessID, MonthlyCapUsd, UpdatedByUserID) VALUES (@business, @cap, @user);
            """,
            central);
        Owner(command, caller);
        command.Parameters.Add("@cap", SqlDbType.Money).Value = cap;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---------- المحادثات ----------

    public static async Task<List<JaafarConversation>> ConversationsAsync(SqlConnection central, AiCaller caller, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT TOP (50) ConversationID, Title, UpdatedAt FROM dbo.AiConversations WHERE UserID = @user AND BusinessID = @business ORDER BY UpdatedAt DESC;",
            central);
        Owner(command, caller);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<JaafarConversation>();
        while (await reader.ReadAsync(cancellationToken)) list.Add(new(reader.GetGuid(0), reader.GetString(1), Utc(reader.GetDateTime(2))));
        return list;
    }

    /// <summary>رسائل المحادثة من الأقدم، أو null إذا لم تكن لهذا المدير.</summary>
    public static async Task<List<JaafarMessage>?> MessagesAsync(SqlConnection central, AiCaller caller, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT COUNT(*) FROM dbo.AiConversations WHERE ConversationID = @id AND UserID = @user AND BusinessID = @business;
            SELECT m.MessageID, m.Author, m.Body, m.CreatedAt
            FROM dbo.AiMessages m JOIN dbo.AiConversations c ON c.ConversationID = m.ConversationID
            WHERE c.ConversationID = @id AND c.UserID = @user AND c.BusinessID = @business
            ORDER BY m.MessageID;
            """,
            central);
        Owner(command, caller);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = conversationId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.GetInt32(0) == 0) return null;
        await reader.NextResultAsync(cancellationToken);
        var list = new List<JaafarMessage>();
        while (await reader.ReadAsync(cancellationToken)) list.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), Utc(reader.GetDateTime(3))));
        return list;
    }

    public static async Task<Guid> CreateConversationAsync(SqlConnection central, AiCaller caller, string firstMessage, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await using var command = new SqlCommand(
            "INSERT INTO dbo.AiConversations (ConversationID, BusinessID, UserID, Title) VALUES (@id, @business, @user, @title);",
            central);
        Owner(command, caller);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@title", SqlDbType.NVarChar, 120).Value = TitleOf(firstMessage);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public static async Task<long> AddMessageAsync(SqlConnection central, Guid conversationId, string author, string body, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.AiMessages (ConversationID, Author, Body) VALUES (@id, @author, @body);
            DECLARE @message bigint = SCOPE_IDENTITY();
            UPDATE dbo.AiConversations SET UpdatedAt = SYSUTCDATETIME() WHERE ConversationID = @id;
            SELECT @message;
            """,
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = conversationId;
        command.Parameters.Add("@author", SqlDbType.NVarChar, 10).Value = author;
        command.Parameters.Add("@body", SqlDbType.NVarChar, -1).Value = body;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public static async Task DeleteConversationAsync(SqlConnection central, AiCaller caller, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            -- السجل يبقى؛ البطاقات التي تنتظر تُلغى مع محادثتها.
            UPDATE dbo.AiCommands SET Status = N'Cancelled', ResultText = N'حُذفت المحادثة.', DecidedAt = SYSUTCDATETIME()
            WHERE ConversationID = @id AND UserID = @user AND BusinessID = @business AND Status = N'Pending';
            DELETE m FROM dbo.AiMessages m JOIN dbo.AiConversations c ON c.ConversationID = m.ConversationID
            WHERE c.ConversationID = @id AND c.UserID = @user AND c.BusinessID = @business;
            DELETE FROM dbo.AiConversations WHERE ConversationID = @id AND UserID = @user AND BusinessID = @business;
            COMMIT;
            """,
            central);
        Owner(command, caller);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = conversationId;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---------- الذاكرة ----------

    public static async Task<List<JaafarMemory>> MemoriesAsync(SqlConnection central, AiCaller caller, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT MemoryID, Body, CreatedAt FROM dbo.AiMemories WHERE UserID = @user AND BusinessID = @business ORDER BY MemoryID;",
            central);
        Owner(command, caller);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<JaafarMemory>();
        while (await reader.ReadAsync(cancellationToken)) list.Add(new(reader.GetInt64(0), reader.GetString(1), Utc(reader.GetDateTime(2))));
        return list;
    }

    public static async Task<string> RememberAsync(SqlConnection central, AiCaller caller, string text, CancellationToken cancellationToken)
    {
        text = text.Trim();
        if (text.Length == 0) throw new AiAssistantException("لا يوجد ما يُحفظ.");
        if (text.Length > MaxMemoryLength) throw new AiAssistantException($"المعلومة طويلة. الحد {MaxMemoryLength} حرف: اختصرها.");
        await using var command = new SqlCommand(
            """
            IF (SELECT COUNT(*) FROM dbo.AiMemories WHERE UserID = @user AND BusinessID = @business) < @max
            BEGIN
                INSERT INTO dbo.AiMemories (BusinessID, UserID, Body) VALUES (@business, @user, @body);
                SELECT CAST(SCOPE_IDENTITY() AS bigint);
            END;
            """,
            central);
        Owner(command, caller);
        command.Parameters.Add("@max", SqlDbType.Int).Value = MaxMemories;
        command.Parameters.Add("@body", SqlDbType.NVarChar, MaxMemoryLength).Value = text;
        return await command.ExecuteScalarAsync(cancellationToken) is long id
            ? $"حُفظت برقم {id}."
            : throw new AiAssistantException("الذاكرة ممتلئة. احذف معلومة قديمة أولاً.");
    }

    public static async Task<bool> ForgetAsync(SqlConnection central, AiCaller caller, long memoryId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("DELETE FROM dbo.AiMemories WHERE MemoryID = @id AND UserID = @user AND BusinessID = @business;", central);
        Owner(command, caller);
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = memoryId;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>عنوان المحادثة: أول سطر من أول رسالة.</summary>
    public static string TitleOf(string message)
    {
        var line = message.Trim().Split('\n')[0].Trim();
        return line.Length > MaxTitleLength ? line[..MaxTitleLength].TrimEnd() + "…" : line;
    }

    private static void Owner(SqlCommand command, AiCaller caller)
    {
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.UserId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.BusinessId;
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
