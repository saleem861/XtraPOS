using Microsoft.Data.SqlClient;
using XtraPOS.Api.Ai;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>خطة الشراء داخل «جعفر»: حساب النقد، ومقارنة المخطط بالمسجل، ومن يراها.</summary>
public sealed class JaafarPurchasePlanRulesTests
{
    internal const string Body =
        """
        {"title":"خطة الأسبوع","openingCash":1000,"notes":null,
         "days":[{"date":"2027-01-03","income":500,"dues":[]},
                 {"date":"2027-01-02","income":400,"target":700,"dues":[{"label":"دفعة الغول","amount":200,"ledger":["الغول دخان"]},{"label":"رواتب","amount":100,"ledger":["رواتب"],"since":"2027-01-03"},{"label":"متفرقات","amount":50}]}],
         "orders":[{"date":"2027-01-02","supplier":"الغول","ledger":["الغول دخان"],"lines":[{"item":"ال ام","number":"0285","quantity":1.5,"unit":"كروز","amount":410,"stock":0,"dailySales":1.8}]},
                   {"date":"2027-01-03","supplier":"الغول","ledger":["الغول دخان"],"lines":[{"item":"وينستون","quantity":1,"unit":"كروز","amount":273}]},
                   {"date":"2027-01-03","supplier":"شراء نقدي","lines":[{"item":"فحم","quantity":5,"unit":"حبة","amount":40}]}]}
        """;

    private static readonly DateOnly Saturday = new(2027, 1, 2);

    private static PurchasePlanView View(DateOnly today) => JaafarPurchasePlan.View(JaafarPurchasePlan.Parse(Body),
        [new("الغول دخان", Saturday, 390m, 300m), new("رواتب", Saturday, 1970m, 1970m), new("غيره", Saturday, 99m, 99m)],
        new Dictionary<DateOnly, decimal> { [Saturday] = 620m }, today, DateTime.UtcNow);

    [Fact]
    public void Cash_RunsDayByDay_AndActualsStayBesideThePlan()
    {
        var view = View(Saturday);
        Assert.Equal((1000m, 350m, 410m, 240m, 620m), (view.Days[0].Opening, view.Days[0].Due, view.Days[0].Purchases, view.Days[0].Closing, view.Days[0].Sales));
        Assert.Equal((640m, 0m, 313m, 327m, null), (view.Days[1].Opening, view.Days[1].Due, view.Days[1].Purchases, view.Days[1].Closing, view.Days[1].Sales));
        // الرواتب دُفعت قبل يوم Since، والمتفرقات بلا تاجر في الكشف.
        Assert.Equal([300m, 0m, null], view.Days[0].Dues.Select(due => due.Paid));
        Assert.Equal([new("الغول", 683m, 390m, 300m), new("شراء نقدي", 40m, null, null)], view.Suppliers);
    }

    [Fact]
    public void Text_HasTheOrdersAndTheActuals()
    {
        var text = JaafarPurchasePlan.Text(View(Saturday));
        Assert.Contains("2027-01-02|1000|350|410|240|400|700|620", text);
        Assert.Contains("2027-01-02|الغول|0285|ال ام|1.5|كروز|410|0|1.8", text);
        Assert.Contains("شراء نقدي|40|غير معروف|غير معروف", text);
        Assert.DoesNotContain("انتهت مدة الخطة", text);
        Assert.Contains("انتهت مدة الخطة", JaafarPurchasePlan.Text(View(Saturday.AddDays(9))));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"title":"خطة","openingCash":1,"days":[],"orders":[]}""")]
    [InlineData("""{"title":5}""")]
    public void BadBody_IsRefused(string body) => Assert.Throws<AiAssistantException>(() => JaafarPurchasePlan.Parse(body));

    [Fact]
    public void OnlyTheManagerAndFullData_SeeIt()
    {
        var today = JaafarAccess.Today();
        Assert.True(JaafarEndpoints.SeesPlan(null));
        Assert.True(JaafarEndpoints.SeesPlan(new(true, 5m, today, null, false, true)));
        Assert.False(JaafarEndpoints.SeesPlan(new(true, 5m, today, null, true)));
        Assert.False(JaafarEndpoints.SeesPlan(new(true, 5m, today.AddDays(-5), today.AddDays(-1), false, true)));
    }
}

/// <summary>على قاعدة مركز حقيقية (تُتخطى بلا SQL Server).</summary>
public sealed class JaafarPurchasePlanStoreTests
{
    [Fact]
    public async Task LatestPlan_IsRead_WithTheLedger()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("JaafarPurchasePlan");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var caller = new AiCaller(FollowerCentralDatabase.User, "المدير", FollowerCentralDatabase.Business);
        Assert.Equal(JaafarPurchasePlan.None, await JaafarPurchasePlan.RunAsync(central, caller, CancellationToken.None));
        Assert.False(await JaafarPurchasePlan.ExistsAsync(central, caller.BusinessId, CancellationToken.None));

        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.PurchasePlans (BusinessID, Body) VALUES (@business, N'{}'), (NEWID(), N'{}'), (@business, @body);
            INSERT INTO dbo.SupplierLedger (EntryID, BusinessID, BranchID, SupplierName, SupplierKey, EntryType, Amount, EntryDate)
            VALUES (NEWID(), @business, @branch, N'الغول دخان', N'الغول دخان', N'Invoice', 390, '2027-01-02'),
                   (NEWID(), @business, @branch, N'الغول دخان', N'الغول دخان', N'Payment', -300, '2027-01-03'),
                   (NEWID(), @business, @branch, N'الغول دخان', N'الغول دخان', N'Invoice', 777, '2027-01-01');
            """, central))
        {
            insert.Parameters.AddWithValue("@business", caller.BusinessId);
            insert.Parameters.AddWithValue("@branch", FollowerCentralDatabase.Branch);
            insert.Parameters.AddWithValue("@body", JaafarPurchasePlanRulesTests.Body);
            await insert.ExecuteNonQueryAsync();
        }

        Assert.True(await JaafarPurchasePlan.ExistsAsync(central, caller.BusinessId, CancellationToken.None));
        Assert.Contains("الغول|683|390|300", await JaafarPurchasePlan.RunAsync(central, caller, CancellationToken.None));
    }
}
