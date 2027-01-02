using Microsoft.Data.SqlClient;
using XtraPOS.Api.Ai;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>ما اتفق عليه المدير، يصل إلى «جعفر» للمدير ولمن فُتحت له كل البيانات فقط.</summary>
public sealed class JaafarBriefingRulesTests
{
    private static readonly AiCaller Caller = new(Guid.NewGuid(), "طارق", Guid.NewGuid());
    private static readonly IReadOnlyList<JaafarBriefing> Topics = [new("طلبية بدر سنجل", new DateTime(2027, 1, 2, 13, 0, 0, DateTimeKind.Utc))];

    [Fact]
    public void Topics_AreInThePrompt_ForTheManagerAndFullDataOnly()
    {
        var staff = new JaafarStaff(Guid.NewGuid(), "المخزن", false, []);
        Assert.Contains("• طلبية بدر سنجل (2027-01-02 15:00)", JaafarService.SystemPrompt(Caller, [], Topics));
        Assert.Contains("• طلبية بدر سنجل", JaafarService.StaffPrompt(Caller, staff with { FullData = true }, [], Topics));
        Assert.DoesNotContain("طلبية بدر سنجل", JaafarService.StaffPrompt(Caller, staff, [], Topics));
        Assert.DoesNotContain(JaafarBriefings.Name, JaafarStaffTools.For(staff).Select(tool => tool.Name));
        Assert.DoesNotContain(JaafarBriefings.Name, JaafarService.SystemPrompt(Caller, []));
    }
}

/// <summary>على قاعدة مركز حقيقية (تُتخطى بلا SQL Server).</summary>
public sealed class JaafarBriefingStoreTests
{
    [Fact]
    public async Task Topic_IsRead_ForItsBusinessOnly()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("JaafarBriefing");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var caller = new AiCaller(FollowerCentralDatabase.User, "المدير", FollowerCentralDatabase.Business);
        await using (var insert = new SqlCommand("INSERT INTO dbo.AiBriefings (BusinessID, Topic, Body) VALUES (@business, N'الغول', N'أربعة أيام'), (NEWID(), N'غيره', N'لمنشأة أخرى');", central))
        {
            insert.Parameters.AddWithValue("@business", caller.BusinessId);
            await insert.ExecuteNonQueryAsync();
        }

        Assert.Equal(["الغول"], (await JaafarBriefings.TopicsAsync(central, caller.BusinessId, CancellationToken.None)).Select(topic => topic.Topic));
        Assert.EndsWith("أربعة أيام", await JaafarBriefings.RunAsync(central, caller, " الغول ", CancellationToken.None));
        await Assert.ThrowsAsync<AiAssistantException>(() => JaafarBriefings.RunAsync(central, caller, "غيره", CancellationToken.None));
    }
}
