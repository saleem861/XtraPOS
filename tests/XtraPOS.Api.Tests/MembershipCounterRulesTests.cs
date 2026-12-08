using XtraPOS.Api.Membership;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class MembershipCounterRulesTests
{
    [Fact]
    public void ShowsTheEmailOrAShortAccountMark()
    {
        Assert.Equal("sa@gmail.com", MembershipCounterRules.AccountDisplay(" sa@gmail.com ", "123456789"));
        Assert.Equal("حساب …6789", MembershipCounterRules.AccountDisplay(null, "123456789"));
        Assert.Null(MembershipCounterRules.AccountDisplay(null, null));
    }

    [Fact]
    public void LinksOnlyAFreshAccountThatNoOtherCustomerOwns()
    {
        var now = new DateTime(2026, 12, 8, 18, 0, 0, DateTimeKind.Utc);
        var customer = Guid.NewGuid();
        Assert.Null(MembershipCounterRules.LinkBlock(now.AddMinutes(-3), now, null, customer));
        Assert.Null(MembershipCounterRules.LinkBlock(now.AddMinutes(-3), now, customer, customer));
        Assert.Equal("MEMBERSHIP_PROVIDER_CONFLICT", MembershipCounterRules.LinkBlock(now.AddMinutes(-3), now, Guid.NewGuid(), customer));
        Assert.Equal("MEMBERSHIP_QR_EXPIRED", MembershipCounterRules.LinkBlock(now.AddMinutes(-11), now, null, customer));
        Assert.Equal("MEMBERSHIP_QR_EXPIRED", MembershipCounterRules.LinkBlock(null, now, null, customer));
    }
}
