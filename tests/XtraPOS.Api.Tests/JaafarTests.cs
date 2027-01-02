using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;
using XtraPOS.Api.Ai;
using XtraPOS.Api.Data.Central;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«جعفر» بلا قاعدة بيانات: الحسابات، وشكل ما يُرسل إلى Claude.</summary>
public sealed class JaafarRulesTests
{
    private static readonly AiCaller Caller = new(Guid.NewGuid(), "المدير", Guid.NewGuid());

    [Fact]
    public void Cost_UsesSonnetPrices_WithCache() =>
        Assert.Equal(14.60m, AiPricing.Cost(AiPricing.JaafarModel, 1_000_000, 1_000_000, 1_000_000, 1_000_000));

    [Theory]
    [InlineData(0, "ok")]
    [InlineData(79.99, "ok")]
    [InlineData(80, "warning")]
    [InlineData(100, "stopped")]
    public void Level_WarnsAt80_StopsAtTheCap(double spent, string level) => Assert.Equal(level, AiPricing.Level((decimal)spent, 100m));

    [Fact]
    public void MonthStart_IsTheShopMonth_NotUtc()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("shop", TimeSpan.FromHours(2), "shop", "shop");
        Assert.Equal(new DateTime(2026, 12, 31, 22, 0, 0), AiPricing.MonthStartUtc(new DateTime(2026, 12, 31, 23, 0, 0), zone));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(40, 0)]
    [InlineData(41, 20)]
    [InlineData(60, 20)]
    [InlineData(61, 40)]
    public void HistoryStart_DropsTwentyAtATime(int count, int start) => Assert.Equal(start, JaafarService.HistoryStart(count));

    [Fact]
    public void History_StartsWithTheOwner_AndStampsLocalTime()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("shop", TimeSpan.FromHours(2), "shop", "shop");
        var at = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
        var history = JaafarService.History([new(1, "jaafar", "قديم", at), new(2, "user", "سؤال", at), new(3, "jaafar", "جواب", at)],
            [new(Guid.NewGuid(), Guid.NewGuid(), 3, "price", "سعر معسل", [], null, true, "Done", true, null, at, at)], zone);
        Assert.Equal([(true, "[2026-12-27 12:00] سؤال"), (false, "جواب\n[بطاقة: سعر معسل. الحالة: نُفّذت]")], history);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("مرحبا", true)]
    public void CheckMessage(string text, bool accepted) => Assert.Equal(accepted, JaafarEndpoints.CheckMessage(text) is null);

    [Fact]
    public void TitleOf_TakesTheFirstLine() => Assert.Equal("كم بعنا اليوم؟", JaafarStore.TitleOf("\nكم بعنا اليوم؟ \nوأمس؟"));

    [Fact]
    public void Turns_OneAtATimePerManager()
    {
        var turns = new JaafarTurns();
        var user = Guid.NewGuid();
        var first = turns.TryStart(user, Guid.NewGuid())!;
        Assert.Null(turns.TryStart(user, Guid.NewGuid()));
        Assert.NotNull(turns.TryStart(Guid.NewGuid(), Guid.NewGuid()));
        Assert.Null(turns.Find(first.Id, Guid.NewGuid()));
        first.Outcome = new(null, "خطأ");
        Assert.NotNull(turns.TryStart(user, Guid.NewGuid()));
    }

    [Fact]
    public async Task Answer_ReplaysTheReplyUnchanged_AndKeepsWhatCameBefore()
    {
        var claude = new FakeClaude(
            """{"stop_reason":"tool_use","content":[{"type":"thinking","thinking":"","signature":"sig-1"},{"type":"tool_use","id":"t1","name":"run_select","input":{"sql":"SELECT Phone FROM Customers"},"caller":{"type":"direct"}}]}""",
            """{"stop_reason":"end_turn","content":[{"type":"text","text":"رقم الهاتف في شاشة الزبون."}]}""");
        var steps = new List<string>();
        AiUsage? usage = null;
        var answer = await AskAsync(claude, 100m, steps.Add, total => usage = total);

        Assert.Equal("رقم الهاتف في شاشة الزبون.", answer);
        Assert.Contains("أقرأ البيانات…", steps);
        // خطوتان، كل واحدة 1000 داخل و100 خارج و500 من الذاكرة المؤقتة.
        Assert.Equal(3000, usage!.InputTokens);
        Assert.Equal(2 * 0.00305m, usage.CostUsd);

        var (first, second) = (claude.Requests[0], claude.Requests[1]);
        Assert.Equal("claude-sonnet-5-6", first.GetProperty("model").GetString());
        Assert.Equal("medium", first.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.False(first.TryGetProperty("temperature", out _));
        Assert.Equal("ephemeral", first.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());
        // ما أُرسل أولاً يبقى حرفياً في الطلب الثاني.
        Assert.Equal(first.GetProperty("system").GetRawText(), second.GetProperty("system").GetRawText());
        Assert.Equal(first.GetProperty("tools").GetRawText(), second.GetProperty("tools").GetRawText());
        Assert.Equal(first.GetProperty("messages")[0].GetRawText(), second.GetProperty("messages")[0].GetRawText());
        Assert.Equal("sig-1", second.GetProperty("messages")[1].GetProperty("content")[0].GetProperty("signature").GetString());
        var result = second.GetProperty("messages")[2].GetProperty("content")[0];
        Assert.True(result.GetProperty("is_error").GetBoolean());
        Assert.Contains("بيانات خاصة", result.GetProperty("content").ToString());
    }

    [Fact]
    public async Task Answer_StopsWhenTheCapIsReachedMidway()
    {
        var claude = new FakeClaude("""{"stop_reason":"tool_use","content":[{"type":"tool_use","id":"t1","name":"run_select","input":{"sql":"SELECT 1"},"caller":{"type":"direct"}}]}""");
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => AskAsync(claude, 0.001m, _ => { }, _ => { }));
        Assert.Contains("السقف", error.Message);
        Assert.Single(claude.Requests);
    }

    [Fact]
    public void Prompt_ShowsMemories()
    {
        var prompt = JaafarService.SystemPrompt(Caller, [new(7, "الجمعة إجازة", DateTime.UtcNow)]);
        Assert.Contains("[7] الجمعة إجازة", prompt);
        Assert.DoesNotContain("CustomerPhone", prompt);
    }

    [Theory]
    [InlineData("103_CentralJaafarChat.sql", "dbo.AiMemories")]
    [InlineData("105_CentralJaafarCommands.sql", "dbo.AiCommands")]
    [InlineData("107_CentralJaafarStaff.sql", "dbo.AiStaffAccess")]
    [InlineData("111_CentralJaafarFullData.sql", "dbo.AiStaffAccess")]
    [InlineData("112_CentralPurchasePlans.sql", "dbo.PurchasePlans")]
    [InlineData("113_CentralAiBriefings.sql", "dbo.AiBriefings")]
    public void CentralMigrations_AreAdditive(string name, string table)
    {
        using var stream = typeof(CentralMigrationRunner).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations." + name);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains(table, sql);
        Assert.DoesNotContain("DROP ", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static Task<string> AskAsync(FakeClaude claude, decimal budget, Action<string> onStep, Action<AiUsage> onUsage) =>
        JaafarService.AnswerAsync(
            new AnthropicClient { ApiKey = "test", HttpClient = new HttpClient(claude), MaxRetries = 0 },
            AiPricing.JaafarModel, Caller, Guid.NewGuid(), [new(1, "user", "سؤال", DateTime.UtcNow)], [], [], budget,
            _ => throw new InvalidOperationException("لا قاعدة في هذا الاختبار"), onStep, onUsage, _ => { }, CancellationToken.None);

    /// <summary>ردود Claude جاهزة بالترتيب، وتسجيل ما أُرسل.</summary>
    private sealed class FakeClaude(params string[] replies) : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement);
            var body = replies[Requests.Count - 1].TrimEnd('}')
                + """},"id":"msg","type":"message","role":"assistant","model":"claude-sonnet-5-6","stop_sequence":null,"usage":{"input_tokens":1000,"output_tokens":100,"cache_read_input_tokens":500,"cache_creation_input_tokens":0}}"""[1..];
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}

