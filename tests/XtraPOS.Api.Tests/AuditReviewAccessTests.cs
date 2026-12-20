using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class AuditReviewAccessTests
{
    private static CurrentUserResponse User(params string[] roles) =>
        new() { Roles = roles.Select(code => new RoleInfo(code, code)).ToList() };

    [Fact]
    public void SupervisorGetsFullReview()
    {
        Assert.True(AuditReviewAccess.IsFullReviewer(User(RoleCodes.Supervisor), [PermissionCodes.CashDrawerReview]));
    }

    [Fact]
    public void AdministerGetsFullReview()
    {
        Assert.True(AuditReviewAccess.IsFullReviewer(User(), [PermissionCodes.SystemAdminister]));
        Assert.True(AuditReviewAccess.IsFullReviewer(User(RoleCodes.Admin), []));
    }

    [Fact]
    public void PlainReviewerStaysOnOwnBranch()
    {
        Assert.False(AuditReviewAccess.IsFullReviewer(User(RoleCodes.User), [PermissionCodes.CashDrawerReview]));
    }
}
