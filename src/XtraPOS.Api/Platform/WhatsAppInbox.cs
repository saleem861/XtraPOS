using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Customers;

namespace XtraPOS.Api.Platform;

/// <param name="Direction">In: رسالة من زبون. Out: رد أرسله المحل إلى ToE164 (وSentBy من أرسله).</param>
public sealed record WhatsAppInboxRow(long InboxId, string? FromE164, string? SenderName, string MessageType, string? Body, DateTime ReceivedAt, bool IsRead, string Direction = "In", string? ToE164 = null, string? SentBy = null);

/// <param name="CanReply">رمز الإرسال مضبوط على الموقع، فيظهر زر الرد.</param>
public sealed record WhatsAppInboxPage(IReadOnlyList<WhatsAppInboxRow> Messages, int Unread, bool CanReply = false);

public sealed record WhatsAppInboxReplyRequest(long? InboxId, string? Text, string? SentBy);

/// <param name="Code">Sent، أو سبب الرفض: NotConfigured، NotFound، WindowClosed، Empty، Rejected، Unreachable.</param>
public sealed record WhatsAppInboxReplyResult(string Code, string? Message = null)
{
    public bool Sent => Code == "Sent";
}

public sealed record WhatsAppInboxReadRequest(long? UpTo);

/// <summary>
/// صندوق رسائل واتساب الواردة لرقم VellPOS في قاعدة المنصّة. يقرؤه مدير المحل من برنامجه عبر برنامج الفرع (قرار المالك 25 ديسمبر 2026)؛ الرقم مشترك بين الشركات.
/// تُحفظ تسعين يوماً ثم تُحذف.
/// </summary>
public sealed class WhatsAppInbox(PlatformDatabase platform)
{
    public const int KeepDays = 90;

    public bool IsConfigured => platform.IsConfigured;

    /// <summary>يحفظ الرسائل؛ تكرار ميتا لنفس الرسالة لا يُحفظ مرتين. يعيد عدد الجديد.</summary>
    public async Task<int> SaveAsync(IReadOnlyList<WhatsAppInboxMessage> messages, CancellationToken cancellationToken)
    {
        if (messages.Count == 0) return 0;
        await using var connection = await platform.OpenAsync(cancellationToken);
        var saved = 0;
        foreach (var message in messages)
        {
            await using var command = new SqlCommand(
                """
                INSERT INTO dbo.WhatsAppInbox (MetaMessageID, FromE164, SenderName, MessageType, Body, SentAt)
                SELECT @meta, @from, @name, @type, @body, @sent
                WHERE NOT EXISTS (SELECT 1 FROM dbo.WhatsAppInbox WHERE MetaMessageID = @meta);
                """,
                connection);
            command.Parameters.Add("@meta", SqlDbType.NVarChar, 200).Value = message.MetaId;
            command.Parameters.Add("@from", SqlDbType.NVarChar, 20).Value = (object?)message.FromE164 ?? DBNull.Value;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 120).Value = (object?)message.SenderName ?? DBNull.Value;
            command.Parameters.Add("@type", SqlDbType.NVarChar, 30).Value = message.Type;
            command.Parameters.Add("@body", SqlDbType.NVarChar, 4000).Value = (object?)message.Text ?? DBNull.Value;
            command.Parameters.Add("@sent", SqlDbType.DateTime2).Value = (object?)message.SentAtUtc ?? DBNull.Value;
            saved += await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var prune = new SqlCommand("DELETE FROM dbo.WhatsAppInbox WHERE ReceivedAt < DATEADD(DAY, -@days, SYSUTCDATETIME());", connection);
        prune.Parameters.Add("@days", SqlDbType.Int).Value = KeepDays;
        await prune.ExecuteNonQueryAsync(cancellationToken);
        return saved;
    }

    public async Task<WhatsAppInboxPage> ListAsync(int take, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var rows = new List<WhatsAppInboxRow>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (@take) InboxID, FromE164, SenderName, MessageType, Body, ReceivedAt, CASE WHEN ReadAt IS NULL THEN 0 ELSE 1 END,
                   Direction, ToE164, SentByName
            FROM dbo.WhatsAppInbox
            ORDER BY InboxID DESC;
            """,
            connection))
        {
            command.Parameters.Add("@take", SqlDbType.Int).Value = Math.Clamp(take, 1, 500);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new WhatsAppInboxRow(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
                    reader.GetInt32(6) == 1,
                    reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)));
            }
        }

        await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.WhatsAppInbox WHERE ReadAt IS NULL;", connection);
        return new WhatsAppInboxPage(rows, Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)));
    }

    /// <summary>
    /// لمن يُرد على هذه الرسالة: رقم مرسلها، وهل نافذة الأربع والعشرين ساعة مفتوحة (آخر رسالة منه أحدث من ذلك).
    /// ميتا لا تقبل رداً حراً بعدها.
    /// </summary>
    public async Task<(string Phone, bool WindowOpen)?> ReplyTargetAsync(long inboxId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT target.FromE164,
                   CASE WHEN EXISTS (
                       SELECT 1 FROM dbo.WhatsAppInbox AS recent
                       WHERE recent.Direction = N'In' AND recent.FromE164 = target.FromE164
                         AND recent.ReceivedAt > DATEADD(HOUR, -24, SYSUTCDATETIME())) THEN 1 ELSE 0 END
            FROM dbo.WhatsAppInbox AS target
            WHERE target.InboxID = @id AND target.Direction = N'In' AND target.FromE164 IS NOT NULL;
            """,
            connection);
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = inboxId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetInt32(1) == 1) : null;
    }

    public async Task SaveReplyAsync(string metaId, string toE164, string text, string? sentBy, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.WhatsAppInbox (MetaMessageID, FromE164, SenderName, MessageType, Body, SentAt, ReadAt, Direction, ToE164, SentByName)
            SELECT @meta, NULL, NULL, N'text', @body, SYSUTCDATETIME(), SYSUTCDATETIME(), N'Out', @to, @by
            WHERE NOT EXISTS (SELECT 1 FROM dbo.WhatsAppInbox WHERE MetaMessageID = @meta);
            """,
            connection);
        command.Parameters.Add("@meta", SqlDbType.NVarChar, 200).Value = metaId;
        command.Parameters.Add("@body", SqlDbType.NVarChar, 4000).Value = text;
        command.Parameters.Add("@to", SqlDbType.NVarChar, 20).Value = toE164;
        command.Parameters.Add("@by", SqlDbType.NVarChar, 120).Value = (object?)sentBy ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>يعلّم ما وصل حتى الرسالة المعطاة مقروءاً (ما وصل بعدها يبقى جديداً).</summary>
    public async Task MarkReadAsync(long upTo, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("UPDATE dbo.WhatsAppInbox SET ReadAt = SYSUTCDATETIME() WHERE ReadAt IS NULL AND InboxID <= @upTo;", connection);
        command.Parameters.Add("@upTo", SqlDbType.BigInt).Value = upTo;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
