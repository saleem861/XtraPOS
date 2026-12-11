using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

public class EmployeeLoginRulesTests
{
    private static readonly Guid Branch = Guid.NewGuid();
    private static readonly DateTime Created = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static MirrorUser User(Guid id, string username, string? number, string hash = "h", string? role = RoleCodes.User, bool active = true) =>
        new(id, username, username.ToUpperInvariant(), username, null, number, hash, active, false, Created, null, role);

    [Fact]
    public void Login_list_orders_numbers_and_prefers_the_short_name()
    {
        var list = LoginEmployeeList.Build(
        [
            ("12", "طارق", "طارق دعاس"),
            ("3", null, "عبدالله ريان"),
            (" 3 ", "مكرر", null),
            ("", "بلا رقم", null),
            ("101", "  ", "  سليم  "),
        ]);

        Assert.Equal(["3", "12", "101"], list.Select(item => item.Number));
        Assert.Equal(["عبدالله ريان", "طارق", "سليم"], list.Select(item => item.Name));
    }

    [Fact]
    public void Mirror_adds_central_employees_missing_from_the_branch_with_their_access()
    {
        var id = Guid.NewGuid();
        var plan = BranchUserMirror.Plan(
            [User(id, "tareq", "12")],
            [],
            [new MirrorAccess(id, Branch, true), new MirrorAccess(id, Guid.NewGuid(), true)],
            [],
            [Branch]);

        Assert.Single(plan.Insert);
        Assert.Equal([(id, RoleCodes.User)], plan.Roles);
        Assert.Equal([new MirrorAccess(id, Branch, true)], plan.AccessInsert);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void Mirror_updates_only_changed_employees()
    {
        var same = Guid.NewGuid();
        var changed = Guid.NewGuid();
        var plan = BranchUserMirror.Plan(
            [User(same, "a1", "1"), User(changed, "b1", "2", hash: "new", role: RoleCodes.Supervisor)],
            [User(same, "a1", "1"), User(changed, "b1", "2", hash: "old")],
            [new MirrorAccess(same, Branch, false)],
            [new MirrorAccess(same, Branch, true)],
            [Branch]);

        Assert.Equal([changed], plan.Update.Select(user => user.UserId));
        Assert.Equal([(changed, RoleCodes.Supervisor)], plan.Roles);
        Assert.Equal([new MirrorAccess(same, Branch, false)], plan.AccessUpdate);
        Assert.Empty(plan.Insert);
    }

    [Fact]
    public void Mirror_skips_an_employee_whose_number_belongs_to_another_branch_user()
    {
        var central = Guid.NewGuid();
        var plan = BranchUserMirror.Plan(
            [User(central, "new-user", "12")],
            [User(Guid.NewGuid(), "old-user", "12")],
            [new MirrorAccess(central, Branch, true)],
            [],
            [Branch]);

        Assert.Empty(plan.Insert);
        Assert.Empty(plan.AccessInsert);
        Assert.Equal([central], plan.Conflicts);
        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void Mirror_is_empty_when_the_branch_already_matches()
    {
        var id = Guid.NewGuid();
        var plan = BranchUserMirror.Plan(
            [User(id, "a1", "1")],
            [User(id, "a1", "1")],
            [new MirrorAccess(id, Branch, true)],
            [new MirrorAccess(id, Branch, true)],
            [Branch]);

        Assert.True(plan.IsEmpty);
    }
}
