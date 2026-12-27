using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Attendance;

/// <summary>
/// «دوامي» و«إدارة الدوام» (المالك 23 ديسمبر 2026). الوقت من خادم قاعدة البيانات.
/// مع المركز: كل البيانات عليه، فيُحسب دوام الموظف مرة واحدة من أي فرع أو هاتف. الجهاز الواحد بلا مركز: على قاعدته نفسها.
/// هذا الجزء: ما يفعله الموظف لنفسه. الإدارة في AttendanceService.Manage.cs.
/// </summary>
public sealed partial class AttendanceService(SqlConnectionFactory connections, SyncEndpointStore endpoints, ILogger<AttendanceService> logger)
{
    public const string CentralRequired = "الدوام يحتاج الاتصال بالمركز، والمركز غير متاح الآن.";
    public const string MigrationMissing = "قاعدة البيانات لم تُحدَّث بعد للدوام.";
    private const int MaxDays = 400;

    /// <param name="Key">معرّف الضغطة: إعادة الإرسال بعد انقطاع لا تُسجَّل مرتين.</param>
    /// <param name="AgoSeconds">تسجيل دون اتصال: كم مضى عليه حين وصل.</param>
    /// <param name="Auto">تسجيل تلقائي عند الدخول أو الخروج الصريح، بلا سحب ولا بصمة.</param>
    /// <param name="Previous">قرار الدوام السابق المفتوح: setOut أو stillWorking أو review.</param>
    public sealed record PunchRequest(string? Action, Guid Key, string? Previous, DateOnly? PreviousOutDate, string? PreviousOutTime, PunchPasskey? Passkey = null,
        AttendanceProof? Proof = null, int? AgoSeconds = null, bool Auto = false);

    public sealed record PunchPasskey(string? Challenge, string? CredentialId, string? ClientDataJSON, string? AuthenticatorData, string? Signature);

    public sealed record CorrectionRequest(string? Kind, Guid? AttendanceId, DateOnly? Date, string? InTime, string? OutTime, string? Reason, string? Evidence = null);

    public async Task<object> MineAsync(PosDeviceContext actor, DateOnly? from, DateOnly? to, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        await CloseStaleAsync(central, actor.BusinessId, cancellationToken);
        return await ReadMineAsync(central, actor, from, to, cancellationToken);
    }

