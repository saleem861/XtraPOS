using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>المالك 26 ديسمبر 2026: موبايل أُعيد ربطه يرجع لرقمه واسمه، ولا يخرج الموظف من الموبايل إلا كل أسبوع.</summary>
public sealed class FollowerRelinkTests
{
    [Theory]
    [InlineData("Android")]
    [InlineData("iOS")]
    public void PhoneSignInLastsAWeekAndSurvivesClosingTheBrowser(string platform)
    {
        var now = DateTimeOffset.UtcNow;
        var properties = CentralHostRules.SignInProperties(platform, now);
        Assert.True(properties.IsPersistent);
        Assert.Equal(now.AddDays(7), properties.ExpiresUtc!.Value, TimeSpan.FromSeconds(1));
        Assert.False(properties.AllowRefresh);
    }

    [Fact]
    public void SharedComputerKeepsTheShortSession()
    {
        var properties = CentralHostRules.SignInProperties("Windows", DateTimeOffset.UtcNow);
        Assert.False(properties.IsPersistent);
        Assert.Null(properties.ExpiresUtc);
    }

    [Fact]
    public void DeviceCookieReturnsTheLinkAndRejectsAnythingElse()
    {
        var provider = new EphemeralDataProtectionProvider();
        var device = Guid.NewGuid();
        Assert.Equal((device, "token"), FollowerDeviceCookie.Unprotect(provider, FollowerDeviceCookie.Protect(provider, device, "token")));
        Assert.Null(FollowerDeviceCookie.Unprotect(provider, null));
        Assert.Null(FollowerDeviceCookie.Unprotect(provider, "tampered"));
        Assert.Null(FollowerDeviceCookie.Unprotect(new EphemeralDataProtectionProvider(), FollowerDeviceCookie.Protect(provider, device, "token")));
    }

    [Fact]
    public async Task APhoneComesBackToItsOwnPoint()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("Relink");
        if (database is null) return;
        await using var central = await database.OpenAsync();
        var none = CancellationToken.None;
        var owner = FollowerCentralDatabase.User;
        var other = Guid.NewGuid();
        await ExecuteAsync(central, $"""
            INSERT INTO dbo.Users (UserID, Username, NormalizedUsername, DisplayName, PasswordHash, IsActive, MustChangePassword, CreatedAt)
            VALUES ('{other}', N'other', N'OTHER', N'موظف آخر', N'x', 1, 0, SYSUTCDATETIME());
            """);
        var branches = await CentralHostIdentity.BranchesForAsync(central, owner, true, none);
        var branch = branches.Single(item => item.BranchId == FollowerCentralDatabase.Branch);

        var (phone, oldToken) = await CentralHostIdentity.RegisterAsync(central, branch, "موبايل الدكتور", "Android", owner, none);
        await CentralHostIdentity.RecordLoginAsync(central, phone.DeviceId, owner, none);
        var (theirs, _) = await CentralHostIdentity.RegisterAsync(central, branch, null, "Android", owner, none);
        await CentralHostIdentity.RecordLoginAsync(central, theirs.DeviceId, other, none);

        // الموظف يرى نقطته وحدها، والمدير يرى الكل ونقطته أولاً.
        Assert.Equal([phone.DeviceId], (await FollowerRelink.ListAsync(central, branches, owner, true, none)).Select(item => item.DeviceId));
        var all = await FollowerRelink.ListAsync(central, branches, owner, false, none);
        Assert.Equal([phone.DeviceId, theirs.DeviceId], all.Select(item => item.DeviceId));
        Assert.Equal([true, false], all.Select(item => item.Mine));

        var (back, newToken) = await FollowerRelink.ReturnAsync(central, branches, phone.DeviceId, owner, true, "iOS", none);
        Assert.Equal((phone.DeviceId, phone.PosNumber, "موبايل الدكتور", "iOS"), (back.DeviceId, back.PosNumber, back.DeviceName, back.Platform));
        Assert.Null(await CentralHostIdentity.ReadDeviceAsync(central, phone.DeviceId, oldToken, none));
        Assert.NotNull(await CentralHostIdentity.ReadDeviceAsync(central, phone.DeviceId, newToken, none));

        // نقطة غيره، أو موبايل يطلب من حاسوب: مرفوض.
        await Assert.ThrowsAsync<CentralHostException>(() => FollowerRelink.ReturnAsync(central, branches, theirs.DeviceId, owner, true, "Android", none));
        await Assert.ThrowsAsync<CentralHostException>(() => FollowerRelink.ReturnAsync(central, branches, phone.DeviceId, owner, false, "Windows", none));

        // «إعادة تهيئة النقطة» ثم الرجوع: نفس الرقم في السجل.
        await CentralHostIdentity.ReleaseAsync(central, back, none);
        Assert.Null(await CentralHostIdentity.ReadDeviceAsync(central, phone.DeviceId, newToken, none));
        var (again, _) = await FollowerRelink.ReturnAsync(central, branches, phone.DeviceId, owner, true, "Android", none);
        Assert.Equal(phone.PosNumber, again.PosNumber);

        // نقطة أوقفها المدير لا يُرجع إليها.
        await ExecuteAsync(central, $"UPDATE dbo.CentralPosRegistry SET Status = N'Stopped' WHERE DeviceID = '{phone.DeviceId}';");
        Assert.Empty(await FollowerRelink.ListAsync(central, branches, owner, true, none));
        await Assert.ThrowsAsync<CentralHostException>(() => FollowerRelink.ReturnAsync(central, branches, phone.DeviceId, owner, false, "Android", none));
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
