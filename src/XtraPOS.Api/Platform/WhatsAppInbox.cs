using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Customers;

namespace XtraPOS.Api.Platform;

public sealed record WhatsAppInboxRow(long InboxId, string? FromE164, string? SenderName, string MessageType, string? Body, DateTime ReceivedAt, bool IsRead);

public sealed record WhatsAppInboxPage(IReadOnlyList<WhatsAppInboxRow> Messages, int Unread);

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
            SELECT TOP (@take) InboxID, FromE164, SenderName, MessageType, Body, ReceivedAt, CASE WHEN ReadAt IS NULL THEN 0 ELSE 1 END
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
                    reader.GetInt32(6) == 1));
            }
        }

        await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.WhatsAppInbox WHERE ReadAt IS NULL;", connection);
        return new WhatsAppInboxPage(rows, Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)));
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