    public async Task<object> PunchAsync(PosDeviceContext actor, PunchRequest request, CancellationToken cancellationToken, PunchContext? context = null)
    {
        if (request.Action is not ("in" or "out" or "break" or "resume") || request.Key == Guid.Empty) throw new AttendanceException("طلب التسجيل غير مكتمل.");
        await using var central = await OpenDatabaseAsync(cancellationToken);
        await CloseStaleAsync(central, actor.BusinessId, cancellationToken);
        try
        {
            await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
            await LockEmployeeAsync(central, transaction, actor.UserId, cancellationToken);
            var settings = await LoadSettingsAsync(central, transaction, actor.BusinessId, actor.UserId, actor.BranchId, cancellationToken);
            if (!settings.On("enabled")) throw new AttendanceException("نظام الدوام غير مفعّل.", StatusCodes.Status409Conflict);
            if (!await KeyUsedAsync(central, transaction, actor, request.Key, cancellationToken))
            {
                var now = await NowAsync(central, transaction, cancellationToken);
                var open = await PeriodsAsync(central, transaction, "period.BusinessID = @business AND period.EmployeeID = @employee AND period.OutAt IS NULL AND period.NeedsReview = 0",
                    now, settings.Shifts, cancellationToken, ("@business", actor.BusinessId), ("@employee", actor.UserId));
                if (request.Action is "break" or "resume") await BreakAsync(central, transaction, actor, request, settings, open, now, cancellationToken);
                else if (request.AgoSeconds > OfflineSeconds) await OfflineAsync(central, transaction, actor, request, settings, open, now, cancellationToken);
                else await LivePunchAsync(central, transaction, actor, request, settings, open, context ?? new(), now, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (WrongPinException)
        {
            // خارج المعاملة المرفوضة، حتى لا تضيع المحاولة.
            await CountWrongPinAsync(central, actor, cancellationToken);
            throw;
        }

        // من سجل الحركة نفسها، فيبقى التنبيه صحيحاً إن أُعيد الإرسال بعد انقطاع.
        var outside = await ListAsync(Command(central, null, "SELECT DistanceMeters FROM dbo.StaffAttendanceChecks WHERE PunchID = @key AND EmployeeID = @employee AND OutsideBranch = 1 AND DistanceMeters IS NOT NULL;",
            ("@key", request.Key), ("@employee", actor.UserId)), reader => (int?)reader.GetInt32(0), cancellationToken);
        return await ReadMineAsync(central, actor, null, null, cancellationToken, outside.FirstOrDefault());
    }

    private static async Task LivePunchAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, PunchRequest request, AttendanceSettings settings, List<AttendancePeriod> open, PunchContext context, DateTime now, CancellationToken cancellationToken)
    {
        var arriving = request.Action == "in";
        if (request.Auto)
        {
            if (!settings.On(arriving ? "autoIn" : "autoOut")) throw new AttendanceException("التسجيل التلقائي غير مفعّل.", StatusCodes.Status409Conflict);
            context = context with { Fingerprint = null };
        }

        var proof = request.Proof ?? new();
        var working = open.FirstOrDefault(period => period.State == AttendanceRules.Working);
        // لا حضور مفتوح أو دوام سابق ينتظر جواباً: يُقال ذلك قبل طلب أي تحقق.
        if (!arriving && working is null) throw NothingOpen();
        if (arriving && open.Count > 0 && request.Previous is null) throw AskPrevious(open[0]);
        var branch = arriving || settings.On("qr") ? await PunchBranchAsync(central, transaction, actor, settings, proof, now, cancellationToken) : working!.BranchId;
        var verified = await VerifyAsync(central, transaction, actor, settings, branch, proof, context, arriving, cancellationToken);
        var period = arriving ? await PunchInAsync(central, transaction, actor, request, settings, open, branch, now, cancellationToken) : working!.Id;
        if (!arriving) await PunchOutAsync(central, transaction, actor, request.Key, period, now, cancellationToken);
        await SaveCheckAsync(central, transaction, actor, settings, request.Key, period, arriving ? "In" : "Out", verified, now, cancellationToken);
    }

    private static AttendanceException NothingOpen() => new("لا يوجد حضور مفتوح لتسجيل انصرافه. إن نسيت التسجيل فاستعمل «نسيت التسجيل؟».", StatusCodes.Status409Conflict);

    private static AttendanceException AskPrevious(AttendancePeriod previous) =>
        new("لديك دوام سابق لم يتم تسجيل الانصراف منه. هل نسيت تسجيل الانصراف؟", StatusCodes.Status409Conflict, new { id = previous.Id, inAt = previous.InAt, workDate = previous.WorkDate });

    private static async Task BreakAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, PunchRequest request, AttendanceSettings settings, List<AttendancePeriod> open, DateTime now, CancellationToken cancellationToken)
    {
        if (!settings.On("breaks")) throw new AttendanceException("تسجيل الاستراحات غير مفعّل.", StatusCodes.Status409Conflict);
        var period = open.FirstOrDefault(entry => entry.State == AttendanceRules.Working) ?? throw new AttendanceException("سجّل حضورك أولاً.", StatusCodes.Status409Conflict);
        if (request.Action == "resume")
        {
            await EndBreaksAsync(central, transaction, period.Id, now, cancellationToken);
            return;
        }

        if (period.BreakSince is not null) return;
        await RunAsync(Command(central, transaction, "INSERT INTO dbo.StaffAttendanceBreaks (BreakID, BusinessID, AttendanceID, EmployeeID, StartAt) VALUES (@id, @business, @period, @employee, @now);",
            ("@id", request.Key), ("@business", actor.BusinessId), ("@period", period.Id), ("@employee", actor.UserId), ("@now", now)), cancellationToken);
    }

    private static Task EndBreaksAsync(SqlConnection central, SqlTransaction transaction, Guid period, DateTime at, CancellationToken cancellationToken) =>
        RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendanceBreaks SET EndAt = CASE WHEN StartAt > @at THEN StartAt ELSE @at END WHERE AttendanceID = @id AND EndAt IS NULL;", ("@at", at), ("@id", period)), cancellationToken);

    /// <summary>أقل من هذا: بطء شبكة عادي، ويُسجَّل بوقت الخادم.</summary>
    private const int OfflineSeconds = 120;
    private const int OfflineDays = 3;
    private const string OfflineReason = "تسجيل دون اتصال";

    /// <summary>
    /// وصل بعد عودة الاتصال: ساعة الهاتف غير موثوقة، فالحركة بوقت الخادم ومعها طلب تصحيح إلى وقتها ينتظر المسؤول دائماً.
    /// حركة يوم سابق تبقى طلباً فقط، حتى لا تُحسب على اليوم.
    /// </summary>
    private static async Task OfflineAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, PunchRequest request, AttendanceSettings settings, List<AttendancePeriod> open, DateTime now, CancellationToken cancellationToken)
    {
        if (!settings.On("offline")) throw new AttendanceException("التسجيل دون اتصال غير مفعّل. استعمل «نسيت التسجيل؟».", StatusCodes.Status409Conflict);
        if (request.AgoSeconds > OfflineDays * 86400) throw new AttendanceException("مضى وقت طويل على التسجيل دون اتصال. استعمل «نسيت التسجيل؟».", StatusCodes.Status409Conflict);
        var at = now.AddSeconds(-request.AgoSeconds!.Value);
        var day = AttendanceRules.LocalDay(at, Zone);
        var working = open.FirstOrDefault(period => period.State == AttendanceRules.Working);
        if (request.Action == "in")
        {
            if (working is not null) throw new AttendanceException("لديك حضور مسجّل. لم يُحفظ التسجيل دون اتصال.", StatusCodes.Status409Conflict);
            AttendancePeriod? period = null;
            if (day == AttendanceRules.LocalDay(now, Zone))
            {
                var id = await PunchInAsync(central, transaction, actor, request with { Previous = request.Previous ?? "review" }, settings, open, actor.BranchId, now, cancellationToken);
                period = await OneAsync(central, transaction, id, now, settings, cancellationToken);
            }

            await SubmitAsync(central, transaction, actor, settings, "In", period, day, at, null, OfflineReason, now, cancellationToken, request.Key, trusted: false);
            return;
        }

        if (working is null)
        {
            if (!await MergeOutAsync(central, transaction, actor, settings, day, at, now, cancellationToken)) throw NothingOpen();
            return;
        }

        if (at <= working.InAt && !await WaitingAsync(central, transaction, working.Id, cancellationToken)) throw new AttendanceException("وقت الانصراف قبل وقت الحضور. استعمل «نسيت التسجيل؟».", StatusCodes.Status409Conflict);
        await PunchOutAsync(central, transaction, actor, request.Key, working.Id, now, cancellationToken);
        if (await WaitingAsync(central, transaction, working.Id, cancellationToken))
        {
            await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendanceRequests SET Kind = N'Fix', NewOut = @at WHERE AttendanceID = @id AND Status = N'Pending' AND ISNULL(NewIn, OldIn) < @at;", ("@at", at), ("@id", working.Id)), cancellationToken);
            return;
        }

        await SubmitAsync(central, transaction, actor, settings, "Out", await OneAsync(central, transaction, working.Id, now, settings, cancellationToken), working.WorkDate, null, at, OfflineReason, now, cancellationToken, request.Key, trusted: false);
    }

    private static async Task<bool> WaitingAsync(SqlConnection central, SqlTransaction transaction, Guid period, CancellationToken cancellationToken) =>
        await CountAsync(central, transaction, "SELECT COUNT(*) FROM dbo.StaffAttendanceRequests WHERE AttendanceID = @id AND Status = N'Pending';", cancellationToken, ("@id", period)) > 0;

    private static async Task<AttendancePeriod> OneAsync(SqlConnection central, SqlTransaction transaction, Guid id, DateTime now, AttendanceSettings settings, CancellationToken cancellationToken) =>
        (await PeriodsAsync(central, transaction, "period.AttendanceID = @id", now, settings.Shifts, cancellationToken, ("@id", id))).Single();

