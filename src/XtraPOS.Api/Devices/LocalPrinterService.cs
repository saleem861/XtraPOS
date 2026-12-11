using System.Drawing.Printing;
using System.Runtime.Versioning;

namespace XtraPOS.Api.Devices;

public sealed record LocalPrinterInfo(string Name, bool IsDefault, IReadOnlyList<string> PaperSources);

public sealed record LocalPrinterList(bool Supported, string? Message, IReadOnlyList<LocalPrinterInfo> Printers);

public sealed record OpenDrawerRequest(string? PrinterName, string? PaperSource);

public sealed record OpenDrawerResult(bool Ok, string Message, string? PrinterName = null, string? PaperSource = null);

/// <summary>
/// فتح درج النقود بطريقة النظام القديم (PrintModule.PrintNoCutNoFeed): مستند فارغ يُرسل إلى الطابعة
/// على مصدر الورق «No Cut No Feed»، فلا يخرج ورق ولا يُقص، ويرسل تعريف الطابعة نبضة فتح الدرج.
///
/// يعمل داخل برنامج الفرع على ويندوز فقط، لأن المتصفح لا يرى مصادر الورق ولا يرسل مستنداً فارغاً.
/// الفرق عن القديم: تُحفظ الطابعة ومصدر الورق بالاسم لا برقم الترتيب، وإن لم يُحدَّدا تُختار
/// الطابعة والمصدر تلقائياً بالقاعدة القديمة نفسها (اسم يحتوي «No Cut» و«No Feed»).
/// </summary>
public static class LocalPrinterService
{
    public const string NotSupportedMessage = "فتح الدرج بأمر طباعة فارغ يعمل فقط على جهاز الكاشير الذي عليه برنامج الفرع (ويندوز).";

    public static LocalPrinterList List()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new LocalPrinterList(false, NotSupportedMessage, []);
        }

        try
        {
            return new LocalPrinterList(true, null, ReadPrinters());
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
            return new OpenDrawerResult(false, NotSupportedMessage);
        }

        try
        {
            var printers = ReadPrinters();
            var printer = PickPrinter(printers, request.PrinterName);
            if (printer is null)
            {
                return new OpenDrawerResult(false, "لا توجد طابعة معرّفة على هذا الجهاز.");
            }

            var source = PickPaperSource(printer.PaperSources, request.PaperSource);
            SendEmptyJob(printer.Name, source);
            return new OpenDrawerResult(true, "تم إرسال أمر الطباعة الفارغ لفتح الدرج.", printer.Name, source);
        }
        catch (Exception exception)
        {
            return new OpenDrawerResult(false, $"تعذر فتح الدرج: {exception.Message}");
        }
    }

    /// <summary>كالقديم: المصدر الذي يحتوي اسمه «No Cut» و«No Feed» معاً.</summary>
    public static bool IsNoCutNoFeed(string sourceName) =>
        sourceName.Contains("No Cut", StringComparison.OrdinalIgnoreCase)
        && sourceName.Contains("No Feed", StringComparison.OrdinalIgnoreCase);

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
    public static string? PickPaperSource(IReadOnlyList<string> sources, string? wanted)
    {
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var exact = sources.FirstOrDefault(source => string.Equals(source, wanted.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return sources.FirstOrDefault(IsNoCutNoFeed) ?? sources.FirstOrDefault();
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<LocalPrinterInfo> ReadPrinters()
    {
        var defaultName = new PrinterSettings().PrinterName;
        var result = new List<LocalPrinterInfo>();
        foreach (string name in PrinterSettings.InstalledPrinters)
        {
            var settings = new PrinterSettings { PrinterName = name };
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

            result.Add(new LocalPrinterInfo(name, string.Equals(name, defaultName, StringComparison.OrdinalIgnoreCase), sources));
        }

        return result;
    }

    [SupportedOSPlatform("windows")]
    private static void SendEmptyJob(string printerName, string? sourceName)
    {
        using var document = new PrintDocument
        {
            DocumentName = "VellPOS cash drawer",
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

        // كالقديم: مستند بمقاس صفر لا يُرسم فيه شيء، فلا يخرج ورق على مصدر No Cut No Feed.
        document.DefaultPageSettings.PaperSize = new PaperSize("VellPOS drawer", 0, 0);
        document.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
        document.PrintPage += (_, args) => args.HasMorePages = false;
        document.Print();
    }
}
