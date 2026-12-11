using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace XtraPOS.Api.Devices;

/// <summary>
/// إرسال بايتات خام إلى طابعة ويندوز عبر الـ Spooler (نوع البيانات RAW)، كـ RawPrinterHelper في النظام القديم.
/// يتجاوز إعدادات تعريف الطابعة، فيفتح الدرج بأمر ESC/POS دون ورق ودون الاعتماد على «تفضيلات الطباعة».
/// </summary>
[SupportedOSPlatform("windows")]
public static class RawPrinter
{
    /// <summary>
    /// ESC p 0 25 250 ثم ESC p 1 25 250: نبضة على منفذي الدرج (2 و5)، لأن الدرج قد يكون موصولاً بأيٍّ منهما.
    /// </summary>
    public static readonly byte[] DrawerKick = [0x1B, 0x70, 0x00, 0x19, 0xFA, 0x1B, 0x70, 0x01, 0x19, 0xFA];

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class DocInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? DocName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? OutputFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? DataType;
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinter(string printerName, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int StartDocPrinter(IntPtr printer, int level, [In] DocInfo info);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr printer, byte[] bytes, int count, out int written);

    public static void Send(string printerName, byte[] bytes)
    {
        if (!OpenPrinter(printerName, out var handle, IntPtr.Zero))
        {
            throw new InvalidOperationException($"تعذر فتح الطابعة «{printerName}» (خطأ {Marshal.GetLastWin32Error()}).");
        }

        try
        {
            if (StartDocPrinter(handle, 1, new DocInfo { DocName = "VellPOS cash drawer", DataType = "RAW" }) == 0)
            {
                throw new InvalidOperationException($"رفضت الطابعة أمر الدرج (خطأ {Marshal.GetLastWin32Error()}).");
            }

            try
            {
                StartPagePrinter(handle);
                if (!WritePrinter(handle, bytes, bytes.Length, out var written) || written != bytes.Length)
                {
                    throw new InvalidOperationException($"لم يصل أمر الدرج كاملاً إلى الطابعة (خطأ {Marshal.GetLastWin32Error()}).");
                }

                EndPagePrinter(handle);
            }
            finally
            {
                EndDocPrinter(handle);
            }
        }
        finally
        {
            ClosePrinter(handle);
        }
    }
}