    /// <summary>طلب حضور معلق بلا دوام مسجّل ثم جاء الانصراف: طلب واحد بالوقتين، لا طلبان.</summary>
    private static async Task<bool> MergeOutAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, DateOnly day, DateTime outAt, DateTime now, CancellationToken cancellationToken)
    {
        var waiting = (await RequestsAsync(central, transaction,
            "request.BusinessID = @business AND request.EmployeeID = @employee AND request.Status = N'Pending' AND request.Kind = N'In' AND request.AttendanceID IS NULL AND request.WorkDate BETWEEN @from AND @day AND request.NewIn < @out",
            cancellationToken, ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@from", settings.Shifts.Overnight ? day.AddDays(-1) : day), ("@day", day), ("@out", outAt))).FirstOrDefault();
        if (waiting is null) return false;
        await CheckTimesAsync(central, transaction, actor.BusinessId, actor.UserId, null, waiting.NewIn, outAt, settings.Shifts, now, cancellationToken);
        await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendanceRequests SET Kind = N'Both', NewOut = @out WHERE RequestID = @id AND Status = N'Pending';", ("@out", outAt), ("@id", waiting.Id)), cancellationToken);
        return true;
    }

    /// <summary>دوام فُتح بطلب حضور ما زال معلقاً ثم نسي انصرافه: يُضاف الوقت إلى الطلب نفسه. false: ليس كذلك.</summary>
    private static async Task<bool> AddOutAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, AttendancePeriod period, DateTime outAt, DateTime now, CancellationToken cancellationToken)
    {
        if (period.InSource != AttendanceRules.Requested || !await WaitingAsync(central, transaction, period.Id, cancellationToken)) return false;
        await CheckTimesAsync(central, transaction, actor.BusinessId, actor.UserId, period, period.InAt, outAt, settings.Shifts, now, cancellationToken);
        await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendanceRequests SET Kind = N'Both', NewOut = @out WHERE AttendanceID = @id AND Status = N'Pending';", ("@out", outAt), ("@id", period.Id)), cancellationToken);
        return true;
    }

    /// <summary>نسي الحضور ثم سجّل متأخراً: الطلب يصحح أول فترة بعد وقته في اليوم نفسه، ولا يفتح دواماً ثانياً.</summary>
    private static async Task<AttendancePeriod?> LaterPeriodAsync(
        SqlConnection central, SqlTransaction transaction, Guid business, Guid employee, DateOnly day, DateTime inAt, ShiftRules shifts, DateTime now, CancellationToken cancellationToken) =>
        (await PeriodsAsync(central, transaction, "period.BusinessID = @business AND period.EmployeeID = @employee AND period.WorkDate = @day AND period.InAt > @in", now, shifts, cancellationToken,
            ("@business", business), ("@employee", employee), ("@day", day), ("@in", inAt))).MinBy(period => period.InAt);

    /// <summary>
    /// «نسيت الحضور» لدوام ما زال وقته جارياً (المالك 23 ديسمبر 2026): الموظف على رأس العمل من الوقت المطلوب، وسحبته التالية انصراف.
    /// الوقت ينتظر الموافقة، فلا تُحسب ساعاته قبلها.
    /// </summary>
    private static async Task OpenRequestedAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, Guid request, DateTime inAt, DateTime now, CancellationToken cancellationToken)
    {
        var day = AttendanceRules.LocalDay(inAt, Zone);
        var today = AttendanceRules.LocalDay(now, Zone);
        if (AttendanceRules.StateOf(new() { InAt = inAt, WorkDate = day }, now, today, settings.Shifts) != AttendanceRules.Working) return;
        var known = await PeriodsAsync(central, transaction, "period.BusinessID = @business AND period.EmployeeID = @employee AND (period.WorkDate = @day OR period.OutAt IS NULL)", now, settings.Shifts, cancellationToken,
            ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@day", day));
        if (known.Any(period => period.State == AttendanceRules.Working || (period.OutAt is not null && !settings.On("multiplePeriods")))) return;
        var opened = await InsertAsync(central, transaction, actor, actor.UserId, actor.DisplayName, actor.BranchId, day, inAt, null, AttendanceRules.Requested, null, cancellationToken);
        await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendanceRequests SET AttendanceID = @period WHERE RequestID = @id;", ("@period", opened.Id), ("@id", request)), cancellationToken);
    }

    /// <summary>
    /// رُفض الطلب الذي فتح الدوام أو أُلغي. الثابت أن الموظف سجّل وقت إرسال الطلب، فيُحسب حضوره منه ولا يضيع عمله ولا انصرافه.
    /// تُلغى الحركة إن لم يكن ذلك مثبتاً (التسجيل يحتاج تحققاً) أو لم يبق منها شيء. تعيد وقت الحضور الباقي.
    /// </summary>
    private static async Task<(bool Changed, DateTime? InAt)> RefuseStartAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, Request request, bool keep, string? reason, DateTime now, CancellationToken cancellationToken)
    {
        if (request.AttendanceId is not Guid id) return default;
        var period = (await PeriodsAsync(central, transaction, "period.AttendanceID = @id", now, settings.Shifts, cancellationToken, ("@id", id))).FirstOrDefault();
        if (period?.InSource != AttendanceRules.Requested) return default;
        if (keep && !settings.RequiresPresence && (period.OutAt is null || period.OutAt > request.CreatedAt))
        {
            await UpdateAsync(central, transaction, actor, period, request.CreatedAt, period.OutAt, AttendanceRules.Correction, request.Id, reason, settings.Shifts, now, cancellationToken, reviewed: false);
            return (true, request.CreatedAt);
        }

        await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendance SET Voided = 1 WHERE AttendanceID = @id;", ("@id", id)), cancellationToken);
        await WriteLogAsync(central, transaction, actor.BusinessId, period, "Void", AttendanceRules.Correction, null, null, request.Id, reason, actor.UserId, actor.DisplayName, cancellationToken);
        return (true, null);
    }

    /// <summary>
    /// «إغلاق الدوام تلقائياً»: ما تجاوز الحد الأقصى يُغلق على نهاية دوامه المحددة، وإلا على الحد نفسه.
    /// الوقت تقديري: يبقى «يحتاج مراجعة» ولا يدخل في الساعات المكتملة حتى يعتمده المسؤول.
    /// </summary>
    private static async Task CloseStaleAsync(SqlConnection central, Guid business, CancellationToken cancellationToken)
    {
        var general = await LoadSettingsAsync(central, null, business, cancellationToken);
        if (!general.On("enabled") || !general.On("autoClose")) return;
        var now = await NowAsync(central, null, cancellationToken);
        var open = await PeriodsAsync(central, null, "period.BusinessID = @business AND period.OutAt IS NULL AND period.NeedsReview = 0", now, general.Shifts, cancellationToken, ("@business", business));
        var stale = open.Where(period => AttendanceRules.OpenUntil(period, general.Shifts) <= now).ToList();
        if (stale.Count == 0) return;
        var policy = await LoadPolicyAsync(central, null, business, cancellationToken);
        foreach (var period in stale)
        {
            var limit = AttendanceRules.OpenUntil(period, general.Shifts);
            var schedule = policy.On(period.WorkDate, period.EmployeeId, period.BranchId).ScheduleOn(period.WorkDate);
            var planned = schedule is var (from, to) ? AttendanceRules.ToUtc(to <= from ? period.WorkDate.AddDays(1) : period.WorkDate, to.ToString("HH:mm"), Zone) : null;
            var outAt = planned > period.InAt && planned < limit && period.ConfirmedOpenAt is null ? planned.Value : limit;
            await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
            await LockEmployeeAsync(central, transaction, period.EmployeeId, cancellationToken);
            var closed = await RunAsync(Command(central, transaction,
                "UPDATE dbo.StaffAttendance SET OutAt = @out, OutSource = N'Auto', NeedsReview = 1 WHERE AttendanceID = @id AND OutAt IS NULL AND NeedsReview = 0 AND Voided = 0;",
                ("@out", outAt), ("@id", period.Id)), cancellationToken);
            if (closed > 0)
            {
                await EndBreaksAsync(central, transaction, period.Id, outAt, cancellationToken);
                await WriteLogAsync(central, transaction, business, period, "Update", AttendanceRules.Auto, period.InAt, outAt, null, "تجاوز الحد الأقصى للدوام المفتوح. الوقت تقديري.", Guid.Empty, "النظام", cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
    }

    private static async Task PunchOutAsync(SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, Guid key, Guid period, DateTime now, CancellationToken cancellationToken)
    {
        await EndBreaksAsync(central, transaction, period, now, cancellationToken);
        await RunAsync(Command(central, transaction,
            "UPDATE dbo.StaffAttendance SET OutAt = @now, OutSource = N'Punch', OriginalOut = @now, OutDeviceID = @device, OutKey = @key WHERE AttendanceID = @id AND OutAt IS NULL;",
            ("@now", now), ("@device", actor.DeviceId), ("@key", key), ("@id", period)), cancellationToken);
    }

    private static async Task<Guid> PunchInAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, PunchRequest request, AttendanceSettings settings, List<AttendancePeriod> open, Guid branch, DateTime now, CancellationToken cancellationToken)
    {
        var today = AttendanceRules.LocalDay(now, Zone);
        if (open.FirstOrDefault() is { } previous)
        {
            switch (request.Previous)
            {
                case "stillWorking" when settings.Shifts.Overnight || previous.WorkDate == today:
                    await RunAsync(Command(central, transaction,
                        "UPDATE dbo.StaffAttendance SET ConfirmedOpenAt = @now, InKey = @key WHERE AttendanceID = @id;", ("@now", now), ("@key", request.Key), ("@id", previous.Id)), cancellationToken);
                    return previous.Id;
                case "setOut":
                    var date = request.PreviousOutDate ?? previous.WorkDate;
                    var outAt = AttendanceRules.ToUtc(date, request.PreviousOutTime, Zone) ?? throw new AttendanceException("أدخل وقت الانصراف السابق.");
                    if (outAt <= previous.InAt) throw new AttendanceException("وقت الانصراف يجب أن يكون بعد وقت الحضور.");
                    if (outAt > now) throw new AttendanceException("لا يمكن تسجيل وقت لم يأتِ بعد.");
                    await MarkForReviewAsync(central, transaction, previous.Id, cancellationToken);
                    if (!await AddOutAsync(central, transaction, actor, settings, previous, outAt, now, cancellationToken))
                    {
                        await SubmitAsync(central, transaction, actor, settings, "Out", previous, previous.WorkDate, null, outAt, "نسيان الانصراف من دوام سابق", now, cancellationToken);
                    }

                    break;
                case "review":
                    await MarkForReviewAsync(central, transaction, previous.Id, cancellationToken);
                    break;
                default:
                    throw AskPrevious(previous);
            }
        }

        // المتبقي مفتوحاً من قبل (نادر) يُحال للمراجعة أيضاً، فلا تبقى فترتان جاريتان.
        foreach (var older in open.Skip(1)) await MarkForReviewAsync(central, transaction, older.Id, cancellationToken);
        if (!settings.On("multiplePeriods") && await CountAsync(central, transaction,
                "SELECT COUNT(*) FROM dbo.StaffAttendance WHERE BusinessID = @business AND EmployeeID = @employee AND WorkDate = @today AND Voided = 0 AND OutAt IS NOT NULL;",
                cancellationToken, ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@today", today)) > 0)
        {
            throw new AttendanceException("انتهى دوامك اليوم. إن كان في الوقت خطأ فأرسل طلب تصحيح.", StatusCodes.Status409Conflict);
        }

        return (await InsertAsync(central, transaction, actor, actor.UserId, actor.DisplayName, branch, today, now, null, AttendanceRules.Punch, request.Key, cancellationToken)).Id;
    }

    public async Task<object> RequestAsync(PosDeviceContext actor, CorrectionRequest request, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken))
        {
            await LockEmployeeAsync(central, transaction, actor.UserId, cancellationToken);
            var settings = await LoadSettingsAsync(central, transaction, actor.BusinessId, actor.UserId, actor.BranchId, cancellationToken);
            var allowed = request.Kind switch { "Fix" => settings.On("fixRequests"), "In" or "Out" or "Both" => settings.On("forgotRequests"), _ => throw new AttendanceException("حدد ما الذي نسيت تسجيله.") };
            if (!settings.On("enabled") || !allowed) throw new AttendanceException("هذا النوع من الطلبات غير مفعّل.", StatusCodes.Status409Conflict);
            if (settings.On("requireReason") && string.IsNullOrWhiteSpace(request.Reason)) throw new AttendanceException("اكتب سبب الطلب.");
            var evidence = settings.On("requireEvidence") ? AttendanceProofRules.Image(request.Evidence) ?? throw new AttendanceException("أرفق صورة الإثبات.") : ((byte[] Bytes, string Type)?)null;

            var now = await NowAsync(central, transaction, cancellationToken);
            var shifts = settings.Shifts;
            AttendancePeriod? target = null;
            if (request.AttendanceId is Guid id)
            {
                target = (await PeriodsAsync(central, transaction, "period.AttendanceID = @id AND period.BusinessID = @business AND period.EmployeeID = @employee", now, shifts, cancellationToken,
                    ("@id", id), ("@business", actor.BusinessId), ("@employee", actor.UserId))).FirstOrDefault() ?? throw new AttendanceException("سجل الدوام غير موجود.", StatusCodes.Status404NotFound);
            }
            else if (request.Kind is "Out" or "Fix")
            {
                var day = request.Date ?? throw new AttendanceException("حدد التاريخ.");
                var found = await PeriodsAsync(central, transaction, "period.BusinessID = @business AND period.EmployeeID = @employee AND period.WorkDate = @day", now, shifts, cancellationToken,
                    ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@day", day));
                target = request.Kind == "Out" ? found.FirstOrDefault(period => period.OutAt is null) : found.Count == 1 ? found[0] : null;
                if (target is null && request.Kind == "Out" && AttendanceRules.ToUtc(day, request.OutTime, Zone) is DateTime left && left <= now
                    && await MergeOutAsync(central, transaction, actor, settings, day, left, now, cancellationToken))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return await ReadMineAsync(central, actor, null, null, cancellationToken);
                }

                if (target is null)
                {
                    throw new AttendanceException(request.Kind == "Out"
                        ? "لا يوجد حضور بلا انصراف في هذا اليوم. اختر «نسيت الحضور والانصراف»."
                        : found.Count > 1 ? "في هذا اليوم أكثر من فترة. اختر الفترة من «سجل دوامي»." : "لا يوجد دوام مسجّل في هذا اليوم. اختر «نسيت الحضور والانصراف».", StatusCodes.Status404NotFound);
                }
            }

            var date = target?.WorkDate ?? request.Date ?? throw new AttendanceException("حدد التاريخ.");
            var (inAt, outAt, error) = AttendanceRules.Times(date, request.Kind == "Out" ? null : request.InTime, request.Kind == "In" ? null : request.OutTime, target?.InAt, shifts, now, Zone);
            if (error is not null) throw new AttendanceException(error);
            if (request.Kind is "In" or "Both" && inAt is null) throw new AttendanceException("أدخل وقت الحضور.");
            if (request.Kind is "Out" or "Both" && outAt is null) throw new AttendanceException("أدخل وقت الانصراف.");
            if (request.Kind == "Fix" && inAt is null && outAt is null) throw new AttendanceException("أدخل الوقت الصحيح.");
            if (request.Kind == "Out" && await AddOutAsync(central, transaction, actor, settings, target!, outAt!.Value, now, cancellationToken))
            {
                await transaction.CommitAsync(cancellationToken);
                return await ReadMineAsync(central, actor, null, null, cancellationToken);
            }

            if (request.Kind == "In") target ??= await LaterPeriodAsync(central, transaction, actor.BusinessId, actor.UserId, date, inAt!.Value, shifts, now, cancellationToken);
            if (settings.Number("requestDeadline") is int days && AttendanceRules.LocalDay(now, Zone).DayNumber - date.DayNumber > days)
            {
                throw new AttendanceException($"انتهت مهلة تقديم الطلب ({days} يوم بعد يوم الدوام). راجع المسؤول.");
            }

            if (settings.Number("monthlyLimit") is int limit)
            {
                var first = new DateOnly(date.Year, date.Month, 1);
                var sent = await CountAsync(central, transaction,
                    "SELECT COUNT(*) FROM dbo.StaffAttendanceRequests WHERE BusinessID = @business AND EmployeeID = @employee AND WorkDate >= @first AND WorkDate < @next AND Status <> N'Cancelled';",
                    cancellationToken, ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@first", first), ("@next", first.AddMonths(1)));
                if (sent >= limit) throw new AttendanceException($"وصلت الحد الشهري للطلبات ({limit}). راجع المسؤول.");
            }

            var waiting = await SubmitAsync(central, transaction, actor, settings, request.Kind!, target, date, inAt, outAt, request.Reason, now, cancellationToken, evidence: evidence);
            if (request.Kind == "In" && target is null && waiting is Guid asked) await OpenRequestedAsync(central, transaction, actor, settings, asked, inAt!.Value, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return await ReadMineAsync(central, actor, null, null, cancellationToken);
    }

    public async Task<object> CancelRequestAsync(PosDeviceContext actor, Guid requestId, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var settings = await LoadSettingsAsync(central, null, actor.BusinessId, actor.UserId, actor.BranchId, cancellationToken);
        if (!settings.On("cancelRequests")) throw new AttendanceException("إلغاء الطلبات غير مفعّل.", StatusCodes.Status409Conflict);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(central, transaction, actor.UserId, cancellationToken);
        var request = (await RequestsAsync(central, transaction, "request.RequestID = @id AND request.BusinessID = @business AND request.EmployeeID = @employee AND request.Status = N'Pending'",
            cancellationToken, ("@id", requestId), ("@business", actor.BusinessId), ("@employee", actor.UserId))).FirstOrDefault()
            ?? throw new AttendanceException("الطلب لم يعد معلقاً.", StatusCodes.Status409Conflict);
        await RunAsync(Command(central, transaction,
            "UPDATE dbo.StaffAttendanceRequests SET Status = N'Cancelled', DecidedAt = SYSUTCDATETIME(), SeenAt = SYSUTCDATETIME() WHERE RequestID = @id AND BusinessID = @business AND EmployeeID = @employee AND Status = N'Pending';",
            ("@id", requestId), ("@business", actor.BusinessId), ("@employee", actor.UserId)), cancellationToken);
        // ما زال على رأس العمل: تراجع عن حضوره كله ويسجّل من جديد. وبعد الانصراف يبقى ما عمله منذ أرسل الطلب.
        var now = await NowAsync(central, transaction, cancellationToken);
        var ended = await CountAsync(central, transaction, "SELECT COUNT(*) FROM dbo.StaffAttendance WHERE AttendanceID = @id AND OutAt IS NOT NULL;", cancellationToken, ("@id", request.AttendanceId ?? Guid.Empty)) > 0;
        await RefuseStartAsync(central, transaction, actor, settings, request, ended, "ألغى الموظف طلبه.", now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ReadMineAsync(central, actor, null, null, cancellationToken);
    }

    /// <summary>الموظف رأى نتائج طلباته: تختفي شارتها من البطاقة.</summary>
    public async Task<object> SeenAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        await RunAsync(Command(central, null,
            "UPDATE dbo.StaffAttendanceRequests SET SeenAt = SYSUTCDATETIME() WHERE BusinessID = @business AND EmployeeID = @employee AND SeenAt IS NULL AND Status IN (N'Approved', N'Rejected');",
            ("@business", actor.BusinessId), ("@employee", actor.UserId)), cancellationToken);
        return new { seen = true };
    }

    private static async Task<object> ReadMineAsync(SqlConnection central, PosDeviceContext actor, DateOnly? from, DateOnly? to, CancellationToken cancellationToken, int? outsideMeters = null)
    {
        var policy = await LoadPolicyAsync(central, null, actor.BusinessId, cancellationToken);
        var now = await NowAsync(central, null, cancellationToken);
        var today = AttendanceRules.LocalDay(now, Zone);
        var settings = policy.On(today, actor.UserId, actor.BranchId);
        var shifts = settings.Shifts;
        var (start, end) = Range(from, to, today);
        (string, object?)[] self = [("@business", actor.BusinessId), ("@employee", actor.UserId)];
        var periods = await PeriodsAsync(central, null, "period.BusinessID = @business AND period.EmployeeID = @employee AND period.WorkDate BETWEEN @from AND @to",
            now, shifts, cancellationToken, [.. self, ("@from", start), ("@to", end)]);
        var current = await PeriodsAsync(central, null, "period.BusinessID = @business AND period.EmployeeID = @employee AND (period.WorkDate = @today OR (period.OutAt IS NULL AND period.NeedsReview = 0))",
            now, shifts, cancellationToken, [.. self, ("@today", today)]);
        var requests = await RequestsAsync(central, null,
            "request.BusinessID = @business AND request.EmployeeID = @employee AND (request.WorkDate BETWEEN @from AND @to OR request.Status = N'Pending' OR request.SeenAt IS NULL)",
            cancellationToken, [.. self, ("@from", start), ("@to", end)]);
        var working = current.FirstOrDefault(period => period.State == AttendanceRules.Working);
        var finished = current.Where(period => period.WorkDate == today && period.State is AttendanceRules.Completed or AttendanceRules.Unapproved).OrderBy(period => period.InAt).ToList();
        await using var joined = Command(central, null, "SELECT CreatedAt FROM dbo.Users WHERE UserID = @employee;", self);
        var since = await joined.ExecuteScalarAsync(cancellationToken) is DateTime created ? AttendanceRules.LocalDay(DateTime.SpecifyKind(created, DateTimeKind.Utc), Zone) : start;
        var branches = settings.On("manualBranch")
            ? await ListAsync(Command(central, null,
                "SELECT branch.BranchID, branch.BranchName FROM dbo.UserBranchAccess AS access INNER JOIN dbo.Branches AS branch ON branch.BranchID = access.BranchID WHERE access.UserID = @employee AND access.IsActive = 1 AND branch.BusinessID = @business AND branch.IsActive = 1 ORDER BY branch.BranchName;", self),
                reader => new BranchRow(reader.GetGuid(0), reader.GetString(1)), cancellationToken)
            : [];
        var hasPin = settings.On("pin") && await CountAsync(central, null, "SELECT COUNT(*) FROM dbo.StaffAttendancePins WHERE BusinessID = @business AND EmployeeID = @employee;", cancellationToken, self) > 0;
        return new
        {
            enabled = settings.On("enabled"),
            settings = settings.Effective(),
            timeZone = ZoneId,
            now,
            today,
            from = start,
            to = end,
            state = working is not null ? "working" : finished.Count > 0 ? "done" : "none",
            current = working,
            finished,
            // بعد تسجيل خارج نطاق الفرع فقط: يُنبَّه الموظف ولا يُمنع.
            outsideMeters,
            branchId = actor.BranchId,
            branches,
            hasPin,
            approver = policy.GeneralOn(today).Lists("approvers", actor.UserId.ToString()),
            shift = settings.On("remindIn") || settings.On("remindOut") ? Shift(settings, today) : null,
            lastMonth = settings.On("monthlySummary") && today.Day <= SummaryDays ? await LastMonthAsync(central, actor, shifts, today, now, cancellationToken) : null,
            // دوام سابق لم يُغلق ولم يُحَل للمراجعة: تُسأل عنه البطاقة عند الحضور الجديد.
            previous = current.FirstOrDefault(period => period.State == AttendanceRules.Incomplete && !period.NeedsReview),
            periods,
            requests,
            days = Days(policy, [new(actor.UserId, actor.DisplayName, null, actor.BranchId, since)], periods, requests, [], start, end, now),
            unseen = !settings.On("resultNotice") ? 0 : requests.Count(request => request.SeenAt is null && request.Status is "Approved" or "Rejected" && request.SeenAt is null),
            summary = AttendanceRules.Summarize(actor.UserId, actor.DisplayName, periods, requests.Count(request => IsForgotten(request) && request.WorkDate >= start && request.WorkDate <= end)),
        };
    }

    private const int SummaryDays = 7;

    /// <summary>بداية دوام اليوم ونهايته للتذكير. null: عطلة أو لا جدول أو غير مقيد بالتسجيل.</summary>
    private static object? Shift(AttendanceSettings settings, DateOnly day)
    {
        if (!settings.On(AttendanceSettings.MustPunch) || settings.IsDayOff(day) || settings.ScheduleOn(day) is not var (from, to)) return null;
        return new { startAt = AttendanceRules.ToUtc(day, from.ToString("HH:mm"), Zone), endAt = AttendanceRules.ToUtc(to <= from ? day.AddDays(1) : day, to.ToString("HH:mm"), Zone) };
    }

    private static async Task<object?> LastMonthAsync(SqlConnection central, PosDeviceContext actor, ShiftRules shifts, DateOnly today, DateTime now, CancellationToken cancellationToken)
    {
        var first = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var periods = await PeriodsAsync(central, null, "period.BusinessID = @business AND period.EmployeeID = @employee AND period.WorkDate >= @from AND period.WorkDate < @next",
            now, shifts, cancellationToken, ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@from", first), ("@next", first.AddMonths(1)));
        return periods.Count == 0 ? null : new { month = first, summary = AttendanceRules.Summarize(actor.UserId, actor.DisplayName, periods, 0) };
    }

    /// <summary>اسم IANA للمتصفح، مهما كان اسم المنطقة على نظام الخادم.</summary>
    private static string ZoneId => Zone.HasIanaId ? Zone.Id : "Asia/Hebron";

    private static bool IsForgotten(Request request) => request.Kind != "Fix" && request.Status is not "Cancelled" and not "Rejected";

    /// <summary>الافتراض: هذا الشهر. الفترة لا تتجاوز سنة تقريباً.</summary>
    internal static (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var end = to ?? (from is DateOnly first ? new DateOnly(first.Year, first.Month, 1).AddMonths(1).AddDays(-1) : new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1));
        var start = from ?? new DateOnly(end.Year, end.Month, 1);
        if (end < start) (start, end) = (end, start);
        return end.DayNumber - start.DayNumber > MaxDays ? (end.AddDays(-MaxDays), end) : (start, end);
    }

    /// <summary>يحفظ الطلب، ويطبقه فوراً إن كانت الموافقة غير مطلوبة أو كان التصحيح ضمن فرق الموافقة التلقائية.</summary>
    /// <param name="trusted">false: وقته من ساعة الهاتف، فلا يُعتمد بلا مسؤول.</param>
    /// <returns>معرّف الطلب إن بقي ينتظر المسؤول، وإلا null.</returns>
    private static async Task<Guid?> SubmitAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, string kind, AttendancePeriod? target, DateOnly date,
        DateTime? newIn, DateTime? newOut, string? reason, DateTime now, CancellationToken cancellationToken, Guid? key = null, bool trusted = true, (byte[] Bytes, string Type)? evidence = null)
    {
        CheckLock(settings, date);
        if (await CountAsync(central, transaction,
                "SELECT COUNT(*) FROM dbo.StaffAttendanceRequests WHERE BusinessID = @business AND EmployeeID = @employee AND WorkDate = @day AND Status = N'Pending' AND (Kind = @kind OR (AttendanceID IS NOT NULL AND AttendanceID = @target));",
                cancellationToken, ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@day", date), ("@kind", kind), ("@target", target?.Id ?? Guid.Empty)) > 0)
        {
            throw new AttendanceException("لديك طلب معلق لنفس اليوم. انتظر الرد أو ألغه ثم أرسل طلباً جديداً.", StatusCodes.Status409Conflict);
        }

        await CheckTimesAsync(central, transaction, actor.BusinessId, actor.UserId, target, newIn ?? target?.InAt, newOut ?? target?.OutAt, settings.Shifts, now, cancellationToken);
        var id = key ?? Guid.NewGuid();
        var free = !settings.On("requireApproval");
        var approve = trusted && (free || (settings.Number("autoApprove") is int near && Within(newIn, target?.InAt, near) && Within(newOut, target?.OutAt, near)));
        var branch = target?.BranchId ?? actor.BranchId;
        await RunAsync(Command(central, transaction,
            """
            INSERT INTO dbo.StaffAttendanceRequests
                (RequestID, BusinessID, EmployeeID, EmployeeName, BranchID, BranchName, AttendanceID, Kind, WorkDate, OldIn, OldOut, NewIn, NewOut, Reason, Status, Evidence, EvidenceType)
            VALUES (@id, @business, @employee, @name, @branch, ISNULL((SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch), N''), @target, @kind, @day, @oldIn, @oldOut, @newIn, @newOut, @reason, N'Pending', @evidence, @evidenceType);
            """,
            ("@id", id), ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@name", actor.DisplayName), ("@branch", branch), ("@kind", kind), ("@day", date))
            .With("@target", SqlDbType.UniqueIdentifier, target?.Id)
            .With("@oldIn", SqlDbType.DateTime2, target?.InAt)
            .With("@oldOut", SqlDbType.DateTime2, target?.OutAt)
            .With("@newIn", SqlDbType.DateTime2, newIn)
            .With("@newOut", SqlDbType.DateTime2, newOut)
            .With("@reason", SqlDbType.NVarChar, Clip(reason))
            .With("@evidence", SqlDbType.VarBinary, evidence?.Bytes)
            .With("@evidenceType", SqlDbType.NVarChar, evidence?.Type), cancellationToken);
        if (!approve) return id;
        var request = (await RequestsAsync(central, transaction, "request.RequestID = @id", cancellationToken, ("@id", id)))[0];
        await ApplyAsync(central, transaction, actor, settings, request, newIn, newOut, "Correction", now, cancellationToken);
        await DecideRowAsync(central, transaction, id, "Approved", null, free ? "موافقة تلقائية (الموافقة غير مطلوبة)" : "موافقة تلقائية (فرق بسيط)", null, cancellationToken);
        return null;
    }

    /// <summary>لم يُطلب تغييره، أو تغيّر عن المسجل بهذا الفرق على الأكثر. وقت لم يُسجَّل أصلاً ليس تصحيحاً بسيطاً.</summary>
    private static bool Within(DateTime? wanted, DateTime? recorded, int minutes) => wanted is not DateTime time || (recorded is DateTime old && Math.Abs((time - old).TotalMinutes) <= minutes);

    /// <summary>يطبق طلباً على الفترة: يعدّلها أو ينشئها، مع سجل التعديل. الأوقات الأصلية تبقى.</summary>
    private static async Task ApplyAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, Request request, DateTime? newIn, DateTime? newOut, string source, DateTime now, CancellationToken cancellationToken)
    {
        CheckLock(settings, request.WorkDate);
        var shifts = settings.Shifts;
        var target = request.AttendanceId;
        if (target is null && request.Kind == "In" && newIn is DateTime wanted && newOut is null)
        {
            // سجّل حضوره بعد أن أرسل الطلب.
            target = (await LaterPeriodAsync(central, transaction, actor.BusinessId, request.EmployeeId, AttendanceRules.LocalDay(wanted, Zone), wanted, shifts, now, cancellationToken))?.Id;
        }

        if (target is Guid id)
        {
            var period = (await PeriodsAsync(central, transaction, "period.AttendanceID = @id", now, shifts, cancellationToken, ("@id", id))).FirstOrDefault()
                ?? throw new AttendanceException("سجل الدوام المطلوب تصحيحه أُلغي.", StatusCodes.Status409Conflict);
            await UpdateAsync(central, transaction, actor, period, newIn ?? period.InAt, newOut ?? period.OutAt, source, request.Id, request.Reason, shifts, now, cancellationToken, reviewed: newOut is not null);
            return;
        }

        var inAt = newIn ?? throw new AttendanceException("وقت الحضور مطلوب.");
        await CheckTimesAsync(central, transaction, actor.BusinessId, request.EmployeeId, null, inAt, newOut, shifts, now, cancellationToken);
        var created = await InsertAsync(central, transaction, actor, request.EmployeeId, request.EmployeeName, request.BranchId, AttendanceRules.LocalDay(inAt, Zone), inAt, newOut, source, null, cancellationToken);
        await WriteLogAsync(central, transaction, actor.BusinessId, created, "Create", source, inAt, newOut, request.Id, request.Reason, actor.UserId, actor.DisplayName, cancellationToken);
    }

    /// <param name="reviewed">false: لم يُنظر في وقت الانصراف، فالتقديري يبقى للمراجعة.</param>
    private static async Task UpdateAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendancePeriod period, DateTime inAt, DateTime? outAt, string source, Guid? requestId, string? reason, ShiftRules shifts, DateTime now, CancellationToken cancellationToken, bool reviewed = true)
    {
        await CheckTimesAsync(central, transaction, actor.BusinessId, period.EmployeeId, period, inAt, outAt, shifts, now, cancellationToken);
        await RunAsync(Command(central, transaction,
            """
            UPDATE dbo.StaffAttendance
            SET InSource = CASE WHEN InAt = @in AND InSource <> N'Requested' THEN InSource ELSE @source END,
                OutSource = CASE WHEN @out IS NULL THEN NULL WHEN OutAt = @out THEN OutSource ELSE @source END,
                NeedsReview = CASE WHEN @out IS NULL OR @reviewed = 0 THEN NeedsReview ELSE 0 END,
                InAt = @in, OutAt = @out, WorkDate = @day
            WHERE AttendanceID = @id;
            """,
            ("@in", inAt), ("@source", source), ("@day", AttendanceRules.LocalDay(inAt, Zone)), ("@id", period.Id), ("@reviewed", reviewed))
            .With("@out", SqlDbType.DateTime2, outAt), cancellationToken);
        // اعتماد حضور فُتح بالطلب بوقته نفسه: إضافة لا تعديل.
        var added = period.InSource == AttendanceRules.Requested && inAt == period.InAt;
        await WriteLogAsync(central, transaction, actor.BusinessId, period, added ? "Create" : "Update", source, inAt, outAt, requestId, reason, actor.UserId, actor.DisplayName, cancellationToken);
    }

    private static async Task<AttendancePeriod> InsertAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, Guid employee, string employeeName, Guid branch, DateOnly day, DateTime inAt, DateTime? outAt, string source, Guid? key, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var punched = source == AttendanceRules.Punch;
        await RunAsync(Command(central, transaction,
            """
            INSERT INTO dbo.StaffAttendance
                (AttendanceID, BusinessID, EmployeeID, EmployeeName, BranchID, BranchName, WorkDate, InAt, OutAt, InSource, OutSource, OriginalIn, InDeviceID, InKey, CreatedByID, CreatedByName)
            VALUES (@id, @business, @employee, @name, @branch, ISNULL((SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch), N''), @day, @in, @out, @source,
                    CASE WHEN @out IS NULL THEN NULL ELSE @source END, @original, @device, @key, @actor, @actorName);
            """,
            ("@id", id), ("@business", actor.BusinessId), ("@employee", employee), ("@name", employeeName), ("@branch", branch), ("@day", day), ("@in", inAt), ("@source", source),
            ("@actor", actor.UserId), ("@actorName", actor.DisplayName))
            .With("@out", SqlDbType.DateTime2, outAt)
            .With("@original", SqlDbType.DateTime2, punched ? inAt : null)
            .With("@device", SqlDbType.UniqueIdentifier, punched ? actor.DeviceId : null)
            .With("@key", SqlDbType.UniqueIdentifier, key), cancellationToken);
        return new AttendancePeriod { Id = id, EmployeeId = employee, EmployeeName = employeeName, BranchId = branch, WorkDate = day, InAt = inAt, OutAt = outAt, InSource = source };
    }

    private static async Task CheckTimesAsync(
        SqlConnection central, SqlTransaction transaction, Guid business, Guid employee, AttendancePeriod? self, DateTime? inAt, DateTime? outAt, ShiftRules shifts, DateTime now, CancellationToken cancellationToken)
    {
        if (inAt is not DateTime start) throw new AttendanceException("وقت الحضور مطلوب.");
        if (outAt is DateTime end)
        {
            if (end <= start) throw new AttendanceException("وقت الانصراف يجب أن يكون بعد وقت الحضور.");
            if (end - start > TimeSpan.FromHours(24)) throw new AttendanceException("مدة الدوام أكثر من 24 ساعة. تحقق من التاريخ والوقت.");
        }

        var day = AttendanceRules.LocalDay(start, Zone);
        var near = await PeriodsAsync(central, transaction, "period.BusinessID = @business AND period.EmployeeID = @employee AND period.WorkDate BETWEEN @from AND @to",
            now, shifts, cancellationToken, ("@business", business), ("@employee", employee), ("@from", day.AddDays(-2)), ("@to", day.AddDays(2)));
        string Local(DateTime? time) => time is DateTime value ? TimeZoneInfo.ConvertTimeFromUtc(value, Zone).ToString("HH:mm") : "—";
        // دوام جارٍ واحد للموظف: حضور أبكر بلا انصراف لا يُفتح فوقه، وإلا حُسب الوقت نفسه مرتين.
        if (outAt is null && near.FirstOrDefault(period => period.Id != self?.Id && period.State == AttendanceRules.Working) is { } running
            && AttendanceRules.StateOf(new() { InAt = start, WorkDate = day }, now, AttendanceRules.LocalDay(now, Zone), shifts) == AttendanceRules.Working)
        {
            throw new AttendanceException($"للموظف دوام جارٍ منذ {Local(running.InAt)}. عدّل وقت حضوره بدل فتح دوام ثانٍ.", StatusCodes.Status409Conflict);
        }

        if (AttendanceRules.Overlap(start, outAt, self?.Id, near, now) is { } other)
        {
            throw new AttendanceException($"الوقت يتداخل مع دوام مسجّل ({other.WorkDate:yyyy-MM-dd}: {Local(other.InAt)} – {Local(other.OutAt)}).", StatusCodes.Status409Conflict);
        }
    }

    private static void CheckLock(AttendanceSettings settings, DateOnly date)
    {
        if (settings.Date("lockPeriods") is DateOnly locked && date <= locked)
        {
            throw new AttendanceException($"فترة الدوام مغلقة حتى {locked:yyyy-MM-dd} ولا يمكن تعديلها.", StatusCodes.Status409Conflict);
        }
    }

    private static Task MarkForReviewAsync(SqlConnection central, SqlTransaction transaction, Guid id, CancellationToken cancellationToken) =>
        RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendance SET NeedsReview = 1 WHERE AttendanceID = @id AND OutAt IS NULL;", ("@id", id)), cancellationToken);

    private static async Task<bool> KeyUsedAsync(SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, Guid key, CancellationToken cancellationToken) =>
        await CountAsync(central, transaction, """
            SELECT (SELECT COUNT(*) FROM dbo.StaffAttendance WHERE BusinessID = @business AND EmployeeID = @employee AND (InKey = @key OR OutKey = @key))
                 + (SELECT COUNT(*) FROM dbo.StaffAttendanceBreaks WHERE BreakID = @key AND EmployeeID = @employee)
                 + (SELECT COUNT(*) FROM dbo.StaffAttendanceRequests WHERE RequestID = @key AND EmployeeID = @employee);
            """,
            cancellationToken, ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@key", key)) > 0;

    private static async Task<int> CountAsync(SqlConnection central, SqlTransaction? transaction, string sql, CancellationToken cancellationToken, params (string, object?)[] values)
    {
        await using var command = Command(central, transaction, sql, values);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static Task DecideRowAsync(SqlConnection central, SqlTransaction transaction, Guid id, string status, Guid? by, string byName, string? note, CancellationToken cancellationToken) =>
        RunAsync(Command(central, transaction,
            "UPDATE dbo.StaffAttendanceRequests SET Status = @status, DecidedAt = SYSUTCDATETIME(), DecidedByID = @by, DecidedByName = @byName, DecisionNote = @note WHERE RequestID = @id AND Status = N'Pending';",
            ("@id", id), ("@status", status), ("@byName", byName))
            .With("@by", SqlDbType.UniqueIdentifier, by)
            .With("@note", SqlDbType.NVarChar, Clip(note)), cancellationToken);

    private static string? Clip(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { Length: > 500 } value ? value[..500] : text.Trim();

    /// <summary>
    /// قاعدة الدوام: المركز إن كان الجهاز مربوطاً به (حتى لو انقطع: لا تُكتب نسخة محلية تضيع)، وإلا قاعدة الجهاز الواحد.
    /// </summary>
    internal async Task<SqlConnection> OpenDatabaseAsync(CancellationToken cancellationToken)
    {
        var settings = CentralFollowerRoute.Current?.Central ?? await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        if (settings is not null && CentralReachability.IsOffline) throw new AttendanceException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        var connection = new SqlConnection(settings is null
            ? connections.CreateBranchConnectionString()
            : new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName)) { ConnectTimeout = CentralReachability.ConnectTimeout(6) }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (await CountAsync(connection, null, "SELECT CASE WHEN OBJECT_ID(N'dbo.StaffAttendanceBreaks', N'U') IS NULL THEN 0 ELSE 1 END;", cancellationToken) == 1) return connection;
        }
        catch (Exception exception)
        {
            await connection.DisposeAsync();
            if (exception is not (SqlException or InvalidOperationException or TimeoutException)) throw;
            logger.LogInformation(exception, "The attendance database was not reachable.");
            throw new AttendanceException(settings is null ? "تعذر الاتصال بقاعدة البيانات." : CentralRequired, StatusCodes.Status503ServiceUnavailable);
        }

        await connection.DisposeAsync();
        throw new AttendanceException(MigrationMissing, StatusCodes.Status503ServiceUnavailable);
    }
}
