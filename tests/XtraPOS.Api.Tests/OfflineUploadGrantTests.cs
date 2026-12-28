using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>
/// 21 Dec 2026: the follower's service worker uploads offline sales in the background without a login cookie,
/// using a 7-day upload grant bound to the device and employee, accepted only on the four upload routes.
/// </summary>
public sealed class OfflineUploadGrantTests
{
    private static readonly IDataProtectionProvider Provider = new EphemeralDataProtectionProvider();
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();
    // The data protection library checks expiry against the real clock, so a fixed date fails 7 days later.
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void Grant_ReadsBackOnlyForTheSameDeviceAndBeforeExpiry()
    {
        var grant = OfflineUploadGrant.Issue(Provider, User, Device, Now);
        Assert.Equal(Now.AddDays(7), grant.ExpiresAt);
        Assert.Equal(User, OfflineUploadGrant.Read(Provider, grant.Token, Device, Now.AddDays(6)));
        Assert.Null(OfflineUploadGrant.Read(Provider, grant.Token, Guid.NewGuid(), Now));
        Assert.Null(OfflineUploadGrant.Read(Provider, grant.Token, Device, Now.AddDays(8)));
        Assert.Null(OfflineUploadGrant.Read(Provider, grant.Token + "x", Device, Now));
        Assert.Null(OfflineUploadGrant.Read(Provider, "", Device, Now));
    }

    [Theory]
    [InlineData("POST", "/api/pos/checkout", true)]
    [InlineData("POST", "/api/customers", true)]
    [InlineData("POST", "/api/customers/0b5d3a52-2f1c-4c55-9a0e-4b0a7c1d2e3f/membership/exception", true)]
    [InlineData("POST", "/api/transfers/0b5d3a52-2f1c-4c55-9a0e-4b0a7c1d2e3f/receive", true)]
    [InlineData("POST", "/api/transfers/0b5d3a52-2f1c-4c55-9a0e-4b0a7c1d2e3f/offline-send", true)]
    [InlineData("POST", "/api/transfers/0b5d3a52-2f1c-4c55-9a0e-4b0a7c1d2e3f/send", false)]
    [InlineData("GET", "/api/pos/checkout", false)]
    [InlineData("POST", "/api/customers/0b5d3a52-2f1c-4c55-9a0e-4b0a7c1d2e3f", false)]
    [InlineData("POST", "/api/cash/expenses", false)]
    [InlineData("POST", "/api/auth/offline-upload-grant", false)]
    public void UploadPaths_AreExactlyTheFourOutboxRoutes(string method, string path, bool expected)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        Assert.Equal(expected, OfflineUploadGrant.IsUploadPath(http.Request));
    }

    [Fact]
    public void Apply_SignsInTheGrantUser_OnlyForAFollowerUploadWithoutACookie()
    {
        var grant = OfflineUploadGrant.Issue(Provider, User, Device, Now);
        var http = Upload(grant.Token);
        OfflineUploadGrant.Apply(http, Provider, Now);
        Assert.True(http.User.Identity?.IsAuthenticated);
        Assert.Equal(User.ToString(), http.User.FindFirst(AuthClaimTypes.UserId)?.Value);
        Assert.Equal(Device.ToString(), http.User.FindFirst(AuthClaimTypes.DeviceId)?.Value);

        var notFollower = Upload(grant.Token);
        notFollower.Request.Headers.Remove("X-Device-Kind");
        OfflineUploadGrant.Apply(notFollower, Provider, Now);
        Assert.False(notFollower.User.Identity?.IsAuthenticated ?? false);

        var otherRoute = Upload(grant.Token);
        otherRoute.Request.Path = "/api/cash/expenses";
        OfflineUploadGrant.Apply(otherRoute, Provider, Now);
        Assert.False(otherRoute.User.Identity?.IsAuthenticated ?? false);
    }

    private static DefaultHttpContext Upload(string token)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Path = "/api/pos/checkout";
        http.Request.Headers["X-Device-Kind"] = "Follower";
        http.Request.Headers["X-Device-Id"] = Device.ToString();
        http.Request.Headers[OfflineUploadGrant.Header] = token;
        return http;
    }
}
