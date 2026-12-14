using XtraPOS.Api.Platform;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>QR ربط جهاز من صفحة البائع (طلب المالك 14 ديسمبر 2026): تذكرة قصيرة لجهاز واحد.</summary>
public sealed class DeviceLinkQrTests
{
    [Fact]
    public void LinkTicketHasItsOwnPrefixAndExpiresInTenMinutes()
    {
        var (ticket, expiresAt) = CompanyCentralResolver.IssueLinkTicket(Guid.NewGuid());
        Assert.StartsWith(CompanyCentralResolver.LinkTicketPrefix, ticket);
        Assert.Matches("^XQ-[A-Za-z0-9_-]{16,64}$", ticket);
        Assert.True(CompanyCentralResolver.IsLinkTicket(ticket));
        Assert.InRange(expiresAt, DateTime.UtcNow.AddMinutes(9), DateTime.UtcNow.AddMinutes(10).AddSeconds(5));
    }

    [Fact]
    public void LinkTicketOpensOnlyOneDevice()
    {
        var (ticket, _) = CompanyCentralResolver.IssueLinkTicket(Guid.NewGuid());
        Assert.True(CompanyCentralResolver.ClaimLinkTicket(ticket));
        Assert.False(CompanyCentralResolver.ClaimLinkTicket(ticket));
    }

    [Fact]
    public void OnlyIssuedLinkTicketsCanBeClaimed()
    {
        Assert.False(CompanyCentralResolver.ClaimLinkTicket("XQ-not-issued-0123456789abcdef"));
        Assert.False(CompanyCentralResolver.ClaimLinkTicket(CompanyCentralResolver.IssueFollowerTicket(Guid.NewGuid())));
        Assert.False(CompanyCentralResolver.ClaimLinkTicket("XJ-ABCD-EFGH"));
        Assert.False(CompanyCentralResolver.ClaimLinkTicket(null));
        Assert.False(CompanyCentralResolver.IsLinkTicket("XT-anything"));
    }
}
