using XtraPOS.Api.CentralHost;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class AppInstallTicketsTests
{
    [Fact]
    public void Ticket_is_redeemed_once()
    {
        var now = new DateTime(2026, 12, 19, 20, 0, 0, DateTimeKind.Utc);
        var device = Guid.NewGuid();
        var code = AppInstallTickets.Issue(device, "token-1", now);

        Assert.True(AppInstallTickets.IsCode(code));
        var first = AppInstallTickets.Redeem(code, now.AddMinutes(5));
        Assert.NotNull(first);
        Assert.Equal(device, first.Value.DeviceId);
        Assert.Equal("token-1", first.Value.DeviceToken);
        Assert.Null(AppInstallTickets.Redeem(code, now.AddMinutes(6)));
    }

    [Fact]
    public void Expired_or_malformed_ticket_is_refused()
    {
        var now = new DateTime(2026, 12, 19, 20, 0, 0, DateTimeKind.Utc);
        var code = AppInstallTickets.Issue(Guid.NewGuid(), "token-2", now);

        Assert.Null(AppInstallTickets.Redeem(code, now + AppInstallTickets.Lifetime + TimeSpan.FromSeconds(1)));
        Assert.Null(AppInstallTickets.Redeem("XI-short", now));
        Assert.Null(AppInstallTickets.Redeem(null, now));
        Assert.False(AppInstallTickets.IsCode("XQ-" + new string('a', 32)));
    }
}
