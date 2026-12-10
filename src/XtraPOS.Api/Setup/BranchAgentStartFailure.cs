namespace XtraPOS.Api.Setup;

/// <summary>
/// Builds the message the branch agent installer shows when the Windows service does not start.
/// It is linked into XtraPOS.BranchAgent.Setup (no project reference), so it must stay free of API dependencies.
/// The installer passes the sc.exe exit code and the recent Windows Application log text about XtraPOS.Api.exe.
/// </summary>
public static class BranchAgentStartFailure
{
    public const int ServiceStartTimeout = 1053;
    private const int MaxDetailLength = 1200;

    public static bool MissingDotnet(string? eventLogText) =>
        !string.IsNullOrWhiteSpace(eventLogText)
        && (eventLogText.Contains("You must install or update .NET", StringComparison.OrdinalIgnoreCase)
            || eventLogText.Contains("framework was not found", StringComparison.OrdinalIgnoreCase));

    /// <param name="startExitCode">sc.exe start exit code, or 0 when the service started but never answered locally.</param>
    /// <param name="eventLogText">Recent .NET Runtime / Application Error entries that mention XtraPOS.Api, or empty.</param>
    public static string Describe(int startExitCode, string? eventLogText)
    {
        var detail = Trim(eventLogText);
        var lines = new List<string>();

        if (MissingDotnet(eventLogText))
        {
            lines.Add("تعذر تشغيل خدمة VellPOS: مكتبات .NET التي تحتاجها الخدمة غير موجودة على هذا الجهاز.");
            lines.Add("حمّل المثبّت من جديد من الموقع وشغّله، فالنسخة الحالية تحمل كل ما تحتاجه الخدمة.");
        }
        else if (startExitCode == 0)
        {
            lines.Add("تم نسخ خدمة VellPOS وتشغيلها، لكنها لم تبدأ الاستماع على هذا الجهاز خلال 20 ثانية.");
            lines.Add("أعد تشغيل المثبّت. إن تكررت الرسالة فأرسل صورتها للدعم.");
        }
        else if (startExitCode == ServiceStartTimeout)
        {
            lines.Add("تعذر تشغيل خدمة VellPOS: لم تستجب الخدمة خلال 30 ثانية وأوقفها ويندوز.");
            lines.Add("أرسل صورة هذه الرسالة للدعم.");
        }
        else
        {
            lines.Add("تعذر تشغيل خدمة VellPOS بعد التثبيت.");
            lines.Add("أرسل صورة هذه الرسالة للدعم.");
        }

        if (startExitCode != 0)
        {
            lines.Add("رمز الخطأ: " + startExitCode);
        }

        if (detail.Length > 0)
        {
            lines.Add("");
            lines.Add("السبب كما سجّله ويندوز:");
            lines.Add(detail);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var trimmed = text.Trim();
        return trimmed.Length <= MaxDetailLength ? trimmed : trimmed[..MaxDetailLength] + " …";
    }
}
