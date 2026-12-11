using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Printing;
using System.Runtime.Versioning;

namespace XtraPOS.Api.Devices;

public sealed record LocalPrinterInfo(string Name, bool IsDefault, IReadOnlyList<string> PaperSources);

public sealed record LocalPrinterList(bool Supported, string? Message, IReadOnlyList<LocalPrinterInfo> Printers);

/// <summary>Method: "emptyPrint" (مستند فارغ على مصدر No Cut No Feed، كالقديم) أو "raw" (أمر ESC/POS مباشر عبر الطابعة).</summary>
public sealed record OpenDrawerRequest(string? PrinterName, string? PaperSource, string? Method = null);

/// <summary>Unsupported: الجهاز ليس عليه برنامج الفرع (أو ليس ويندوز)، فتطبع الواجهة من المتصفح بدلاً منه.</summary>
public sealed record OpenDrawerResult(bool Ok, string Message, string? PrinterName = null, string? PaperSource = null, bool Unsupported = false);

public sealed record ReceiptPrintLine(string Name, string Quantity, string UnitPrice, string Total);

public sealed record ReceiptPrintPayment(string Method, string Amount, string? TenderedAmount, string ChangeAmount);

public sealed record ReceiptPrintRequest(
    string? PrinterName,
    string? PaperSource,
    string? PaperWidth,
    string BusinessName,
    string BranchName,
    string CashierName,
    long? SaleNumber,
    string When,
    string? CustomerName,
    IReadOnlyList<ReceiptPrintLine>? Lines,
    string? DiscountTotal,
    string Total,
    IReadOnlyList<ReceiptPrintPayment>? Payments,
    bool Test = false);

/// <summary>
/// طابعة الوصولات ودرج النقود على جهاز الكاشير، بطريقة النظام القديم (PrintModule):
/// - فتح الدرج (PrintNoCutNoFeed): مستند فارغ على مصدر الورق «No Cut No Feed»، فلا يخرج ورق ويفتح الدرج.
/// - الوصل (Print): يُرسم ويُرسل مباشرة إلى الطابعة على مصدر «Cut/Feed» دون نافذة طباعة.
///
/// يعمل داخل برنامج الفرع على ويندوز فقط. الفرق عن القديم: تُحفظ الطابعة ومصدر الورق بالاسم لا برقم
/// الترتيب، وإن لم يُحدَّدا تُختار تلقائياً بقاعدة القديم نفسها.
/// </summary>
public static class LocalPrinterService
{
    public const string NotSupportedMessage = "الطباعة المباشرة وفتح الدرج يعملان فقط على جهاز الكاشير الذي عليه برنامج الفرع (ويندوز).";

    // قراءة كل الطابعات ومصادر ورقها بطيئة (تسأل تعريف كل طابعة)، فتُحفظ مؤقتاً حتى لا يتأخر فتح الدرج.
    private static readonly TimeSpan CacheLife = TimeSpan.FromMinutes(10);
    private static readonly object CacheLock = new();
    private static (DateTime At, IReadOnlyList<LocalPrinterInfo> Printers)? cache;
    private static readonly ConcurrentDictionary<string, IReadOnlyList<string>> SourceCache = new(StringComparer.OrdinalIgnoreCase);

