using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Drawing.Text;
using System.Runtime.Versioning;

namespace XtraPOS.Api.Devices;

/// <summary>خانة ملصق على الصفحة، بالمليمتر من الزاوية العليا اليسرى.</summary>
public sealed record LabelCell(float X, float Y);

/// <summary>مكان عنصر داخل الملصق بالمليمتر. Kind: name، details، bars، number، price.</summary>
public sealed record LabelBox(string Kind, float X, float Y, float W, float H, float Size, int Lines);

/// <summary>Bars: عرض الخطوط والفراغات بالتناوب بوحدة الخط الأرفع (Code 128)، كما حسبتها الشاشة.</summary>
public sealed record LabelText(string? Name, string? Details, string? Price, string? Number, string? Bars);

/// <summary>
/// صفحات ملصقات جاهزة التوزيع من الشاشة: Pages لكل صفحة رقم الملصق في كل خانة، و-1 للخانة الفارغة.
/// Outline يرسم حدود الملصقات (ورقة التجربة). Turn: تعريف الطابعة يلفّ الورق ربع دورة، فيُطلب الاتجاه الآخر.
/// </summary>
public sealed record LabelPrintRequest(
    Guid JobId,
    string? PrinterName,
    float PageWidth,
    float PageHeight,
    float LabelWidth,
    float LabelHeight,
    bool Round,
    float OffsetX,
    float OffsetY,
    IReadOnlyList<LabelCell>? Cells,
    IReadOnlyList<LabelBox>? Boxes,
    IReadOnlyList<LabelText>? Labels,
    IReadOnlyList<IReadOnlyList<int>>? Pages,
    bool Outline = false,
    bool Turn = false);

/// <summary>
/// طباعة ملصقات الباركود مباشرة عبر تعريف الطابعة في ويندوز، بالمقاس الحقيقي ودون برنامج آخر.
/// كل خط من الباركود يُرسم بعدد صحيح من نقاط الطابعة، فلا يتشوه ولا يُضغط.
/// </summary>
public static class LabelPrinter
{
    public const int MaxPages = 5000;
    /// <summary>الهامش الأبيض حول الباركود من كل جهة، بعرض الخط الأرفع.</summary>
    public const int QuietModules = 10;
    /// <summary>أرفع خط يقرؤه القارئ بثقة، بالمليمتر.</summary>
    public const float MinModule = 0.16f;
    private const float MaxModule = 0.5f;
    private const float InchMm = 25.4f;

    // طلب وصل مرتين (ضغطة مكررة أو إعادة محاولة) يُطبع مرة واحدة.
    private static readonly ConcurrentDictionary<Guid, DateTime> Sent = new();

    /// <summary>عرض الخط الأرفع بنقاط الطابعة، أو 0 إن لم يتسع الباركود لخط مقروء.</summary>
    public static int ModuleDots(float widthMm, int modules, float dpi)
    {
        if (modules <= 0 || dpi <= 0) return 0;
        var perDot = InchMm / dpi;
        var dots = (int)Math.Floor(widthMm / perDot / (modules + 2 * QuietModules) + 0.0001);
        dots = Math.Min(dots, Math.Max(1, (int)Math.Floor(MaxModule / perDot + 0.0001)));
        return dots * perDot < MinModule ? 0 : dots;
    }

    /// <summary>رسالة الخطأ، أو null إن كان الطلب سليماً.</summary>
    public static string? Validate(LabelPrintRequest request)
    {
        if (request.JobId == Guid.Empty || request.Cells is not { Count: > 0 and <= 500 } cells || request.Boxes is not { Count: > 0 and <= 10 }
            || request.Labels is not { Count: > 0 } labels || request.Pages is not { Count: > 0 and <= MaxPages } pages)
        {
            return "بيانات الملصقات غير مكتملة.";
        }

        if (!Between(request.PageWidth, 10, 500) || !Between(request.PageHeight, 10, 500) || !Between(request.LabelWidth, 5, 500) || !Between(request.LabelHeight, 5, 500)
            || !Between(request.OffsetX, -20, 20) || !Between(request.OffsetY, -20, 20))
        {
            return "مقاس الورق غير صحيح.";
        }

        if (pages.Any(page => page.Count > cells.Count || page.Any(index => index < -1 || index >= labels.Count))) return "توزيع الملصقات غير صحيح.";
        return labels.Any(label => label.Bars is { Length: > 0 } bars && (bars.Length > 600 || bars.Any(width => width is < '1' or > '4'))) ? "الباركود غير صحيح." : null;
    }

