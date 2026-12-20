using System.Diagnostics;

namespace XtraPOS.Api.Setup;

/// <summary>
/// حالة تثبيت SQL Server Express على هذا الحاسوب، كما يراها معالج الإعداد.
/// Percent: نسبة التقدم الكلية (0–100) حسب ما نُزّل وما مضى من كل خطوة؛ Step/Steps: الخطوة الحالية من أربع.
/// </summary>
public sealed record LocalSqlInstallState(string State, string? Message, DateTime? StartedAt, int? Percent = null, int? Step = null, int? Steps = null)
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
/// <para>
/// التقدم حقيقي: التنزيل بالحجم المنزَّل، وفك الملفات والتثبيت بالوقت المنقضي (تقدير لا يصل 100% قبل الانتهاء).
/// وأثناء العمل يُفحص كل بضع ثوانٍ هل صار SQL Server يعمل ويقبل الاتصال (isReady): إن صار، يُعتبر التثبيت
/// منتهياً فوراً حتى لو بقي برنامج Microsoft مفتوحاً (20 ديسمبر: بقي المعالج «جاري التثبيت» والخادم مثبّت فعلاً).
/// </para>
/// </summary>
public sealed class LocalSqlExpressInstaller(ILogger? logger = null, string? bootstrapperUrl = null, Func<bool>? isReady = null)
{
    public const string InstanceName = "VELLPOS";
    public const int StepCount = 4;

    /// <summary>مُنزِّل SQL Server 2022 Express الرسمي (SQL2022-SSEI-Expr.exe). يُتحقق من توقيعه قبل التشغيل.</summary>
    public const string DefaultBootstrapperUrl = "https://go.microsoft.com/fwlink/p/?linkid=2216019&clcid=0x409&culture=en-us&country=us";

    /// <summary>الحجم التقريبي لحزمة SQL Server 2022 Express (Core). للنسبة فقط؛ لا يُشترط أن يطابق.</summary>
    public const long ExpectedPackageBytes = 270L * 1024 * 1024;

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(40);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan TypicalExtract = TimeSpan.FromMinutes(1.5);
    private static readonly TimeSpan TypicalInstall = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReadyInterval = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private LocalSqlInstallState _state = new(LocalSqlInstallState.Idle, null, null);
    private CancellationTokenSource _ready = new();
    private Func<(double Fraction, string Message)>? _phase;
    private int _step;

    public LocalSqlInstallState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    /// <summary>بداية كل خطوة ونهايتها من النسبة الكلية: تنزيل المُنزِّل، تنزيل SQL Server، فك الملفات، التثبيت.</summary>
    private static readonly (int From, int To)[] StepRanges = [(0, 5), (5, 50), (50, 60), (60, 99)];

    /// <summary>النسبة الكلية من رقم الخطوة (1–4) ومقدار ما أُنجز منها (0–1). لا تصل 100 إلا عند الانتهاء.</summary>
    public static int OverallPercent(int step, double fraction)
    {
        var (from, to) = StepRanges[Math.Clamp(step, 1, StepCount) - 1];
        var part = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0;
        return (int)Math.Floor(from + (to - from) * part);
    }

    /// <summary>تقدير لخطوة لا تعطي نسبة (فك الملفات، التثبيت): يقترب من 95% من الخطوة ولا يبلغ نهايتها.</summary>
    public static double TimeFraction(TimeSpan elapsed, TimeSpan typical) =>
        elapsed <= TimeSpan.Zero || typical <= TimeSpan.Zero ? 0 : Math.Min(0.95, 1 - Math.Exp(-elapsed.TotalSeconds / typical.TotalSeconds));

    /// <summary>التنزيل بالحجم: «120 من 270 ميغابايت».</summary>
    public static string Megabytes(long done, long total) => $"{done / (1024 * 1024)} من {Math.Max(total, done) / (1024 * 1024)} ميغابايت";