/// <summary>المحادثات والذاكرة والسقف على قاعدة مركز حقيقية (تُتخطى بلا SQL Server).</summary>
public sealed class JaafarStoreTests
{
    [Fact]
    public async Task Conversations_Memories_AndCap_BelongToTheirOwner()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("Jaafar");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var none = CancellationToken.None;
        var owner = new AiCaller(FollowerCentralDatabase.User, "المدير", FollowerCentralDatabase.Business);
        var other = owner with { UserId = Guid.NewGuid() };

        Assert.True(await JaafarStore.ReadyAsync(central, none));
        var id = await JaafarStore.CreateConversationAsync(central, owner, "كم بعنا اليوم؟", none);
        await JaafarStore.AddMessageAsync(central, id, "user", "كم بعنا اليوم؟", none);
        await JaafarStore.AddMessageAsync(central, id, "jaafar", "بعنا 1500 شيكل.", none);
        Assert.Equal(["user", "jaafar"], (await JaafarStore.MessagesAsync(central, owner, id, none))!.Select(message => message.Author));
        Assert.Null(await JaafarStore.MessagesAsync(central, other, id, none));
        Assert.Empty(await JaafarStore.ConversationsAsync(central, other, none));
        await JaafarStore.DeleteConversationAsync(central, other, id, none);
        Assert.Equal("كم بعنا اليوم؟", Assert.Single(await JaafarStore.ConversationsAsync(central, owner, none)).Title);
        await JaafarStore.DeleteConversationAsync(central, owner, id, none);
        Assert.Null(await JaafarStore.MessagesAsync(central, owner, id, none));

