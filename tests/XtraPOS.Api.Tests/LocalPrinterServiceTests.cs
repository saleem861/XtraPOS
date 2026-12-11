using XtraPOS.Api.Devices;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class LocalPrinterServiceTests
{
    private static readonly LocalPrinterInfo Office = new("Microsoft Print to PDF", true, ["Automatically Select"]);
    private static readonly LocalPrinterInfo Receipt = new("POS-80", false, ["Document[Feed, Cut]", "Document[No Feed, No Cut]", "Page[Feed, Cut]"]);

    [Fact]
    public void Picks_the_saved_printer_or_the_one_with_a_no_cut_no_feed_source()
    {
        Assert.Equal("Microsoft Print to PDF", LocalPrinterService.PickPrinter([Office, Receipt], "microsoft print to pdf")!.Name);
        Assert.Equal("POS-80", LocalPrinterService.PickPrinter([Office, Receipt], null)!.Name);
        Assert.Equal("POS-80", LocalPrinterService.PickPrinter([Office, Receipt], "removed printer")!.Name);
        Assert.Equal("Microsoft Print to PDF", LocalPrinterService.PickPrinter([Office], "")!.Name);
        Assert.Null(LocalPrinterService.PickPrinter([], null));
    }

    [Fact]
    public void Picks_the_no_cut_no_feed_source_like_the_legacy_form()
    {
        Assert.Equal("Document[No Feed, No Cut]", LocalPrinterService.PickPaperSource(Receipt.PaperSources, null));
        Assert.Equal("Page[Feed, Cut]", LocalPrinterService.PickPaperSource(Receipt.PaperSources, "page[feed, cut]"));
        Assert.Equal("Automatically Select", LocalPrinterService.PickPaperSource(Office.PaperSources, null));
        Assert.Null(LocalPrinterService.PickPaperSource([], null));
    }

    [Fact]
    public void Reports_unsupported_off_windows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(LocalPrinterService.List().Supported);
        Assert.False(LocalPrinterService.OpenDrawer(new OpenDrawerRequest(null, null)).Ok);
    }
}