    /// <summary>يبدأ التثبيت في الخلفية إن لم يكن جارياً. لا ينتظر انتهاءه. إن كان SQL Server يعمل أصلاً: «تم» فوراً.</summary>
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
        }

        if (Ready())
        {
            lock (_gate)
            {
                _state = new(LocalSqlInstallState.Done, "SQL Server مثبّت ويعمل على هذا الجهاز.", DateTime.UtcNow, 100, StepCount, StepCount);
                return _state;
            }
        }

        lock (_gate)
        {
            if (_state.Running) return _state;
            _ready.Dispose();
            _ready = new CancellationTokenSource();
            _state = new(LocalSqlInstallState.Downloading, Describe(1, "تنزيل برنامج التثبيت من Microsoft…"), DateTime.UtcNow, 0, 1, StepCount);
        }

        _ = Task.Run(RunAsync);
        return State;
    }

    /// <summary>
    /// SQL Server صار يعمل (رآه الفحص الدوري أو حالة الخدمة): ينتهي التثبيت بنجاح فوراً.
    /// برنامج Microsoft إن بقي مفتوحاً يُترك ليكمل وحده ولا يُقتل.
    /// </summary>
    public void MarkReady()
    {
        CancellationTokenSource ready;
        lock (_gate)
        {
            if (!_state.Running) return;
            _state = _state with { State = LocalSqlInstallState.Done, Message = "تم تثبيت SQL Server على هذا الجهاز، وهو يعمل الآن.", Percent = 100, Step = StepCount };
            _phase = null;
            ready = _ready;
        }

        // خارج القفل: إلغاء الانتظار يُكمل خطوة التثبيت الجارية فوراً.
        try
        {
            ready.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        logger?.LogInformation("SQL Server Express is reachable; installation marked done.");
    }

    private static string Describe(int step, string what) => $"الخطوة {step} من {StepCount}: {what}";

    private bool Ready()
    {
        if (isReady is null) return false;
        try
        {
            return isReady();
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>تبدأ خطوة: state، رقمها، ومصدر تقدمها (يُقرأ كل ثانيتين).</summary>
    private void Begin(string state, int step, Func<(double Fraction, string Message)> phase)
    {
        lock (_gate)
        {
            if (!_state.Running) return;
            _step = step;
            _phase = phase;
            var (fraction, message) = phase();
            _state = _state with { State = state, Step = step, Percent = OverallPercent(step, fraction), Message = Describe(step, message) };
        }
    }

    private void Refresh()
    {
        Func<(double Fraction, string Message)>? phase;
        int step;
        lock (_gate)
        {
            if (!_state.Running || _phase is null) return;
            phase = _phase;
            step = _step;
        }

        (double Fraction, string Message) now;
        try
        {
            // خارج القفل: قد يقرأ أحجام الملفات من القرص.
            now = phase();
        }
        catch (Exception)
        {
            return;
        }

        lock (_gate)
        {
            if (!_state.Running || _phase != phase) return;
            // النسبة لا ترجع للخلف.
            var percent = Math.Max(_state.Percent ?? 0, OverallPercent(step, now.Fraction));
            _state = _state with { Percent = percent, Message = Describe(step, now.Message) };
        }
    }

    private void Fail(string message)
    {
        lock (_gate)
        {
            if (!_state.Running) return;
            _state = _state with { State = LocalSqlInstallState.Failed, Message = message, Percent = null };
            _phase = null;
        }
    }

    /// <summary>يحدّث النسبة كل ثانيتين، ويفحص كل 5 ثوانٍ هل صار SQL Server يعمل.</summary>
    private async Task WatchAsync(CancellationToken stop)
    {
        var lastReadyCheck = DateTime.UtcNow;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ProgressInterval, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Refresh();
            if (DateTime.UtcNow - lastReadyCheck >= ReadyInterval)
            {
                lastReadyCheck = DateTime.UtcNow;
                if (await Task.Run(Ready, CancellationToken.None))
                {
                    MarkReady();
                    return;
                }
            }
        }
    }

    private async Task RunAsync()
    {
        CancellationToken ready;
        lock (_gate) ready = _ready.Token;
        using var stopWatch = new CancellationTokenSource();
        var watch = WatchAsync(stopWatch.Token);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XtraPOS", "SqlSetup");
        try
        {
            Directory.CreateDirectory(root);

            if (OperatingSystem.IsWindows())
            {
                // قرص NVMe على ويندوز 11 بقطاع أكبر من 4 كيلوبايت: SQL Server يُثبَّت ولا تعمل خدمته أبداً.
                // يُضبط الإعداد الموثّق من Microsoft قبل التثبيت، ويلزم إعادة تشغيل الحاسوب مرة واحدة.
                if (await PrepareSectorSizeAsync(root) is { } restartMessage)
                {
                    Fail(restartMessage);
                    return;
                }

                // نسخة VELLPOS مثبّتة من محاولة سابقة وخدمتها متوقفة: تُشغَّل بدل تثبيتها من جديد (التثبيت فوقها يفشل).
                if (InstanceRegistered(InstanceName))
                {
                    Begin(LocalSqlInstallState.Installing, StepCount, () => (0.9, "SQL Server مثبّت من قبل؛ جاري تشغيل خدمته…"));
                    await EnsureRunningAsync(ready);
                    return;
                }
            }

            // 1) المُنزِّل الصغير من Microsoft، بالحجم المنزَّل.
            var bootstrapper = Path.Combine(root, "SQL2022-SSEI-Expr.exe");
            long received = 0, length = 0;
            Begin(LocalSqlInstallState.Downloading, 1, () => (length > 0 ? (double)Interlocked.Read(ref received) / length : 0, "تنزيل برنامج التثبيت من Microsoft…"));
            await RetryAsync("تنزيل برنامج التثبيت", async () =>
            {
                Interlocked.Exchange(ref received, 0);
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                using var response = await http.GetAsync(bootstrapperUrl ?? DefaultBootstrapperUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                length = response.Content.Headers.ContentLength ?? 0;
                await using var source = await response.Content.ReadAsStreamAsync();
                await using var target = File.Create(bootstrapper);
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read));
                    Interlocked.Add(ref received, read);
                }
            });

            await RequireMicrosoftSignatureAsync(bootstrapper);
            if (ready.IsCancellationRequested) return;

            // 2) حزمة SQL Server (~270 ميغابايت): النسبة من حجم ما نزل في مجلد التنزيل.
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var package = await ExistingPackageAsync(media);
            if (package is null)
            {
                Begin(LocalSqlInstallState.Downloading, 2, () =>
                {
                    var bytes = FolderBytes(media);
                    return ((double)bytes / ExpectedPackageBytes, $"تنزيل SQL Server من Microsoft ({Megabytes(bytes, ExpectedPackageBytes)})…");
                });
                var downloaded = true;
                await RetryAsync("تنزيل SQL Server", async () =>
                {
                    downloaded = await RunStepAsync(bootstrapper, $"/ACTION=Download /MEDIAPATH=\"{media}\" /MEDIATYPE=Core /QUIET", DownloadTimeout, "تنزيل SQL Server", ready);
                });
                if (!downloaded) return;
                package = Directory.EnumerateFiles(media, "SQLEXPR*.exe", SearchOption.AllDirectories).FirstOrDefault()
                    ?? throw new InvalidOperationException("لم يُنزَّل ملف SQL Server. تأكد من الإنترنت ثم أعد المحاولة.");
                await RequireMicrosoftSignatureAsync(package);
            }

            if (ready.IsCancellationRequested) return;

            // 3) فك الملفات: تقدير بالوقت.
            var extracted = Path.Combine(root, "extracted");
            if (Directory.Exists(extracted)) Directory.Delete(extracted, recursive: true);
            var extractStarted = DateTime.UtcNow;
            Begin(LocalSqlInstallState.Installing, 3, () => (TimeFraction(DateTime.UtcNow - extractStarted, TypicalExtract), "فك ملفات SQL Server…"));
            if (!await RunStepAsync(package, $"/Q /x:\"{extracted}\"", DownloadTimeout, "فك ملفات SQL Server", ready)) return;
            var setup = Path.Combine(extracted, "SETUP.EXE");
            if (!File.Exists(setup)) throw new InvalidOperationException("ملف تثبيت SQL Server غير موجود بعد فكّه.");
            await RequireMicrosoftSignatureAsync(setup);

            // 4) التثبيت: تقدير بالوقت، والفحص الدوري ينهيه فور أن يعمل SQL Server.
            var installStarted = DateTime.UtcNow;
            Begin(LocalSqlInstallState.Installing, 4, () => (TimeFraction(DateTime.UtcNow - installStarted, TypicalInstall), "تثبيت SQL Server على هذا الجهاز… قد يأخذ عدة دقائق."));
            try
            {
                if (!await RunStepAsync(setup, SetupArguments(InstanceName), InstallTimeout, "تثبيت SQL Server", ready)) return;
            }
            catch (InvalidOperationException exception) when (OperatingSystem.IsWindows() && InstanceRegistered(InstanceName))
            {
                // برنامج Microsoft أبلغ بفشل، لكن النسخة سُجّلت: كثيراً ما تكون الخدمة فقط لم تبدأ في وقتها. نحاول تشغيلها.
                logger?.LogWarning(exception, "SQL Server setup reported a failure but the instance is registered; trying to start it.");
            }

            TryDelete(extracted);
            logger?.LogInformation("SQL Server Express instance {Instance} installed; waiting for it to accept connections.", InstanceName);
            // «تم» فقط حين يقبل الخادم الاتصال فعلاً، لا حين يخرج برنامج التثبيت.
            await EnsureRunningAsync(ready);
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "SQL Server Express installation failed.");
            // إن كان SQL Server قد صار يعمل رغم الخطأ، فالتثبيت ناجح.
            if (Ready())
            {
                MarkReady();
            }
            else
            {
                Fail(exception is InvalidOperationException ? exception.Message : "تعذر تثبيت SQL Server: " + exception.Message);
            }
        }
        finally
        {
            stopWatch.Cancel();
            try
            {
                await watch;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>أكبر حجم قطاع فيزيائي يذكره fsutil fsinfo sectorinfo (Atomicity/Performance)، أو null إن لم يُقرأ.</summary>
    public static int? PhysicalSectorBytes(string? fsutilOutput)
    {
        if (string.IsNullOrWhiteSpace(fsutilOutput)) return null;
        int? largest = null;
        foreach (var line in fsutilOutput.Split('\n'))
        {
            var parts = line.Split(':', 2);
            if (parts.Length != 2) continue;
            var name = parts[0].Trim();
            if (!name.StartsWith("PhysicalBytesPerSectorFor", StringComparison.OrdinalIgnoreCase)) continue;
            var digits = new string(parts[1].Trim().TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var bytes) && bytes > 0) largest = Math.Max(largest ?? 0, bytes);
        }

        return largest;
    }

    /// <summary>SQL Server يدعم قطاعات 512 و4096 بايت فقط.</summary>
    public static bool SectorSizeUnsupported(int? physicalBytes) => physicalBytes > 4096;

    private const string NvmeDeviceKey = @"SYSTEM\CurrentControlSet\Services\stornvme\Parameters\Device";
    private const string ForcedSectorValue = "ForcedPhysicalSectorSizeInBytes";

    /// <summary>وقت آخر تشغيل للحاسوب (تقريباً)، لمعرفة هل أُعيد التشغيل بعد ضبط القطاع.</summary>
    private static DateTime BootTimeUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>
    /// يرجع رسالة «أعد تشغيل الحاسوب» إن كان القرص بقطاع لا يدعمه SQL Server ولم يُطبَّق الإعداد بعد؛ وإلا null.
    /// الإعداد: ForcedPhysicalSectorSizeInBytes = "* 4095" (حل Microsoft الموثّق لويندوز 11 وأقراص NVMe).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task<string?> PrepareSectorSizeAsync(string root)
    {
        int? sector;
        try
        {
            sector = PhysicalSectorBytes(await ReadOutputAsync("fsutil.exe", "fsinfo sectorinfo C:"));
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Could not read the disk sector size.");
            return null;
        }

        if (!SectorSizeUnsupported(sector)) return null;

        var marker = Path.Combine(root, "sector-size-forced.txt");
        using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(NvmeDeviceKey, writable: true);
        var current = key.GetValue(ForcedSectorValue) as string[];
        if (current is not null && current.Any(value => value.Trim() == "* 4095"))
        {
            // الإعداد موجود: يكفي إن أُعيد تشغيل الحاسوب بعد أن ضبطناه (أو ضبطه غيرنا).
            if (!File.Exists(marker)) return null;
            var setAt = DateTime.TryParse(File.ReadAllText(marker).Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) ? parsed : DateTime.MinValue;
            if (BootTimeUtc() > setAt) return null;
            return RestartMessage(sector!.Value);
        }

        key.SetValue(ForcedSectorValue, new[] { "* 4095" }, Microsoft.Win32.RegistryValueKind.MultiString);
        File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
        logger?.LogWarning("Disk reports {Sector}-byte sectors; set {Value}. A restart is required before installing SQL Server.", sector, ForcedSectorValue);
        return RestartMessage(sector!.Value);
    }

    private static string RestartMessage(int sector) =>
        $"قرص هذا الحاسوب يستعمل قطاعات بحجم {sector} بايت، وSQL Server لا يعمل عليها. ضبط VellPOS إعداد ويندوز المطلوب. " +
        "أعد تشغيل الحاسوب، ثم افتح هذه الصفحة واضغط «إعادة محاولة تثبيت SQL Server».";

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool InstanceRegistered(string instance)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL");
            return key?.GetValueNames().Any(name => name.Equals(instance, StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static readonly TimeSpan StartWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartRetryInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// يتأكد أن خدمة SQL Server تعمل وتقبل الاتصال: يضبطها على التشغيل التلقائي ويشغّلها، ويعيد المحاولة كل 15 ثانية
    /// حتى 5 دقائق، والفحص الدوري (كل 5 ثوانٍ) ينهي التثبيت بـ«تم» فور أن يقبل الاتصال. بلا isReady (اختبارات): «تم».
    /// </summary>
    private async Task EnsureRunningAsync(CancellationToken ready)
    {
        if (isReady is null || !OperatingSystem.IsWindows())
        {
            lock (_gate)
            {
                if (_state.Running)
                {
                    _state = _state with { State = LocalSqlInstallState.Done, Message = "تم تثبيت SQL Server على هذا الجهاز.", Percent = 100, Step = StepCount };
                    _phase = null;
                }
            }

            return;
        }

        var started = DateTime.UtcNow;
        Begin(LocalSqlInstallState.Installing, StepCount, () => (0.9 + 0.09 * Math.Min(1, (DateTime.UtcNow - started) / StartWait), "جاري تشغيل SQL Server والتأكد أنه يعمل…"));
        var service = $"MSSQL${InstanceName}";
        try
        {
            await ReadOutputAsync("sc.exe", $"config \"{service}\" start= auto");
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Could not set {Service} to start automatically.", service);
        }

        while (DateTime.UtcNow - started < StartWait)
        {
            if (Ready())
            {
                MarkReady();
                return;
            }

            try
            {
                // إن كانت تعمل أصلاً يرجع sc برسالة «تعمل» ولا يضر.
                await ReadOutputAsync("sc.exe", $"start \"{service}\"");
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "Could not start {Service}.", service);
            }

            try
            {
                await Task.Delay(StartRetryInterval, ready);
            }
            catch (OperationCanceledException)
            {
                return; // الفحص الدوري رآه يعمل: «تم».
            }
        }

        if (Ready())
        {
            MarkReady();
            return;
        }

        Fail("ثُبّت SQL Server على هذا الحاسوب لكن خدمته (MSSQL$VELLPOS) لا تعمل رغم المحاولة 5 دقائق. أعد تشغيل الحاسوب ثم اضغط «إعادة محاولة تثبيت SQL Server»؛ " +
             "وإن بقيت الرسالة، احذف «Microsoft SQL Server 2022» من «التطبيقات» في ويندوز ثم أعد المحاولة.");
    }

    /// <summary>تنزيل قد ينقطع: 3 محاولات، بينها 10 ثوانٍ. أخطاء التوقيع لا تُعاد.</summary>
    private async Task RetryAsync(string what, Func<Task> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception exception) when (attempt < 3 && exception is HttpRequestException or IOException or TaskCanceledException or InvalidOperationException
                                               && !exception.Message.Contains("غير موقّع", StringComparison.Ordinal))
            {
                logger?.LogWarning(exception, "{What} failed (attempt {Attempt}); retrying.", what, attempt);
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static async Task<string> ReadOutputAsync(string file, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        }) ?? throw new InvalidOperationException($"تعذر تشغيل {file}.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = await process.StandardOutput.ReadToEndAsync(limit.Token);
        await process.WaitForExitAsync(limit.Token);
        return output;
    }

    /// <summary>حزمة نزلت كاملة في محاولة سابقة (موقّعة من Microsoft): لا تُنزَّل مرة أخرى.</summary>
    private static async Task<string?> ExistingPackageAsync(string media)
    {
        var existing = Directory.EnumerateFiles(media, "SQLEXPR*.exe", SearchOption.AllDirectories).FirstOrDefault();
        if (existing is null) return null;
        try
        {
            await RequireMicrosoftSignatureAsync(existing);
            return existing;
        }
        catch (InvalidOperationException)
        {
            // ناقص أو تالف: حُذف، ويُنزَّل من جديد.
            return null;
        }
    }

    private static long FolderBytes(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(file =>
            {
                try
                {
                    return new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    return 0L;
                }
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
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

    /// <summary>
    /// يشغّل خطوة وينتظر انتهاءها. يرجع false إن صار SQL Server يعمل قبل انتهائها (ready): لا انتظار بعدها،
    /// والبرنامج يُترك ليكمل وحده.
    /// </summary>
    private static async Task<bool> RunStepAsync(string file, string arguments, TimeSpan timeout, string what, CancellationToken ready)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(file)!,
        }) ?? throw new InvalidOperationException($"تعذر بدء {what}.");
        using var limit = new CancellationTokenSource(timeout);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, ready);
        try
        {
            await process.WaitForExitAsync(either.Token);
        }
        catch (OperationCanceledException) when (ready.IsCancellationRequested)
        {
            return false;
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

        return true;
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
