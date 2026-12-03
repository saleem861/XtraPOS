using System.Diagnostics;

namespace XtraPOS.Api.Setup;

/// <summary>حالة تثبيت SQL Server Express على هذا الحاسوب، كما يراها معالج الإعداد.</summary>
public sealed record LocalSqlInstallState(string State, string? Message, DateTime? StartedAt)
{
    public const string Idle = "idle";
    public const string Downloading = "downloading";
    public const string Installing = "installing";
    public const string Done = "done";
    public const string Failed = "failed";

    public bool Running => State is Downloading or Installing;
}

/// <summary>
/// «على هذا الجهاز» بلا تفاصيل: برنامج الفرع (يعمل كخدمة LocalSystem) يُنزّل SQL Server 2022 Express من Microsoft
/// ويثبّته بصمت باسم VELLPOS، بدخول ويندوز فقط (بلا كلمة مرور)، ومدير الخادم: حساب الخدمة ومدراء الجهاز.
/// كل ملف يُنزَّل يُتحقق من توقيعه (Microsoft) قبل تشغيله. يُستعمل من أي مسار في المعالج يختار «على هذا الجهاز».
/// </summary>
public sealed class LocalSqlExpressInstaller(ILogger? logger = null, string? bootstrapperUrl = null)
{
    public const string InstanceName = "VELLPOS";

    /// <summary>مُنزِّل SQL Server 2022 Express الرسمي (SQL2022-SSEI-Expr.exe). يُتحقق من توقيعه قبل التشغيل.</summary>
    public const string DefaultBootstrapperUrl = "https://go.microsoft.com/fwlink/p/?linkid=2216019&clcid=0x409&culture=en-us&country=us";

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(40);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(60);
    private readonly object _gate = new();
    private LocalSqlInstallState _state = new(LocalSqlInstallState.Idle, null, null);

    public LocalSqlInstallState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    /// <summary>يبدأ التثبيت في الخلفية إن لم يكن جارياً. لا ينتظر انتهاءه.</summary>
    public LocalSqlInstallState Start()
    {
        lock (_gate)
        {
            if (_state.Running) return _state;
            if (!OperatingSystem.IsWindows())
            {
                _state = new(LocalSqlInstallState.Failed, "التثبيت التلقائي متاح على ويندوز فقط.", DateTime.UtcNow);
                return _state;
            }

            _state = new(LocalSqlInstallState.Downloading, "جاري تنزيل SQL Server من Microsoft…", DateTime.UtcNow);
        }

        _ = Task.Run(RunAsync);
        return State;
    }

    private void Set(string state, string? message)
    {
        lock (_gate)
        {
            _state = _state with { State = state, Message = message };
        }
    }

    private async Task RunAsync()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XtraPOS", "SqlSetup");
        try
        {
            Directory.CreateDirectory(root);
            var bootstrapper = Path.Combine(root, "SQL2022-SSEI-Expr.exe");
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                var bytes = await http.GetByteArrayAsync(bootstrapperUrl ?? DefaultBootstrapperUrl);
                await File.WriteAllBytesAsync(bootstrapper, bytes);
            }

