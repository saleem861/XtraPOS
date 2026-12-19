using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Setup;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>النقطة التابعة على الموقع العام: الموقع ينشر رمز نقطتها لصفحات العضوية بنفسه (بلا برنامج فرع).</summary>
public class SiteLoopbackTests
{
    [Fact]
    public void LocalAddressIsTheHttpAddressTheServerListensOn()
    {
        Assert.Equal(new Uri("http://127.0.0.1:5080/"), SiteLoopback.LocalAddress(["http://127.0.0.1:5080"]));
        Assert.Equal(new Uri("http://127.0.0.1:5000/"), SiteLoopback.LocalAddress(["https://localhost:5001", "http://0.0.0.0:5000"]));
        Assert.Equal(new Uri("http://127.0.0.1:80/"), SiteLoopback.LocalAddress(["http://+:80"]));
        Assert.Equal(new Uri("http://127.0.0.1:8080/"), SiteLoopback.LocalAddress(["http://*:8080"]));
        Assert.Equal(new Uri("http://127.0.0.1:8081/"), SiteLoopback.LocalAddress(["http://[::]:8081"]));
        Assert.Null(SiteLoopback.LocalAddress(["https://localhost:5001"]));
        Assert.Null(SiteLoopback.LocalAddress([]));
    }

    [Fact]
    public void OnlyTheSecretOfThisProcessIsAccepted()
    {
        var loopback = new SiteLoopback(new ServiceCollection().BuildServiceProvider());
        Assert.True(loopback.Accepts(loopback.Secret));
        Assert.False(loopback.Accepts(null));
        Assert.False(loopback.Accepts(""));
        Assert.False(loopback.Accepts(loopback.Secret[..^1]));
        Assert.False(loopback.Accepts(new SiteLoopback(new ServiceCollection().BuildServiceProvider()).Secret));
        Assert.Null(loopback.Client());
    }

    [Fact]
    public async Task FollowerRequestPublishesItsCounterThroughTheSiteItself()
    {
        var root = Path.Combine(Path.GetTempPath(), "site-loopback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<SiteLoopback>();
        await using var app = builder.Build();
        string? publishedToken = null;
        app.MapPost("/api/branch-agent/membership/counter", (HttpContext http, SharedCounterPublish request, SiteLoopback own) =>
        {
            var header = http.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || !own.Accepts(header["Bearer ".Length..])) return Results.Unauthorized();
            publishedToken = request.Token;
            return Results.NoContent();
        });
        await app.StartAsync();
        try
        {
            var loopback = app.Services.GetRequiredService<SiteLoopback>();
            var environment = new TestHost(root);
            var protection = new EphemeralDataProtectionProvider();
            var worker = new BranchAgentWorker(
                app.Services.GetRequiredService<IServiceScopeFactory>(),
                environment,
                protection,
                new LocalPosSessionStore(protection, environment),
                null,
                null,
                loopback);
            var token = MembershipTokens.CreateOpaqueToken();

            // خارج طلب النقطة التابعة (حاسوب بلا اتصال ببرنامج الفرع): لا نشر.
            Assert.False(await worker.PublishCounterAsync(token, null, CancellationToken.None, new MembershipCardDesign()));
            Assert.Null(publishedToken);

            var central = new SqlEndpointSettings(DatabaseRole.Central, "Remote", "127.0.0.1", null, 1433, "XtraPOS_Central_Test_Follower", "Sql", "sa", "x", true, true);
            CentralFollowerRoute.Set(new CentralFollowerRoute(central, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 7));
            try
            {
                Assert.True(await worker.PublishCounterAsync(token, null, CancellationToken.None, new MembershipCardDesign()));
            }
            finally
            {
                CentralFollowerRoute.Set(null);
            }

            Assert.Equal(token, publishedToken);
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(root, true);
        }
    }

    private sealed class TestHost(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "XtraPOS.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
