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
    public void Matches_paper_sources_written_with_or_without_spaces()
    {
        Assert.True(LocalPrinterService.IsNoCutNoFeed("Document[NoFeed, NoCut]"));
        Assert.True(LocalPrinterService.IsNoCutNoFeed("No Cut No Feed"));
        Assert.False(LocalPrinterService.IsNoCutNoFeed("Document[Feed, Cut]"));
        Assert.True(LocalPrinterService.IsCutFeed("Document[Cut]"));
        Assert.True(LocalPrinterService.IsCutFeed("Document[Feed, Cut]"));
        Assert.False(LocalPrinterService.IsCutFeed("Document[NoFeed, NoCut]"));
        Assert.Equal("Document[Feed, Cut]", LocalPrinterService.PickCutFeedSource(Receipt.PaperSources, null));
        Assert.Equal("Page[Feed, Cut]", LocalPrinterService.PickCutFeedSource(Receipt.PaperSources, "Page[Feed, Cut]"));
    }

    [Fact]
    public void Receipt_layout_lists_header_items_totals_and_change()
    {
        var rows = ReceiptLayout.Build(new ReceiptPrintRequest(
            "POS-80", null, "80", "متجر", "فرع نابلس", "كاشير", 12, "11/12/2026", null,
            [new ReceiptPrintLine("خبز", "2", "3.00", "6.00")],
            "0", "6.00",
            [new ReceiptPrintPayment("Cash", "6.00", "10.00", "4.00")]));
        Assert.Equal("متجر", rows[0].Right);
        Assert.Contains(rows, row => row.Right == "رقم الفاتورة" && row.Left == "12");
        Assert.Contains(rows, row => row.Right == "2 × 3.00" && row.Left == "6.00");
        Assert.Contains(rows, row => row.Right == "المجموع" && row.Left == "6.00 ₪");
        Assert.Contains(rows, row => row.Right == "الباقي" && row.Left == "4.00");
        Assert.DoesNotContain(rows, row => row.Right == "الخصم");
    }

    [Fact]
    public void Drawer_kick_pulses_both_drawer_pins()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(10, typeof(RawPrinter).GetField("DrawerKick")!.GetValue(null) is byte[] bytes ? bytes.Length : 0);
            return;
        }

        Assert.Equal(new byte[] { 0x1B, 0x70, 0x00, 0x19, 0xFA, 0x1B, 0x70, 0x01, 0x19, 0xFA }, RawPrinter.DrawerKick);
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
        Assert.False(LocalPrinterService.OpenDrawer(new OpenDrawerRequest("POS-80", null, "raw")).Ok);
        Assert.False(LocalPrinterService.PrintReceipt(new ReceiptPrintRequest(null, null, "80", "a", "b", "c", null, "", null, [], "0", "0", [])).Ok);
    }
}