    private static bool Between(float value, float low, float high) => float.IsFinite(value) && value >= low && value <= high;

    public static OpenDrawerResult Print(LabelPrintRequest request)
    {
        if (Validate(request) is { } problem) return new OpenDrawerResult(false, problem);
        if (!OperatingSystem.IsWindows()) return new OpenDrawerResult(false, LocalPrinterService.NotSupportedMessage, Unsupported: true);
        foreach (var old in Sent.Where(entry => DateTime.UtcNow - entry.Value > TimeSpan.FromHours(1)).ToList()) Sent.TryRemove(old.Key, out _);
        if (!Sent.TryAdd(request.JobId, DateTime.UtcNow)) return new OpenDrawerResult(true, "أُرسلت هذه الملصقات إلى الطابعة قبل قليل.", request.PrinterName);
        try
        {
            return Send(request);
        }
        catch (Exception exception)
        {
            Sent.TryRemove(request.JobId, out _);
            return new OpenDrawerResult(false, $"تعذر الإرسال إلى الطابعة: {exception.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static OpenDrawerResult Send(LabelPrintRequest request)
    {
        using var document = new PrintDocument { DocumentName = "VellPOS labels", PrintController = new StandardPrintController(), OriginAtMargins = false };
        if (!string.IsNullOrWhiteSpace(request.PrinterName)) document.PrinterSettings.PrinterName = request.PrinterName.Trim();
        var printer = document.PrinterSettings.PrinterName;
        if (!document.PrinterSettings.IsValid)
        {
            Sent.TryRemove(request.JobId, out _);
            return new OpenDrawerResult(false, $"الطابعة «{printer}» غير متاحة على هذا الجهاز.");
        }

        // كل باركود يُفحص قبل إرسال أي صفحة: لا نطبع نصف القائمة ثم نتوقف.
        using (var probe = document.PrinterSettings.CreateMeasurementGraphics())
        {
            if (request.Boxes!.FirstOrDefault(box => box.Kind == "bars") is { } bars)
            {
                foreach (var label in request.Labels!)
                {
                    if (string.IsNullOrEmpty(label.Bars) || ModuleDots(bars.W, label.Bars.Sum(width => width - '0'), probe.DpiX) > 0) continue;
                    Sent.TryRemove(request.JobId, out _);
                    return new OpenDrawerResult(false, $"الرقم {label.Number} طويل على هذا الملصق مع هذه الطابعة. اختر ملصقاً أعرض.", printer);
                }
            }
        }

        document.DefaultPageSettings.PaperSize = request.Turn
            ? PaperFor(document.PrinterSettings, request.PageHeight, request.PageWidth)
            : PaperFor(document.PrinterSettings, request.PageWidth, request.PageHeight);
        document.DefaultPageSettings.Landscape = request.Turn;
        document.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
        var next = 0;
        document.PrintPage += (_, args) =>
        {
            // الرسم يبدأ من أول نقطة تصلها الطابعة لا من حافة الورقة، فيُطرح هامشها ليقع الملصق في مكانه.
            var left = args.PageSettings.HardMarginX * InchMm / 100f - request.OffsetX;
            var top = args.PageSettings.HardMarginY * InchMm / 100f - request.OffsetY;
            DrawPage(args.Graphics!, request, request.Pages![next], left, top);
            next++;
            args.HasMorePages = next < request.Pages.Count;
        };
        document.Print();
        return new OpenDrawerResult(true, "أُرسلت إلى الطابعة.", printer);
    }

    [SupportedOSPlatform("windows")]
    private static PaperSize PaperFor(PrinterSettings settings, float widthMm, float heightMm)
    {
        int width = Hundredths(widthMm), height = Hundredths(heightMm);
        foreach (PaperSize size in settings.PaperSizes)
        {
            if (Math.Abs(size.Width - width) <= 3 && Math.Abs(size.Height - height) <= 3) return size;
        }

        return new PaperSize("VellPOS label", width, height);
    }

    public static int Hundredths(float mm) => (int)Math.Round(mm / InchMm * 100f);

    [SupportedOSPlatform("windows")]
    private static void DrawPage(Graphics graphics, LabelPrintRequest request, IReadOnlyList<int> page, float left, float top)
    {
        graphics.SmoothingMode = SmoothingMode.None;
        graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
        for (var index = 0; index < page.Count; index++)
        {
            if (page[index] < 0) continue;
            var cell = request.Cells![index];
            var label = request.Labels![page[index]];
            float x = cell.X - left, y = cell.Y - top;
            graphics.PageUnit = GraphicsUnit.Millimeter;
            if (request.Outline)
            {
                using var pen = new Pen(Color.Black, 0.2f);
                if (request.Round) graphics.DrawEllipse(pen, x, y, request.LabelWidth, request.LabelHeight);
                else graphics.DrawRectangle(pen, x, y, request.LabelWidth, request.LabelHeight);
            }

            foreach (var box in request.Boxes!)
            {
                var area = new RectangleF(x + box.X, y + box.Y, box.W, box.H);
                switch (box.Kind)
                {
                    case "bars": DrawBars(graphics, label.Bars, area); break;
                    case "name": DrawText(graphics, label.Name, area, box, bold: true, rightToLeft: true); break;
                    case "details": DrawText(graphics, label.Details, area, box, bold: false, rightToLeft: true); break;
                    case "number": DrawText(graphics, label.Number, area, box, bold: false, rightToLeft: false); break;
                    case "price": DrawText(graphics, label.Price, area, box, bold: true, rightToLeft: false); break;
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void DrawBars(Graphics graphics, string? bars, RectangleF area)
    {
        if (string.IsNullOrEmpty(bars)) return;
        var modules = bars.Sum(width => width - '0');
        float dpiX = graphics.DpiX, dpiY = graphics.DpiY;
        var dots = ModuleDots(area.Width, modules, dpiX);
        if (dots == 0) return;
        graphics.PageUnit = GraphicsUnit.Pixel;
        var x = (int)Math.Round((area.X + area.Width / 2) / InchMm * dpiX - modules * dots / 2f);
        var y = (int)Math.Round(area.Y / InchMm * dpiY);
        var height = Math.Max(1, (int)Math.Round(area.Height / InchMm * dpiY));
        for (var index = 0; index < bars.Length; index++)
        {
            var width = (bars[index] - '0') * dots;
            if (index % 2 == 0) graphics.FillRectangle(Brushes.Black, x, y, width, height);
            x += width;
        }

        graphics.PageUnit = GraphicsUnit.Millimeter;
    }

    /// <summary>النص داخل مكانه: يصغر الخط حتى يتسع، فلا يخرج عن الملصق ولا يغطي الباركود.</summary>
    [SupportedOSPlatform("windows")]
    private static void DrawText(Graphics graphics, string? text, RectangleF area, LabelBox box, bool bold, bool rightToLeft)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = (rightToLeft ? StringFormatFlags.DirectionRightToLeft : 0) | (box.Lines <= 1 ? StringFormatFlags.NoWrap : 0),
        };
        var smallest = Math.Min(box.Size, 1.7f);
        var size = box.Size;
        while (true)
        {
            using var font = new Font("Arial", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Millimeter);
            var needed = graphics.MeasureString(text, font, new SizeF(box.Lines <= 1 ? 10000 : area.Width, 10000), format);
            if (size <= smallest || (needed.Width <= area.Width + 0.05f && needed.Height <= area.Height * 1.08f))
            {
                graphics.DrawString(text, font, Brushes.Black, area, format);
                return;
            }

            size = Math.Max(smallest, size * 0.94f);
        }
    }
}
