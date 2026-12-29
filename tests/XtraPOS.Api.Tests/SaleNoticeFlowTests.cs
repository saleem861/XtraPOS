using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>من يبيع ولم يسجل حضوره، على مركز حقيقي. تحتاج SQL Server محلياً وإلا تُتخطى.</summary>
[Collection("MigrationGate")]
public sealed class SaleNoticeFlowTests
{
    private static readonly PosDeviceContext Till = FollowerCentralDatabase.Actor;
    private static readonly PosDeviceContext Phone = Till with { DeviceId = Guid.NewGuid() };

    private sealed class PushService : HttpMessageHandler, IHttpClientFactory
    {
        public HttpStatusCode Answer = HttpStatusCode.Created;
        public List<string> Sent { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(Answer));
        }
    }

    private sealed class Shop(FollowerCentralDatabase central) : IAsyncDisposable
    {
        public PushService Push { get; } = new();
        public AttendanceService Attendance { get; } = new(central.Connections, FollowerCentralFlowTests.Endpoints(central), NullLogger<AttendanceService>.Instance);

        public Task<JsonElement> RunAsync(Func<SaleNoticeService, Task<object>> action) => central.AsFollowerAsync(async () =>
            JsonSerializer.SerializeToElement(await action(new SaleNoticeService(Attendance, Push, NullLogger<SaleNoticeService>.Instance)), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        public async Task<bool> ShowsAsync() => (await RunAsync(service => service.StartAsync(Till, default))).GetProperty("show").GetBoolean();
        public Task PunchAsync(string action) => central.AsFollowerAsync(() => Attendance.PunchAsync(Phone, new(action, Guid.NewGuid(), null, null, null), default));
        public Task SettingAsync(string key, bool on) => central.AsFollowerAsync(() => Attendance.SaveSettingsAsync(Till, true, new Dictionary<string, AttendanceSettingValue> { [key] = new(on, null) }, null, null, null, default));
        /// <summary>زميل داوم من قبل: المنشأة تستعمل «دوامي».</summary>
        public Task InUseAsync() => central.ExecuteAsync(
            $"INSERT INTO dbo.StaffAttendance (AttendanceID, BusinessID, EmployeeID, EmployeeName, BranchID, BranchName, WorkDate, InAt, OutAt, InSource, OutSource, CreatedByID, CreatedByName) VALUES (NEWID(), '{Till.BusinessId}', NEWID(), N'زميل', '{Till.BranchId}', N'', DATEADD(DAY, -3, SYSUTCDATETIME()), DATEADD(DAY, -3, SYSUTCDATETIME()), DATEADD(HOUR, -70, SYSUTCDATETIME()), N'Punch', N'Punch', NEWID(), N'زميل');");

        public Task LinkPhoneAsync(string name = "a")
        {
            using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var point = WebPush.Encode(WebPush.Point(key.ExportParameters(false)));
            return RunAsync(service => service.SubscribeAsync(Phone, new($"https://fcm.googleapis.com/fcm/send/{name}", point, WebPush.Encode(RandomNumberGenerator.GetBytes(16))), default));
        }

        public ValueTask DisposeAsync() => central.DisposeAsync();
    }

    private static async Task<Shop?> OpenAsync(string name) => await FollowerCentralDatabase.CreateAsync(name) is { } central ? new Shop(central) : null;

    [Fact]
    public async Task Rings_the_phone_once_and_stays_quiet_after_ignoring()
    {
        if (await OpenAsync("SaleNoticeOnce") is not { } shop) return;
        await using var _ = shop;
        await shop.LinkPhoneAsync();
        Assert.False(await shop.ShowsAsync());
        await shop.InUseAsync();
        Assert.True(await shop.ShowsAsync());
        Assert.True(await shop.ShowsAsync());
        Assert.Single(shop.Push.Sent);
        await shop.RunAsync(service => service.DismissAsync(Till, default));
        Assert.False(await shop.ShowsAsync());
        Assert.Equal(1, (await shop.RunAsync(service => service.AskPhoneAsync(Till, default))).GetProperty("phones").GetInt32());
        // البيع من الجوال نفسه: التنبيه أمامه، فلا يرن.
        Assert.Equal(0, (await shop.RunAsync(service => service.AskPhoneAsync(Phone, default))).GetProperty("phones").GetInt32());
    }

    [Fact]
    public async Task Says_nothing_once_present_even_after_leaving()
    {
        if (await OpenAsync("SaleNoticePresent") is not { } shop) return;
        await using var _ = shop;
        await shop.InUseAsync();
        Assert.True(await shop.ShowsAsync());
        Assert.False((await shop.RunAsync(service => service.CheckAsync(Till, default))).GetProperty("present").GetBoolean());
        await shop.PunchAsync("in");
        var check = await shop.RunAsync(service => service.CheckAsync(Till, default));
        Assert.True(check.GetProperty("present").GetBoolean());
        Assert.Equal(JsonValueKind.String, check.GetProperty("inAt").ValueKind);
        Assert.False(await shop.ShowsAsync());
        await shop.PunchAsync("out");
        Assert.False(await shop.ShowsAsync());
    }

    [Theory]
    [InlineData("mustPunch")]
    [InlineData("saleNotice")]
    [InlineData("enabled")]
    public async Task Exempt_employee_is_never_alerted(string setting)
    {
        if (await OpenAsync($"SaleNotice{setting}") is not { } shop) return;
        await using var _ = shop;
        await shop.LinkPhoneAsync();
        await shop.InUseAsync();
        await shop.SettingAsync(setting, false);
        Assert.False(await shop.ShowsAsync());
        Assert.Empty(shop.Push.Sent);
    }

    [Fact]
    public async Task A_phone_that_cancelled_is_forgotten()
    {
        if (await OpenAsync("SaleNoticeGone") is not { } shop) return;
        await using var _ = shop;
        await shop.LinkPhoneAsync();
        shop.Push.Answer = HttpStatusCode.Gone;
        Assert.Equal(0, (await shop.RunAsync(service => service.AskPhoneAsync(Till, default))).GetProperty("phones").GetInt32());
        await shop.RunAsync(service => service.AskPhoneAsync(Till, default));
        Assert.Single(shop.Push.Sent);
    }
}
