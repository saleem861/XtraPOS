using Microsoft.AspNetCore.Http;
using XtraPOS.Api.Setup;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class LocalUpdateGateTests
{
    private static readonly DateTime Now = new(2026, 12, 29, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Ready_only_after_an_idle_answer_and_time_to_object()
    {
        var gate = new LocalUpdateGate();
        var stream = gate.Open();
        Assert.Equal("waiting", gate.Claim(Now));
        Assert.True(stream.Reader.TryRead(out var asked));
        Assert.Equal("hold", asked);
        Assert.Equal("waiting", gate.Claim(Now.AddSeconds(9)));
        Assert.Equal("hold", gate.Answer(true, Now.AddSeconds(9)));
        Assert.Equal("ready", gate.Claim(Now.AddSeconds(10)));
        Assert.True(stream.Reader.TryRead(out var stopping));
        Assert.Equal("stopping", stopping);
        Assert.Equal("stopping", gate.Answer(false, Now.AddSeconds(11)));
    }

    [Fact]
    public void One_busy_window_cancels_even_when_another_is_idle()
    {
        var gate = new LocalUpdateGate();
        gate.Open();
        gate.Claim(Now);
        gate.Answer(true, Now.AddSeconds(1));
        gate.Answer(false, Now.AddSeconds(2));
        Assert.Equal("busy", gate.Claim(Now.AddSeconds(9)));
        // السؤال التالي يبدأ من جديد ولا يرث الجواب القديم.
        Assert.Equal("waiting", gate.Claim(Now.AddSeconds(40)));
        Assert.Equal("waiting", gate.Claim(Now.AddSeconds(50)));
    }

    [Fact]
    public void A_running_save_or_silent_window_is_never_interrupted()
    {
        var gate = new LocalUpdateGate();
        gate.Open();
        gate.Claim(Now);
        gate.Answer(true, Now);
        gate.BeginRequest(true, Now.AddSeconds(5));
        Assert.Equal("busy", gate.Claim(Now.AddSeconds(9)));
        gate.EndRequest(true);
        Assert.Equal("waiting", gate.Claim(Now.AddSeconds(10)));
        Assert.Equal("busy", gate.Claim(Now.AddSeconds(51)));
    }

    [Fact]
    public void Without_windows_it_waits_until_requests_have_been_quiet()
    {
        var gate = new LocalUpdateGate();
        gate.BeginRequest(false, Now);
        gate.EndRequest(false);
        Assert.Equal("busy", gate.Claim(Now.AddMinutes(1)));
        Assert.Equal("ready", gate.Claim(Now.AddMinutes(4)));
        // لم تتوقف الخدمة خلال المهلة: يُسأل من جديد.
        var stream = gate.Open();
        Assert.Equal("waiting", gate.Claim(Now.AddMinutes(6)));
        gate.Close(stream, Now.AddMinutes(6));
        Assert.Equal("busy", gate.Claim(Now.AddMinutes(7)));
    }

    [Fact]
    public async Task Live_connection_says_hello_delivers_and_ends_when_the_service_stops()
    {
        var gate = new LocalUpdateGate();
        using var stopping = new CancellationTokenSource();
        var body = new MemoryStream();
        var http = new DefaultHttpContext();
        http.Response.Body = body;
        var running = LocalUpdateLive.WriteAsync(http, gate, stopping.Token);
        Assert.Equal("waiting", gate.Claim(DateTime.UtcNow));
        // ينتظر وصول الحدث نفسه لا مدة ثابتة، فالجهاز المشغول أبطأ من 200 مللي ثانية.
        string Received() => System.Text.Encoding.UTF8.GetString(body.ToArray());
        for (var tries = 0; tries < 200 && !Received().Contains("data: hold\n\n"); tries++) await Task.Delay(50);
        await stopping.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var text = Received();
        Assert.Contains("event: hello\n", text);
        Assert.Contains("event: update\ndata: hold\n\n", text);
        Assert.Equal("text/event-stream", http.Response.ContentType);
    }
}
