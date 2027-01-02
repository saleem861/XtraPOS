using System.Data;
using System.Globalization;
using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Ai;

/// <summary>موضوع اتفق عليه المدير خارج البرنامج (مع من يحضّر له الخطط والطلبيات). Body فارغ في قائمة المواضيع.</summary>
public sealed record JaafarBriefing(string Topic, DateTime UpdatedAt, string Body = "");

/// <summary>
/// ما يُحكى عن شغل المحلات خارج البرنامج: القرارات والطلبيات وأسباب الكميات (طلب المالك 2 يناير 2027: «جعفر يكون على اطلاع مشان يعرف يجاوب»).
/// عناوينه في تعليمات جعفر دائماً، ونصه بالأداة. يُكتب من خارج البرنامج، وهو للمدير ولمن فُتحت له كل البيانات.
/// </summary>
public static class JaafarBriefings
{
    public const string Name = "briefing";
    public const int MaxTopics = 60;

    public static readonly Tool Tool = new()
    {
        Name = Name,
        Description = "نص موضوع من «ما اتفق عليه المدير»: قرار أو قاعدة أو شرح طلبية وسبب كمياتها. العناوين المتاحة في التعليمات.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["topic"] = JsonSerializer.SerializeToElement(new { type = "string", description = "عنوان الموضوع كما هو في القائمة" }),
            },
            Required = ["topic"],
        },
    };

    public static async Task<IReadOnlyList<JaafarBriefing>> TopicsAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT TOP (@max) Topic, UpdatedAt FROM dbo.AiBriefings WHERE BusinessID = @business ORDER BY UpdatedAt DESC, Topic;", central);
        command.Parameters.Add("@max", SqlDbType.Int).Value = MaxTopics;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var topics = new List<JaafarBriefing>();
        while (await reader.ReadAsync(cancellationToken)) topics.Add(new(reader.GetString(0), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc)));
        return topics;
    }

    public static async Task<string> RunAsync(SqlConnection central, AiCaller caller, string topic, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT Topic, UpdatedAt, Body FROM dbo.AiBriefings WHERE BusinessID = @business AND Topic = @topic;", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = caller.BusinessId;
        command.Parameters.Add("@topic", SqlDbType.NVarChar, 120).Value = topic.Trim();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new AiAssistantException("لا يوجد موضوع بهذا العنوان. انسخ العنوان كما هو في القائمة.");
        return $"{reader.GetString(0)} (كُتب {Local(reader.GetDateTime(1))}، وأرقامه من ذلك الوقت)\n{reader.GetString(2)}";
    }

    /// <summary>يدخل في تعليمات جعفر: متى يرجع إلى المواضيع، وعناوينها.</summary>
    public static string PromptText(IReadOnlyList<JaafarBriefing> topics) => topics.Count == 0 ? "" :
        $"""

        - ما اتفق عليه المدير مع من يحضّر له الخطط والطلبيات (قرارات وقواعد وأسباب الكميات): أداة briefing. كل سؤال «ليش» أو «شو قررنا» أو عن طلبية أو تاجر أو دفعة: اقرأ أولاً المواضيع التي قد تخصه، ثم أجب بالسبب والأرقام منها. الرصيد والبيع والفواتير الآن من أدواتها لا من هنا. إن لم يكن السبب مكتوباً فقل إنه غير مسجل عندك ولا تخترع سبباً. العناوين:
        {string.Join('\n', topics.Select(topic => $"  • {topic.Topic} ({Local(topic.UpdatedAt)})"))}
        """;

    private static string Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Endpoints.SalesInquiryEndpoints.BusinessZone()).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
