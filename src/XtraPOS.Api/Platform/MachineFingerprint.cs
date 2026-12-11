using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace XtraPOS.Api.Platform;

/// <summary>
/// بصمة هذا الحاسوب: معرّف ويندوز (MachineGuid) + اللوحة الأم والجهاز من BIOS + الرقم التسلسلي لقرص النظام.
/// تُرسل مُجزّأة (SHA-256) إلى الموقع، ويقارنها الموقع والبرنامج عند كل فحص. نسخ البرنامج لحاسوب آخر يغيّرها.
/// </summary>
public static class MachineFingerprint
{
    private static readonly Lazy<string> Cached = new(Compute);

    public static string Current => Cached.Value;

    public static string Hash(IEnumerable<string?> parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts.Select(part => (part ?? "").Trim().ToUpperInvariant())))));

    private static string Compute()
    {
        try
        {
            return OperatingSystem.IsWindows() ? Hash(WindowsParts()) : Hash(OtherParts());
        }
        catch (Exception)
        {
            // بلا بصمة يُرفض التحقق الموقّع لاحقاً (لن تطابق)، ولا يتعطل التشغيل.
            return Hash(["unavailable", Environment.MachineName]);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string?> WindowsParts()
    {
        yield return "win";
        yield return Registry(@"SOFTWARE\Microsoft\Cryptography", "MachineGuid");
        const string bios = @"HARDWARE\DESCRIPTION\System\BIOS";
        yield return Registry(bios, "BaseBoardManufacturer");
        yield return Registry(bios, "BaseBoardProduct");
        yield return Registry(bios, "SystemManufacturer");
        yield return Registry(bios, "SystemProductName");
        yield return SystemVolumeSerial();
    }

    [SupportedOSPlatform("windows")]
    private static string? Registry(string path, string name)
    {
        using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using var key = root.OpenSubKey(path);
        return key?.GetValue(name)?.ToString();
    }

    [SupportedOSPlatform("windows")]
    private static string? SystemVolumeSerial()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0) ? serial.ToString("X8") : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string rootPathName,
        StringBuilder? volumeNameBuffer,
        int volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder? fileSystemNameBuffer,
        int fileSystemNameSize);

    private static IEnumerable<string?> OtherParts()
    {
        yield return "other";
        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            if (File.Exists(path))
            {
                yield return File.ReadAllText(path);
                yield break;
            }
        }

        yield return Environment.MachineName;
    }
}