    public static LocalPrinterList List()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new LocalPrinterList(false, NotSupportedMessage, []);
        }

        try
        {
            return new LocalPrinterList(true, null, Printers(refresh: true));
        }
        catch (Exception exception)
        {
            return new LocalPrinterList(false, $"تعذر قراءة الطابعات: {exception.Message}", []);
        }
    }

    public static OpenDrawerResult OpenDrawer(OpenDrawerRequest request)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new OpenDrawerResult(false, NotSupportedMessage, Unsupported: true);
        }

        try
        {
            var (printer, sources) = Resolve(request.PrinterName, preferNoCutNoFeed: true);
            if (printer is null)
            {
                return new OpenDrawerResult(false, "لا توجد طابعة معرّفة على هذا الجهاز.");
            }

            if (string.Equals(request.Method, "raw", StringComparison.OrdinalIgnoreCase))
            {
                RawPrinter.Send(printer, RawPrinter.DrawerKick);
                return new OpenDrawerResult(true, "تم إرسال أمر فتح الدرج مباشرة إلى الطابعة.", printer);
            }

            var source = PickPaperSource(sources, request.PaperSource);
            Print(printer, source, (graphics, bounds) =>
            {
                // كالقديم: صفحة بيضاء بلا محتوى، فلا يخرج ورق على مصدر No Cut No Feed.
                graphics.FillRectangle(Brushes.White, bounds);
                return false;
            });
            return new OpenDrawerResult(true, "تم إرسال أمر الطباعة الفارغ لفتح الدرج.", printer, source);
        }
        catch (Exception exception)
        {
            return new OpenDrawerResult(false, $"تعذر فتح الدرج: {exception.Message}");
        }
    }

    public static OpenDrawerResult PrintReceipt(ReceiptPrintRequest request)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new OpenDrawerResult(false, NotSupportedMessage, Unsupported: true);
        }

        try
        {
            var (printer, sources) = Resolve(request.PrinterName, preferNoCutNoFeed: false);
            if (printer is null)
            {
                return new OpenDrawerResult(false, "لا توجد طابعة معرّفة على هذا الجهاز.");
            }

            var source = PickCutFeedSource(sources, request.PaperSource);
            var rows = ReceiptLayout.Build(request);
            var next = 0;
            Print(printer, source, (graphics, bounds) =>
            {
                next = ReceiptLayout.Draw(graphics, bounds, rows, next, request.PaperWidth == "58" ? 58 : 80);
                return next < rows.Count;
            });
            return new OpenDrawerResult(true, "أُرسل الوصل إلى الطابعة.", printer, source);
        }
        catch (Exception exception)
        {
            return new OpenDrawerResult(false, $"تعذرت طباعة الوصل: {exception.Message}");
        }
    }

    private static string Normalize(string value) => new(value.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());

    /// <summary>كالقديم (Like "*No Cut*" و"*No Feed*")، مع قبول الكتابة دون مسافة مثل NoCut وNoFeed.</summary>
    public static bool IsNoCutNoFeed(string sourceName)
    {
        var name = Normalize(sourceName);
        return name.Contains("nocut", StringComparison.Ordinal) && name.Contains("nofeed", StringComparison.Ordinal);
    }

    /// <summary>كالقديم (Like "*Document?Cut?*"): مصدر يطبع المستند ثم يقص، وليس «No Cut».</summary>
    public static bool IsCutFeed(string sourceName)
    {
        var name = Normalize(sourceName);
        return name.Contains("document", StringComparison.Ordinal)
            && name.Contains("cut", StringComparison.Ordinal)
            && !name.Contains("nocut", StringComparison.Ordinal);
    }

    /// <summary>
    /// الطابعة المحفوظة إن وُجدت، وإلا أول طابعة فيها مصدر «No Cut No Feed»، وإلا الطابعة الافتراضية، وإلا الأولى.
    /// </summary>
    public static LocalPrinterInfo? PickPrinter(IReadOnlyList<LocalPrinterInfo> printers, string? wanted)
    {
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var exact = printers.FirstOrDefault(printer => string.Equals(printer.Name, wanted.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return printers.FirstOrDefault(printer => printer.PaperSources.Any(IsNoCutNoFeed))
            ?? printers.FirstOrDefault(printer => printer.IsDefault)
            ?? printers.FirstOrDefault();
    }

    /// <summary>المصدر المحفوظ إن وُجد، وإلا «No Cut No Feed»، وإلا الأول (كالقديم)، وإلا لا شيء (مصدر الطابعة الافتراضي).</summary>
    public static string? PickPaperSource(IReadOnlyList<string> sources, string? wanted) =>
        Exact(sources, wanted) ?? sources.FirstOrDefault(IsNoCutNoFeed) ?? sources.FirstOrDefault();

    /// <summary>المصدر المحفوظ إن وُجد، وإلا مصدر «Document Cut»، وإلا الأول (كالقديم).</summary>
    public static string? PickCutFeedSource(IReadOnlyList<string> sources, string? wanted) =>
        Exact(sources, wanted) ?? sources.FirstOrDefault(IsCutFeed) ?? sources.FirstOrDefault();

    private static string? Exact(IReadOnlyList<string> sources, string? wanted) =>
        string.IsNullOrWhiteSpace(wanted)
            ? null
            : sources.FirstOrDefault(source => string.Equals(source, wanted.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// الطابعة المحفوظة تُستخدم مباشرة دون قراءة كل الطابعات (أسرع). «تلقائي» يقرأ القائمة المحفوظة مؤقتاً.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static (string? Printer, IReadOnlyList<string> Sources) Resolve(string? wanted, bool preferNoCutNoFeed)
    {
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var name = wanted.Trim();
            if (SourceCache.ContainsKey(name) || new PrinterSettings { PrinterName = name }.IsValid)
            {
                return (name, SourcesOf(name));
            }
        }

        var printers = Printers(refresh: false);
        var picked = preferNoCutNoFeed
            ? PickPrinter(printers, null)
            : printers.FirstOrDefault(printer => printer.PaperSources.Any(IsNoCutNoFeed) || printer.PaperSources.Any(IsCutFeed))
                ?? PickPrinter(printers, null);
        return (picked?.Name, picked?.PaperSources ?? []);
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<LocalPrinterInfo> Printers(bool refresh)
    {
        lock (CacheLock)
        {
            if (!refresh && cache is { } kept && DateTime.UtcNow - kept.At < CacheLife)
            {
                return kept.Printers;
            }
        }

        var defaultName = new PrinterSettings().PrinterName;
        var result = new List<LocalPrinterInfo>();
        foreach (string name in PrinterSettings.InstalledPrinters)
        {
            var sources = ReadSources(name);
            SourceCache[name] = sources;
            result.Add(new LocalPrinterInfo(name, string.Equals(name, defaultName, StringComparison.OrdinalIgnoreCase), sources));
        }

        lock (CacheLock)
        {
            cache = (DateTime.UtcNow, result);
        }

        return result;
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> SourcesOf(string printer) =>
        SourceCache.TryGetValue(printer, out var known) ? known : SourceCache[printer] = ReadSources(printer);

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> ReadSources(string printer)
    {
        var settings = new PrinterSettings { PrinterName = printer };
        var sources = new List<string>();
        if (settings.IsValid)
        {
            foreach (PaperSource source in settings.PaperSources)
            {
                if (!string.IsNullOrWhiteSpace(source.SourceName))
                {
                    sources.Add(source.SourceName);
                }
            }
        }

        return sources;
    }

    /// <summary>كالقديم: PrintDocument على مصدر الورق المختار، بلا نافذة طباعة. draw تعيد true إن بقيت صفحات.</summary>
    [SupportedOSPlatform("windows")]
    private static void Print(string printerName, string? sourceName, Func<Graphics, Rectangle, bool> draw)
    {
        using var document = new PrintDocument
        {
            DocumentName = "VellPOS",
            PrintController = new StandardPrintController(),
        };
        document.PrinterSettings.PrinterName = printerName;
        if (!document.PrinterSettings.IsValid)
        {
            throw new InvalidOperationException($"الطابعة «{printerName}» غير متاحة.");
        }

        if (sourceName is not null)
        {
            foreach (PaperSource source in document.PrinterSettings.PaperSources)
            {
                if (string.Equals(source.SourceName, sourceName, StringComparison.OrdinalIgnoreCase))
                {
                    document.DefaultPageSettings.PaperSource = source;
                    break;
                }
            }
        }

        document.PrintPage += (_, args) => args.HasMorePages = draw(args.Graphics!, args.PageBounds);
        document.Print();
    }
}