        await JaafarStore.RememberAsync(central, owner, " الجمعة إجازة ", none);
        var memory = Assert.Single(await JaafarStore.MemoriesAsync(central, owner, none));
        Assert.Equal("الجمعة إجازة", memory.Body);
        Assert.False(await JaafarStore.ForgetAsync(central, other, memory.Id, none));
        Assert.True(await JaafarStore.ForgetAsync(central, owner, memory.Id, none));

        Assert.Equal(new JaafarSpending(100m, 0m), await JaafarStore.SpendingAsync(central, owner.BusinessId, none));
        await AiAssistantEndpoints.LogAsync(central, owner, "Jaafar", null, null, null, null, new AiUsage(1000, 100, 45.5m), none);
        await JaafarStore.SaveCapAsync(central, owner, 50m, none);
        var spending = await JaafarStore.SpendingAsync(central, owner.BusinessId, none);
        Assert.Equal((50m, 45.5m, "warning"), (spending.CapUsd, spending.SpentUsd, spending.Level));
    }

    [Fact]
    public async Task Tools_ReadTheCentralDatabase_WithoutPrivateColumns()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("JaafarTools");
        if (database is null) return;
        var caller = new AiCaller(FollowerCentralDatabase.User, "المدير", FollowerCentralDatabase.Business);
        Task<string> Run(string tool, string key, string value) => AiAssistantService.RunToolAsync(
            caller, tool, new Dictionary<string, JsonElement> { [key] = JsonSerializer.SerializeToElement(value) }, async _ => await database.OpenAsync(), CancellationToken.None);

        Assert.Contains("Shop1", await Run("run_select", "sql", "SELECT BranchName FROM Branches ORDER BY BranchName"));
        var customers = await Run("describe_table", "table", "Customers");
        Assert.Contains("CustomerID", customers);
        Assert.DoesNotContain("Phone", customers);
        await Assert.ThrowsAsync<AiAssistantException>(() => Run("describe_table", "table", "AiSettings"));
    }
}
