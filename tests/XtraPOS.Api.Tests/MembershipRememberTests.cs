using Microsoft.AspNetCore.DataProtection;
using XtraPOS.Api.Membership;
using Xunit;

namespace XtraPOS.Api.Tests;

public class MembershipRememberTests
{
    [Fact]
    public void RememberedPhoneReachesAWaitingCounterWithoutSignIn()
    {
        using var directory = new TempDirectory();
        var relay = new MembershipRelay(directory.Path);
        var now = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var token = MembershipTokens.CreateOpaqueToken();
        relay.TouchCounter(token, now);

        Assert.True(relay.CompleteCounterRemembered(token, "Google", "subject-1", "person@example.com", null, now.AddSeconds(5)));
        var view = relay.ReadCounter(token, now.AddSeconds(6));
        Assert.Equal("Verified", view?.Status);
        Assert.Equal("subject-1", view?.Subject);
        Assert.Equal("person@example.com", view?.Email);
    }

    [Fact]
    public void RememberedPhoneDoesNothingWhenTheCounterIsIdle()
    {
        using var directory = new TempDirectory();
        var relay = new MembershipRelay(directory.Path);
        var now = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var token = MembershipTokens.CreateOpaqueToken();
        relay.TouchCounter(token, now);

        Assert.False(relay.CompleteCounterRemembered(token, "Google", "subject-1", null, null, now.AddMinutes(5)));
        Assert.False(relay.CompleteCounterRemembered(MembershipTokens.CreateOpaqueToken(), "Google", "subject-1", null, null, now));
    }

    [Fact]
    public void CookieRoundTripsAndRejectsTampering()
    {
        var provider = new EphemeralDataProtectionProvider();
        var identity = new MembershipRememberedIdentity("Google", "subject-1", "person@example.com", "person@example.com");
        var value = MembershipRememberCookie.Protect(provider, identity);

        Assert.DoesNotContain("subject-1", value, StringComparison.Ordinal);
        Assert.Equal(identity, MembershipRememberCookie.Unprotect(provider, value));
        Assert.Null(MembershipRememberCookie.Unprotect(provider, value[..^4] + "AAAA"));
        Assert.Null(MembershipRememberCookie.Unprotect(provider, "garbage"));
        Assert.Null(MembershipRememberCookie.Unprotect(new EphemeralDataProtectionProvider(), value));
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "xtrapos-relay-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
