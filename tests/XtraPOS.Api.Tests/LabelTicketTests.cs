using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Labels;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>تسليم الملصقات لأداة ويندوز: مرة واحدة، ولمدة قصيرة، ولا تُطبع بعد أن تيأس الشاشة.</summary>
public sealed class LabelTicketTests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static string Issue(string json = """{"kind":"print"}""") => LabelTickets.Issue(JsonDocument.Parse(json).RootElement, Now)!;

    [Fact]
    public void Labels_are_handed_over_once_and_the_first_answer_stays()
    {
        var ticket = Issue();
        Assert.Matches("^[A-Za-z0-9]{32,64}$", ticket);
        Assert.Equal("waiting", LabelTickets.State(ticket, Now).State);
        Assert.False(LabelTickets.Finish(ticket, new(true, null, null, null), Now));
        Assert.Equal("""{"kind":"print"}""", LabelTickets.Take(ticket, Now));
        Assert.Null(LabelTickets.Take(ticket, Now));
        Assert.Equal("taken", LabelTickets.State(ticket, Now).State);
        Assert.False(LabelTickets.Cancel(ticket, Now));
        Assert.True(LabelTickets.Finish(ticket, new(true, "أُرسلت", "TSC", null), Now));
        Assert.False(LabelTickets.Finish(ticket, new(false, "x", null, null), Now));
        Assert.True(LabelTickets.State(ticket, Now).Result!.Ok);
    }

    [Fact]
    public void Cancelled_or_old_labels_are_never_handed_over()
    {
        var cancelled = Issue();
        Assert.True(LabelTickets.Cancel(cancelled, Now));
        Assert.Null(LabelTickets.Take(cancelled, Now));
        var old = Issue();
        Assert.Null(LabelTickets.Take(old, Now + LabelTickets.Lifetime));
        Assert.Equal("gone", LabelTickets.State(old, Now + LabelTickets.Lifetime).State);
    }

    [Fact]
    public void Refuses_what_is_not_a_request_or_is_too_large()
    {
        Assert.Null(LabelTickets.Issue(JsonDocument.Parse("5").RootElement, Now));
        Assert.Null(LabelTickets.Issue(JsonDocument.Parse($$"""{"a":"{{new string('x', LabelTickets.MaxLength)}}"}""").RootElement, Now));
    }

    [Fact]
    public async Task The_windows_tool_needs_only_the_ticket()
    {
        var builder = WebApplication.CreateBuilder();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        LabelEndpoints.MapTicketEndpoints(app.MapGroup("/api/labels"));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var ticket = Issue("""{"kind":"print","job":{"name":"معسل"}}""");
        var taken = await http.GetAsync($"/api/labels/tickets/{ticket}");
        Assert.Equal("utf-8", taken.Content.Headers.ContentType!.CharSet);
        Assert.Contains("معسل", await taken.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/labels/tickets/{ticket}")).StatusCode);
        var answer = await http.PostAsJsonAsync($"/api/labels/tickets/{ticket}/result", new { ok = true, message = "تم", printer = "TSC", printers = new[] { new { name = "TSC", isDefault = true } } });
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        var state = await http.GetFromJsonAsync<JsonElement>($"/api/labels/tickets/{ticket}/state");
        Assert.Equal("done", state.GetProperty("state").GetString());
        Assert.Equal("TSC", state.GetProperty("result").GetProperty("printers")[0].GetProperty("name").GetString());
    }
}
