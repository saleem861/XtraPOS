using XtraPOS.Api.Setup;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class BranchAgentLicenseOutcomeTests
{
    [Fact]
    public void SanitizeKeepsKnownStatesOnly()
    {
        Assert.Null(BranchAgentLicenseOutcome.Sanitize(null));
        Assert.Null(BranchAgentLicenseOutcome.Sanitize(new BranchAgentLicenseOutcome("other", "شركة", "WAHDA-7K2Q", null)));

        var activated = BranchAgentLicenseOutcome.Sanitize(new BranchAgentLicenseOutcome("activated", " شركة ", " WAHDA-7K2Q ", ""));
        Assert.NotNull(activated);
        Assert.Equal("شركة", activated!.CompanyName);
        Assert.Equal("WAHDA-7K2Q", activated.JoinCode);
        Assert.Null(activated.Message);
    }

    [Fact]
    public void SanitizeClipsLongText()
    {
        var outcome = BranchAgentLicenseOutcome.Sanitize(new BranchAgentLicenseOutcome("failed", new string('ش', 300), new string('X', 80), new string('م', 900)));
        Assert.Equal(200, outcome!.CompanyName!.Length);
        Assert.Equal(40, outcome.JoinCode!.Length);
        Assert.Equal(500, outcome.Message!.Length);
    }

    [Fact]
    public void LicenseNoteKeepsTheOldCompletionText()
    {
        Assert.Equal("", BranchAgentWorker.LicenseNote(null));
        Assert.Contains("رمز الشركة: WAHDA-7K2Q", BranchAgentWorker.LicenseNote(new BranchAgentLicenseOutcome("activated", "شركة", "WAHDA-7K2Q", null)));
        Assert.Equal(" تم تفعيل الترخيص.", BranchAgentWorker.LicenseNote(new BranchAgentLicenseOutcome("activated", "شركة", null, null)));
        Assert.Contains("لم يُفعَّل الترخيص بعد: تعذر الاتصال بالموقع.", BranchAgentWorker.LicenseNote(new BranchAgentLicenseOutcome("failed", "شركة", null, "تعذر الاتصال بالموقع.")));
    }
}
