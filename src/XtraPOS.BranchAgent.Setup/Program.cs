using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Win32;
using XtraPOS.Api.Setup;

namespace XtraPOS.BranchAgent.Setup;

internal static class Program
{
    // الموقع الذي نُزّل منه المثبّت (app.vellpos.com أو test-pos)، فيرتبط برنامج الفرع به.
    private static string Site = XtraPOS.Api.Configuration.HostedSiteOrigins.RealOrigin;
    private const string InstallDirectory = @"C:\Program Files\XtraPOS\BranchAgent";
    private const string ServiceName = "XtraPOSBranchAgent";

    /// <summary>
    /// 1) --site https://app.vellpos.com  2) Zone.Identifier الذي يكتبه المتصفح مع الملف المحمَّل
    /// 3) الموقع الحقيقي app.vellpos.com (9 ديسمبر؛ كان موقع التجربة). موقع التجربة يُطلب صراحةً بـ --site.
    /// يُقبل فقط أحد المواقع المعروفة.
    /// </summary>
    private static string ResolveSite(string[] args)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], "--site", StringComparison.OrdinalIgnoreCase)
                && XtraPOS.Api.Configuration.HostedSiteOrigins.KnownOrigin(args[index + 1]) is { } explicitSite)
            {
                return explicitSite;
            }
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var zone = exe + ":Zone.Identifier";
                if (File.Exists(zone)
                    && XtraPOS.Api.Configuration.HostedSiteOrigins.OriginFromZoneIdentifier(File.ReadAllText(zone)) is { } downloaded)
                {
                    return downloaded;
                }
            }
        }
        catch (Exception)
        {
            // لا توجد بيانات التحميل (نُسخ الملف يدوياً، أو حُفظ في مجلد متزامن): يبقى الموقع الافتراضي.
        }

        return XtraPOS.Api.Configuration.HostedSiteOrigins.RealOrigin;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Site = ResolveSite(args);
            if (!OperatingSystem.IsWindows())
            {
                throw new InvalidOperationException("التثبيت متاح على ويندوز فقط.");
            }

            // المثبّت والخدمة يُنشران self-contained (يحملان .NET 8 داخلهما)، فلا يلزم .NET على الجهاز.
            var temp = Path.Combine(Path.GetTempPath(), "xtrapos-branch-agent-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            var zipPath = Path.Combine(temp, "branch-agent.zip");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            File.WriteAllBytes(zipPath, http.GetByteArrayAsync(Site + "/downloads/branch-agent.zip").GetAwaiter().GetResult());
            var expected = http.GetStringAsync(Site + "/downloads/branch-agent.sha256").GetAwaiter().GetResult().Trim().Split(' ', '\r', '\n')[0];
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath)));
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("ملف التثبيت لا يطابق البصمة المنشورة. لم يتم تثبيت الخدمة.");
            }

            StopService();
            Directory.CreateDirectory(InstallDirectory);
            Extract(zipPath, InstallDirectory);
            var settings = Path.Combine(InstallDirectory, "appsettings.json");
            if (File.Exists(settings))
            {
                BranchAgentMembershipFile.Enable(settings, Site);
            }

            GrantLocalSqlCreate();
            ConfigureService();
            // يُثبَّت برنامج التحديث قبل تشغيل الخدمة: إن فشل التشغيل ثم أُصلح لاحقاً يبقى زر «تحديث التطبيق» يعمل
            // (10 ديسمبر: جهاز فرع 2 بقي بلا برنامج تحديث بعد فشل التشغيل).
            var updater = InstallUpdater();
            StartService();
            if (!WaitForStatus())
            {
                throw new InvalidOperationException(BranchAgentStartFailure.Describe(0, RecentServiceErrors()));
            }

            MessageBox.Show(
                updater ? "تم تثبيت خدمة VellPOS وبرنامج التحديث وتشغيلهما. ارجع إلى صفحة الإعداد."
                        : "تم تثبيت خدمة VellPOS وتشغيلها، لكن تعذر تثبيت برنامج التحديث. زر «تحديث التطبيق» لن يعمل حتى يُثبَّت. ارجع إلى صفحة الإعداد.",
                "VellPOS",
                MessageBoxButtons.OK,
                updater ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return 0;
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "VellPOS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    public static bool IsSafeZipEntry(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name) || name.Contains(':'))
        {
            return false;
        }

        var parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(part => part != "." && part != "..");
    }

    private static void Extract(string zipPath, string destination)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (!IsSafeZipEntry(entry.FullName) || entry.FullName.Replace('\\', '/').StartsWith("App_Data/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target, Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    // The updater task replaces this service on "تحديث التطبيق" from outside the service process.
    private static bool InstallUpdater()
    {
        var script = Path.Combine(InstallDirectory, "Updater", "install-updater.ps1");
        if (!File.Exists(script))
        {
            return false;
        }

        return Run("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"") == 0;
    }

    private static void GrantLocalSqlCreate()
    {
        foreach (var instance in LocalInstances())
        {
            try
            {
                using var connection = new SqlConnection($"Server={instance};Database=master;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    IF SUSER_ID(N'NT AUTHORITY\SYSTEM') IS NULL CREATE LOGIN [NT AUTHORITY\SYSTEM] FROM WINDOWS;
                    GRANT CREATE ANY DATABASE TO [NT AUTHORITY\SYSTEM];
                    """;
                command.ExecuteNonQuery();
            }
            catch (Exception)
            {
                // The wizard reports the SQL permission error if this grant cannot be applied.
            }
        }
    }

    private static IEnumerable<string> LocalInstances()
    {
        yield return "localhost";
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL");
        if (key is null)
        {
            yield break;
        }

        foreach (var name in key.GetValueNames())
        {
            if (!name.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase))
            {
                yield return @"localhost\" + name;
            }
        }
    }

    private static void ConfigureService()
    {
        var exe = Path.Combine(InstallDirectory, "XtraPOS.Api.exe");
        if (!File.Exists(exe))
        {
            throw new InvalidOperationException("ملف الخدمة غير موجود داخل الحزمة.");
        }

        var binPath = $"\\\"{exe}\\\" --branch-agent --server {Site}";
        var query = Run("sc.exe", $"query {ServiceName}");
        if (query != 0)
        {
            var created = Run("sc.exe", $"create {ServiceName} binPath= \"{binPath}\" start= auto DisplayName= \"XtraPOS Branch Agent\"");
            if (created != 0)
            {
                throw new InvalidOperationException("تعذر تسجيل خدمة ويندوز.");
            }
        }
        else
        {
            var configured = Run("sc.exe", $"config {ServiceName} binPath= \"{binPath}\" start= auto");
            if (configured != 0)
            {
                throw new InvalidOperationException("تعذر تحديث خدمة ويندوز.");
            }
        }
    }

    private static void StopService()
    {
        Run("sc.exe", $"stop {ServiceName}");
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var output = RunAndRead("sc.exe", $"query {ServiceName}");
            if (output.ExitCode != 0 || output.StdOut.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                Thread.Sleep(300);
                return;
            }

            Thread.Sleep(500);
        }
    }

    private static void StartService()
    {
        var started = Run("sc.exe", $"start {ServiceName}");
        if (started != 0)
        {
            throw new InvalidOperationException(BranchAgentStartFailure.Describe(started, RecentServiceErrors()));
        }
    }

    /// <summary>
    /// آخر أخطاء .NET Runtime / Application Error عن XtraPOS.Api خلال 10 دقائق من سجل Application،
    /// لتظهر في رسالة الفشل بدل أن يبحث عنها المستخدم في PowerShell.
    /// </summary>
    private static string RecentServiceErrors()
    {
        try
        {
            const string query = "*[System[Provider[@Name='.NET Runtime' or @Name='Application Error'] and TimeCreated[timediff(@SystemTime) <= 600000]]]";
            var output = RunAndRead("wevtutil.exe", $"qe Application /q:\"{query}\" /c:10 /rd:true /f:text");
            if (output.ExitCode != 0 || string.IsNullOrWhiteSpace(output.StdOut))
            {
                return "";
            }

            // wevtutil /f:text يبدأ كل حدث بسطر "Event[n]:".
            var events = output.StdOut.Split("Event[", StringSplitOptions.RemoveEmptyEntries);
            var match = events.FirstOrDefault(entry => entry.Contains("XtraPOS.Api", StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return "";
            }

            var description = match.IndexOf("Description:", StringComparison.OrdinalIgnoreCase);
            return description >= 0 ? match[(description + "Description:".Length)..].Trim() : match.Trim();
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static bool WaitForStatus()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                var body = http.GetStringAsync("http://127.0.0.1:47331/status").GetAwaiter().GetResult();
                if (body.Contains("XtraPOS.BranchAgent", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Keep polling until the Windows service starts listening locally.
            }

            Thread.Sleep(1000);
        }

        return false;
    }

    private static int Run(string file, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        process?.WaitForExit();
        return process?.ExitCode ?? 1;
    }

    private static (int ExitCode, string StdOut) RunAndRead(string file, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        });
        if (process is null)
        {
            return (1, "");
        }

        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }
}