            await RequireMicrosoftSignatureAsync(bootstrapper);

            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            await RunStepAsync(bootstrapper, $"/ACTION=Download /MEDIAPATH=\"{media}\" /MEDIATYPE=Core /QUIET", DownloadTimeout, "تنزيل SQL Server");
            var package = Directory.EnumerateFiles(media, "SQLEXPR*.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new InvalidOperationException("لم يُنزَّل ملف SQL Server.");
            await RequireMicrosoftSignatureAsync(package);

            Set(LocalSqlInstallState.Installing, "جاري تثبيت SQL Server على هذا الجهاز… قد يأخذ عدة دقائق.");
            var extracted = Path.Combine(root, "extracted");
            if (Directory.Exists(extracted)) Directory.Delete(extracted, recursive: true);
            await RunStepAsync(package, $"/Q /x:\"{extracted}\"", DownloadTimeout, "فك ملفات SQL Server");
            var setup = Path.Combine(extracted, "SETUP.EXE");
            if (!File.Exists(setup)) throw new InvalidOperationException("ملف تثبيت SQL Server غير موجود بعد فكّه.");
            await RequireMicrosoftSignatureAsync(setup);
            await RunStepAsync(setup, SetupArguments(InstanceName), InstallTimeout, "تثبيت SQL Server");

            Set(LocalSqlInstallState.Done, "تم تثبيت SQL Server على هذا الجهاز.");
            logger?.LogInformation("SQL Server Express instance {Instance} installed.", InstanceName);
            TryDelete(Path.Combine(root, "extracted"));
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "SQL Server Express installation failed.");
            Set(LocalSqlInstallState.Failed, exception is InvalidOperationException ? exception.Message : "تعذر تثبيت SQL Server: " + exception.Message);
        }
    }

    /// <summary>وسائط التثبيت الصامت: محرك القاعدة فقط، دخول ويندوز، بلا شبكة (الحاسوب نفسه فقط)، بلا تحديثات أثناء التثبيت.</summary>
    public static string SetupArguments(string instance) => string.Join(' ',
        "/Q",
        "/ACTION=Install",
        "/FEATURES=SQLENGINE",
        $"/INSTANCENAME={instance}",
        "/SQLSVCACCOUNT=\"NT AUTHORITY\\NETWORK SERVICE\"",
        "/SQLSYSADMINACCOUNTS=\"NT AUTHORITY\\SYSTEM\" \"BUILTIN\\Administrators\"",
        "/TCPENABLED=0",
        "/NPENABLED=0",
        "/UPDATEENABLED=0",
        "/SUPPRESSPRIVACYSTATEMENTNOTICE",
        "/IACCEPTSQLSERVERLICENSETERMS");

    /// <summary>0 = نجح، 3010 = نجح ويلزم إعادة تشغيل لاحقاً.</summary>
    public static bool IsSuccessExitCode(int code) => code is 0 or 3010;

    public static bool IsMicrosoftSigner(string? subject) =>
        !string.IsNullOrWhiteSpace(subject)
        && subject.Contains("O=Microsoft Corporation", StringComparison.Ordinal)
        && subject.Contains("CN=Microsoft Corporation", StringComparison.Ordinal);

    private static async Task RunStepAsync(string file, string arguments, TimeSpan timeout, string what)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(file)!,
        }) ?? throw new InvalidOperationException($"تعذر بدء {what}.");
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new InvalidOperationException($"{what} استغرق وقتاً أطول من المتوقع. أعد المحاولة.");
        }

        if (!IsSuccessExitCode(process.ExitCode))
        {
            throw new InvalidOperationException($"فشل {what} (الرمز {process.ExitCode}). السجل في C:\\Program Files\\Microsoft SQL Server\\160\\Setup Bootstrap\\Log.");
        }
    }

    /// <summary>لا يُشغَّل أي ملف مُنزَّل إلا إن كان موقّعاً توقيعاً سليماً من Microsoft.</summary>
    private static async Task RequireMicrosoftSignatureAsync(string file)
    {
        var script = "$s = Get-AuthenticodeSignature -LiteralPath $env:XTRAPOS_SIGNED_FILE; " +
                     "if ($s.Status -eq 'Valid') { $s.SignerCertificate.Subject } else { 'INVALID:' + $s.Status }";
        var start = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -Command \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        start.Environment["XTRAPOS_SIGNED_FILE"] = file;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("تعذر التحقق من توقيع ملف SQL Server.");
        var output = (await process.StandardOutput.ReadToEndAsync()).Trim();
        await process.WaitForExitAsync();
        if (!IsMicrosoftSigner(output))
        {
            TryDelete(file);
            throw new InvalidOperationException("ملف SQL Server المُنزَّل غير موقّع من Microsoft. لم يُشغَّل.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
