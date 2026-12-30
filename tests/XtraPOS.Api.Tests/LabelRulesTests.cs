using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Labels;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«طباعة الباركود»: عدد الملصقات من التوريد، سجل الطباعة، ودقة خطوط الباركود على الطابعة.</summary>
public sealed class LabelRulesTests
{
    [Theory]
    [InlineData(24, 1, 24)]
    [InlineData(100, 10, 10)]
    [InlineData(5, 10, 1)]
    [InlineData(2.75, 1, 2)]
    [InlineData(5000, 1, 999)]
    [InlineData(7, 0, 7)]
    public void Supply_quantity_becomes_a_whole_label_count(decimal quantity, decimal factor, int expected) =>
        Assert.Equal(expected, LabelRules.CountFromSupply(quantity, factor));

    private static LabelJobRequest Job(string status = "Sent", params int[] counts) =>
        new(Guid.NewGuid(), status, null, "رول 50×25", "TSC", counts.Select(count => new LabelJobLine(Guid.NewGuid(), "01", "صنف", null, count)).ToList());

    [Fact]
    public void Log_accepts_only_known_states_and_reasonable_counts()
    {
        Assert.Null(LabelRules.Validate(Job("Sent", 1, 999)));
        Assert.Null(LabelRules.Validate(Job("Window", 5)));
        Assert.NotNull(LabelRules.Validate(Job("Printed", 5)));
        Assert.NotNull(LabelRules.Validate(Job("Sent")));
        Assert.NotNull(LabelRules.Validate(Job("Sent", 0)));
        Assert.NotNull(LabelRules.Validate(Job("Sent", 1000)));
        Assert.NotNull(LabelRules.Validate(Job("Sent", 999, 999, 999, 999, 999, 999)));
        Assert.NotNull(LabelRules.Validate(Job("Sent", 1) with { JobId = Guid.Empty }));
    }

    [Fact]
    public void Narrowest_bar_is_a_whole_number_of_printer_dots_and_never_unreadable()
    {
        // 8 خانات زوجية في Code 128: ‏79 وحدة، على ملصق 50 ملم بدقة 203: نقطتان وأكثر لكل وحدة.
        Assert.Equal(3, LabelPrinter.ModuleDots(46, 79, 203));
        Assert.Equal(2, LabelPrinter.ModuleDots(46, 130, 203));
        Assert.Equal(0, LabelPrinter.ModuleDots(46, 200, 203));
        Assert.Equal(2, LabelPrinter.ModuleDots(46, 200, 300));
        Assert.Equal(11, LabelPrinter.ModuleDots(200, 79, 600));
        Assert.Equal(0, LabelPrinter.ModuleDots(46, 0, 203));
    }

    private static LabelPrintRequest Request(params IReadOnlyList<int>[] pages) => new(
        Guid.NewGuid(), "TSC", 105, 25, 50, 25, false, 0, 0, [new(1, 0), new(54, 0)], [new("bars", 2, 8, 46, 8, 0, 1)],
        [new("صنف", null, "₪ 12.00", "01231932", "211232")], pages);

    [Fact]
    public void Print_request_must_match_the_paper()
    {
        Assert.Null(LabelPrinter.Validate(Request([0, 0], [0, -1])));
        Assert.NotNull(LabelPrinter.Validate(Request()));
        Assert.NotNull(LabelPrinter.Validate(Request([0, 1])));
        Assert.NotNull(LabelPrinter.Validate(Request([0, 0, 0])));
        Assert.NotNull(LabelPrinter.Validate(Request([0]) with { PageWidth = float.NaN }));
        Assert.NotNull(LabelPrinter.Validate(Request([0]) with { Labels = [new("صنف", null, null, "1", "219")] }));
        Assert.Equal(827, LabelPrinter.Hundredths(210));
        Assert.Equal(1169, LabelPrinter.Hundredths(297));
    }

    [Fact]
    public void Followers_reach_the_central_items_and_the_log_table_is_embedded()
    {
        Assert.True(CentralFollowerRoute.IsSalePath("/api/labels/items"));
        Assert.True(CentralFollowerRoute.IsSalePath("/api/labels/jobs"));
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.LabelPrintJobs.sql");
        Assert.NotNull(stream);
    }
}
