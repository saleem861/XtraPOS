using XtraPOS.Api.Cloud;
using XtraPOS.Api.Customers;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>التسجيل السحابي بلا قاعدة: الأسعار والأوامر والأكواد.</summary>
public class CloudRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 16, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Price_is_per_device_and_an_added_device_pays_the_days_left()
    {
        Assert.Equal(120m, CloudRules.Amount(3));
        Assert.Equal(20m, CloudRules.AddAmount(1, 15));
        Assert.Equal(40m, CloudRules.AddAmount(1, 38));
        Assert.Equal(2m, CloudRules.AddAmount(1, 0));
        Assert.Equal(14m, CloudRules.AddAmount(1, 10));
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(1, 3, true)]
    [InlineData(2, 1, false)]
    [InlineData(0, 1, false)]
    [InlineData(1, 51, false)]
    public void Every_point_needs_a_device(int points, int devices, bool allowed) =>
        Assert.Equal(allowed, CloudRules.CountsProblem(points, devices) is null);

    [Fact]
    public void Paying_early_keeps_the_days_left()
    {
        var today = new DateOnly(2026, 12, 30);
        Assert.Equal(new DateOnly(2027, 2, 6), CloudRules.Extend(new DateOnly(2027, 1, 6), today));
        Assert.Equal(new DateOnly(2027, 1, 30), CloudRules.Extend(new DateOnly(2026, 12, 1), today));
    }

    [Theory]
    [InlineData("اشتراك", CloudCommand.Subscribe)]
    [InlineData(" تجديدُ الاشتراك! ", CloudCommand.Subscribe)]
    [InlineData("إلغاء", CloudCommand.AskCancel)]
    [InlineData(CloudRules.ConfirmCancelText, CloudCommand.ConfirmCancel)]
    [InlineData(CloudRules.KeepText, CloudCommand.Keep)]
    [InlineData("جهاز جديد", CloudCommand.AddDevice)]
    [InlineData("إضافة جهاز", CloudCommand.AddDevice)]
    [InlineData("فرع جديد", CloudCommand.AddPoint)]
    [InlineData("نقطة جديدة", CloudCommand.AddPoint)]
    [InlineData("حالة", CloudCommand.Status)]
    [InlineData("نعم", CloudCommand.None)]
    [InlineData("بدي الغاء الطلبية لو سمحت", CloudCommand.None)]
    [InlineData(null, CloudCommand.None)]
    public void A_command_is_the_whole_message(string? text, CloudCommand expected) => Assert.Equal(expected, CloudRules.CommandOf(text));

    [Theory]
    [InlineData("إلغاء 2", CloudCommand.AskCancel, 2)]
    [InlineData("اشتراك ١٢", CloudCommand.Subscribe, 12)]
    [InlineData("جهاز جديد 1", CloudCommand.AddDevice, 1)]
    [InlineData("جهاز جديد", CloudCommand.AddDevice, null)]
    [InlineData("مرحبا 2", CloudCommand.None, 2)]
    public void A_command_may_name_the_shop_by_its_number(string text, CloudCommand expected, int? shop) => Assert.Equal((expected, shop), CloudRules.CommandWithShop(text));

    [Fact]
    public void Point_names_are_written_and_differ()
    {
        Assert.Null(CloudRules.PointNamesProblem(["المخزن", "الفرع الأول"]));
        Assert.NotNull(CloudRules.PointNamesProblem(["المخزن", " المخزن "]));
        Assert.NotNull(CloudRules.PointNamesProblem([" "]));
    }

    [Fact]
    public void Shop_names_are_cleaned()
    {
        Assert.Equal("بقالة النور", CloudRules.ShopName("  بقالة   النور "));
        Assert.Null(CloudRules.ShopName("ب"));
        Assert.Null(CloudRules.ShopName(new string('ب', 81)));
    }

    [Fact]
    public void Site_owner_edit_needs_an_end_date_after_the_start_and_keeps_points_and_working_devices()
    {
        var day = new DateOnly(2027, 1, 10);
        var edit = new CloudShopEdit("محل", true, day, day.AddMonths(1), 2, 3);
        Assert.Null(CloudRules.EditProblem(edit, 2, 3));
        Assert.Null(CloudRules.EditProblem(edit with { StartsOn = null }, 1, 0));
        // بلا نهاية للمدفوع فقط.
        Assert.Null(CloudRules.EditProblem(edit with { Paid = true, Until = null }, 1, 0));
        Assert.NotNull(CloudRules.EditProblem(edit with { Paid = false, Until = null }, 1, 0));
        Assert.NotNull(CloudRules.EditProblem(edit with { Until = day.AddDays(-1) }, 1, 0));
        Assert.NotNull(CloudRules.EditProblem(edit, 3, 0));
        Assert.NotNull(CloudRules.EditProblem(edit, 1, 4));
        Assert.NotNull(CloudRules.EditProblem(edit with { Devices = 1 }, 1, 0));
    }

    [Fact]
    public async Task The_first_message_verifies_its_sender_and_the_secret_id_is_not_in_the_link()
    {
        var entries = new CloudEntries();
        var started = entries.Start("972593676848", "10.0.0.1", DateTime.UtcNow)!;
        Assert.DoesNotContain(started.Id.ToString("N"), started.Link.Replace("-", ""));
        Assert.Contains(started.Code, Uri.UnescapeDataString(started.Link));
        var waiting = entries.WaitAsync(started.Id, TimeSpan.FromSeconds(8), CancellationToken.None);
        Assert.False(entries.Receive(new WhatsAppInboundMessage("+970591111111", "VN-AAAAAAAA"), DateTime.UtcNow));
        Assert.True(entries.Receive(new WhatsAppInboundMessage("+970591111111", $"فتح {started.Code}"), DateTime.UtcNow));
        Assert.Equal(new CloudEntryView("Verified", "0591111111", "+970591111111"), await waiting);
        Assert.False(entries.Receive(new WhatsAppInboundMessage("+970592222222", started.Code), DateTime.UtcNow));
        Assert.True(entries.Use(started.Id));
        Assert.False(entries.Use(started.Id));
    }

    [Fact]
    public void Unsent_codes_expire_and_one_address_cannot_fill_the_store()
    {
        var entries = new CloudEntries();
        var first = entries.Start("1", "10.0.0.1", Now)!;
        for (var index = 1; index < CloudEntries.MaxOpenPerAddress; index++) Assert.NotNull(entries.Start("1", "10.0.0.1", Now));
        Assert.Null(entries.Start("1", "10.0.0.1", Now));
        Assert.NotNull(entries.Start("1", "10.0.0.2", Now));
        Assert.Null(entries.Read(first.Id, Now.Add(CloudEntries.Lifetime)));
        Assert.NotNull(entries.Start("1", "10.0.0.1", Now.Add(CloudEntries.Lifetime)));
    }
}
