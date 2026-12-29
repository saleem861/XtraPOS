using System.Threading.Channels;

namespace XtraPOS.Api.Setup;

/// <summary>
/// التحديث التلقائي (طلب المالك 29 ديسمبر 2026). كل جهاز يفتح اتصالاً واحداً (LocalUpdateLive) بدل مؤقتات تسأل.
/// على حاسوب الفرع: برنامج التحديث يجهّز النسخة الجديدة في الخلفية ثم يسأل Claim قبل إيقاف الخدمة، فتُسأل النوافذ
/// على الاتصال نفسه. «ready» فقط حين تجيب بأنها ساكنة ولا تعترض أي نافذة ولا حفظ جارٍ.
/// </summary>
public sealed class LocalUpdateGate
{
    /// <summary>مهلة اعتراض النوافذ بعد السؤال، ثم أقصى عمر للسؤال.</summary>
    public static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan AskLife = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan StopLife = TimeSpan.FromSeconds(90);
    /// <summary>بلا اتصال مفتوح: طلبات حديثة تعني نافذة بنسخة قديمة أو اتصالاً مقطوعاً، فلا إيقاف.</summary>
    public static readonly TimeSpan QuietWithoutPages = TimeSpan.FromMinutes(3);

    private readonly object _lock = new();
    private readonly HashSet<Channel<string>> _streams = [];
    private int _writes;
    private DateTime _lastApi = DateTime.MinValue;
    private DateTime? _askedAt;
    private bool _anyIdle;
    private bool _objected;
    private DateTime _stoppingUntil = DateTime.MinValue;

    /// <summary>طلب ‎/api من أي نافذة، عدا طلبات التحديث نفسها.</summary>
    public void BeginRequest(bool write, DateTime now)
    {
        lock (_lock)
        {
            _lastApi = now;
            if (write) _writes++;
        }
    }

    public void EndRequest(bool write)
    {
        lock (_lock)
        {
            if (write) _writes--;
        }
    }

    public Channel<string> Open()
    {
        var stream = Channel.CreateBounded<string>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_lock) _streams.Add(stream);
        return stream;
    }

    public void Close(Channel<string> stream, DateTime now)
    {
        lock (_lock)
        {
            _streams.Remove(stream);
            // نافذة أُغلقت أو يعاد وصلها: كأنها طلبت شيئاً الآن.
            _lastApi = now;
        }
    }

    /// <summary>جواب نافذة عن السؤال، أو اعتراضها بعده إن عاد الموظف للعمل: none أو hold أو stopping.</summary>
    public string Answer(bool idle, DateTime now)
    {
        lock (_lock)
        {
            if (now < _stoppingUntil) return "stopping";
            if (_askedAt is null) return "none";
            if (idle) _anyIdle = true;
            else _objected = true;
            return _objected ? "none" : "hold";
        }
    }

    /// <summary>سؤال برنامج التحديث: busy (ليس الآن)، waiting (بانتظار جواب النوافذ)، ready (أوقف الخدمة الآن).</summary>
    public string Claim(DateTime now)
    {
        lock (_lock)
        {
            if (now < _stoppingUntil) return "ready";
            if (_writes > 0 || _objected || (_askedAt is { } old && now - old > AskLife))
            {
                if (_askedAt is not null) Publish("none");
                _askedAt = null;
                _objected = false;
                return "busy";
            }

            if (_streams.Count == 0)
            {
                _askedAt = null;
                if (now - _lastApi < QuietWithoutPages) return "busy";
                _stoppingUntil = now + StopLife;
                return "ready";
            }

            if (_askedAt is not { } asked)
            {
                _askedAt = now;
                _anyIdle = false;
                Publish("hold");
                return "waiting";
            }

            if (!_anyIdle || now - asked < AnswerTime) return "waiting";
            _askedAt = null;
            _stoppingUntil = now + StopLife;
            Publish("stopping");
            return "ready";
        }
    }

    private void Publish(string message)
    {
        foreach (var stream in _streams) stream.Writer.TryWrite(message);
    }
}

public sealed record LocalUpdateAnswer(bool Idle);

/// <summary>
/// الاتصال المفتوح (Server-Sent Events). النشر يعيد تشغيل الخادم فينقطع الاتصال ويعود وحده، وعودته هي خبر الإصدار:
/// الجهاز يفحص مرة عند كل اتصال، ولا يسأل بينهما. نبضة كل 25 ثانية تُبقي الاتصال حياً عبر nginx والشبكات.
/// </summary>
public static class LocalUpdateLive
{
    public static readonly TimeSpan Beat = TimeSpan.FromSeconds(25);

    public static async Task WriteAsync(HttpContext http, LocalUpdateGate gate, CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stopping);
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-store";
        // nginx يمرر الرسائل فوراً دون تغيير إعداده.
        http.Response.Headers["X-Accel-Buffering"] = "no";
        var stream = gate.Open();
        try
        {
            await http.Response.WriteAsync("retry: 3000\nevent: hello\ndata: 1\n\n", linked.Token);
            await http.Response.Body.FlushAsync(linked.Token);
            Task<bool>? waiting = null;
            while (!linked.IsCancellationRequested)
            {
                waiting ??= stream.Reader.WaitToReadAsync(linked.Token).AsTask();
                if (await Task.WhenAny(waiting, Task.Delay(Beat, linked.Token)) == waiting)
                {
                    await waiting;
                    waiting = null;
                    while (stream.Reader.TryRead(out var message))
                    {
                        await http.Response.WriteAsync($"event: update\ndata: {message}\n\n", linked.Token);
                    }
                }
                else
                {
                    linked.Token.ThrowIfCancellationRequested();
                    await http.Response.WriteAsync("event: beat\ndata: 1\n\n", linked.Token);
                }

                await http.Response.Body.FlushAsync(linked.Token);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            // أُغلقت النافذة أو الخدمة تتوقف.
        }
        finally
        {
            gate.Close(stream, DateTime.UtcNow);
        }
    }
}
