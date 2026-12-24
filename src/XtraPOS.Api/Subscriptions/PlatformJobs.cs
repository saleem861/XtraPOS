using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public sealed record PlatformJob(long JobId, string Kind, string JobKey, string Payload, int Attempts);

/// <summary>المهمة لا تُنفَّذ أبداً بحالها هذه (مثلاً قناة إشعار غير مُعدّة): تُغلق بسبب واضح بلا إعادة.</summary>
public sealed class JobSkippedException(string message) : Exception(message);

/// <summary>
/// Transactional Outbox: المهمة تُكتب في معاملة العملية نفسها، فلا تضيع إن انقطعت الخدمة بينهما.
/// التنفيذ «مرة على الأقل»، وكل منفّذ آمن للإعادة.
/// </summary>
public sealed class PlatformJobs(PlatformDatabase platform)
{
    public const string Fulfill = "Fulfill";
    public const string PaymentCheck = "PaymentCheck";
    public const string RefundCheck = "RefundCheck";
    public const string Notify = "Notify";
    public const string AdminMail = "AdminMail";
    private const int MaxAttempts = 12;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim signal = new(0, 1);

    public void Wake()
    {
        try
        {
            signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // هناك إيقاظ معلّق أصلاً.
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => signal.WaitAsync(timeout, cancellationToken);

    public static Task EnqueueAsync(SqlConnection connection, SqlTransaction? transaction, string kind, string key, object payload, CancellationToken cancellationToken) =>
        PortalSql.ExecuteAsync(connection, transaction,
            """
            INSERT INTO dbo.PlatformJobs (Kind, JobKey, Payload)
            SELECT @kind, @key, @payload WHERE NOT EXISTS (SELECT 1 FROM dbo.PlatformJobs WITH (UPDLOCK, HOLDLOCK) WHERE JobKey = @key);
            """,
            cancellationToken, ("kind", kind), ("key", key), ("payload", JsonSerializer.Serialize(payload)));

    /// <summary>تنبيه للإدارة في بوابة المالك (وبالبريد إن أُعدّ). المفتاح يمنع تكرار التنبيه نفسه.</summary>
    public static async Task AlertAsync(SqlConnection connection, SqlTransaction? transaction, string key, string message, CancellationToken cancellationToken)
    {
        var added = await PortalSql.ExecuteAsync(connection, transaction,
            """
            INSERT INTO dbo.AdminAlerts (AlertKey, Message)
            SELECT @key, @message WHERE NOT EXISTS (SELECT 1 FROM dbo.AdminAlerts WITH (UPDLOCK, HOLDLOCK) WHERE AlertKey = @key);
            """,
            cancellationToken, ("key", key), ("message", PortalSql.Clip(message, 500)));
        if (added > 0) await EnqueueAsync(connection, transaction, AdminMail, "mail:" + key, new { message }, cancellationToken);
    }

    /// <summary>ينفذ مهمة بعينها (jobKey) أو كل المستحق. يعيد عدد ما نُفّذ.</summary>
    public async Task<int> RunDueAsync(Func<PlatformJob, CancellationToken, Task> execute, ILogger logger, CancellationToken cancellationToken, string? jobKey = null)
    {
        var count = 0;
        while (count < 200 && await ClaimAsync(jobKey, cancellationToken) is { } job)
        {
            count++;
            try
            {
                await execute(job, cancellationToken);
                await FinishAsync(job, "Done", null, cancellationToken);
            }
            catch (JobSkippedException skipped)
            {
                await FinishAsync(job, "Skipped", skipped.Message, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Platform job {Kind} {Key} failed on attempt {Attempt}.", job.Kind, job.JobKey, job.Attempts);
                await RetryAsync(job, exception, cancellationToken);
            }

            if (jobKey is not null) break;
        }

        return count;
    }

    private async Task<PlatformJob?> ClaimAsync(string? jobKey, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.FirstAsync(connection, null,
            """
            WITH due AS
            (
                SELECT TOP (1) * FROM dbo.PlatformJobs WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status = N'Waiting' AND NextAttemptAt <= SYSUTCDATETIME() AND (@key IS NULL OR JobKey = @key)
                ORDER BY NextAttemptAt
            )
            UPDATE due SET Attempts = Attempts + 1, NextAttemptAt = DATEADD(SECOND, @lease, SYSUTCDATETIME())
            OUTPUT inserted.JobID, inserted.Kind, inserted.JobKey, inserted.Payload, inserted.Attempts;
            """,
            row => new PlatformJob(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt32(4)),
            cancellationToken, ("key", jobKey), ("lease", (int)Lease.TotalSeconds));
    }

    private async Task FinishAsync(PlatformJob job, string status, string? note, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null,
            "UPDATE dbo.PlatformJobs SET Status = @status, LastError = @note, CompletedAt = SYSUTCDATETIME() WHERE JobID = @id;",
            cancellationToken, ("status", status), ("note", PortalSql.Clip(note, 500)), ("id", job.JobId));
    }

    private async Task RetryAsync(PlatformJob job, Exception exception, CancellationToken cancellationToken)
    {
        // إصدار ترخيص مدفوع لا يُترك أبداً: يُعاد كل ساعة حتى ينجح، مع تنبيه الإدارة.
        var financial = job.Kind is Fulfill or PaymentCheck or RefundCheck;
        var dead = !financial && job.Attempts >= MaxAttempts;
        var delay = Math.Min(3600, 10 * Math.Pow(2, Math.Min(job.Attempts, 12)));
        await using var connection = await platform.OpenAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null,
            "UPDATE dbo.PlatformJobs SET Status = @status, LastError = @error, NextAttemptAt = DATEADD(SECOND, @delay, SYSUTCDATETIME()) WHERE JobID = @id;",
            cancellationToken, ("status", dead ? "Dead" : "Waiting"), ("error", PortalSql.Clip($"{exception.GetType().Name}: {exception.Message}", 500)), ("delay", (int)delay), ("id", job.JobId));
        if (job.Kind == Fulfill || (financial && job.Attempts >= 5))
        {
            await AlertAsync(connection, null, "job:" + job.JobKey, job.Kind == Fulfill
                ? "تعذر إصدار ترخيص مدفوع، ويُعاد تلقائياً. راجع «المدفوعات»."
                : "تعذر التحقق من عملية دفع عدة مرات، وتُعاد تلقائياً. راجع «المدفوعات».", cancellationToken);
        }
    }
}

/// <summary>تحديات البصمة: لمرة واحدة ولدقيقتين، مربوطة بالغرض وصاحبها.</summary>
public sealed class PasskeyChallenges
{
    private readonly ConcurrentDictionary<string, (string Purpose, Guid? Owner, DateTime ExpiresAt)> pending = new(StringComparer.Ordinal);

    public string Issue(string purpose, Guid? owner)
    {
        var now = DateTime.UtcNow;
        foreach (var stale in pending.Where(item => item.Value.ExpiresAt <= now)) pending.TryRemove(stale.Key, out _);
        if (pending.Count >= 20000) throw new PortalException("TOO_MANY", StatusCodes.Status429TooManyRequests);
        var challenge = Customers.PasskeyCeremony.Encode(Customers.PasskeyCeremony.CreateChallenge());
        pending[challenge] = (purpose, owner, now.AddMinutes(2));
        return challenge;
    }

    public bool Take(string? challenge, string purpose, Guid? owner) =>
        !string.IsNullOrEmpty(challenge) && pending.TryRemove(challenge, out var entry)
        && entry.ExpiresAt > DateTime.UtcNow && entry.Purpose == purpose && entry.Owner == owner;
}
