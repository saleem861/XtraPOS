using System.Data;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Attendance;

/// <summary>«التحقق والرقابة»: كلها اختيارية ومعطلة. يُجمع ما فُعّل فقط، لحظة التسجيل فقط.</summary>
public sealed partial class AttendanceService
{
    /// <summary>ما يعرفه الخادم عن الطلب نفسه.</summary>
    /// <param name="Fingerprint">يتحقق من بصمة الهاتف: true تحقق منها، false لا بصمة لهذا الموظف على جهازه، ويرمي إن كانت مطلوبة ولم تصح.</param>
    public sealed record PunchContext(IPAddress? Address = null, Func<Task<bool>>? Fingerprint = null);

    private const int PinTries = 5;
    private static readonly TimeSpan PinLock = TimeSpan.FromMinutes(10);
    private static readonly PasswordHasher<object> PinHasher = new();

    private sealed record Verified(Guid Branch, List<string> Methods, int? Distance, bool Outside, AttendanceProof Proof, string? Address, (byte[] Bytes, string Type)? Photo);

    private static AttendanceException Refused(AttendanceSettings settings, string message) =>
        new(message, StatusCodes.Status403Forbidden, new { canAsk = settings.On("exceptions") && settings.On("forgotRequests") });

    /// <summary>الفرع الذي يُسجَّل فيه: من الرمز الممسوح، ثم ما اختاره الموظف إن كان ذلك مطلوباً، ثم فرع جهازه.</summary>
    private static async Task<Guid> PunchBranchAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, AttendanceProof proof, DateTime now, CancellationToken cancellationToken)
    {
        var branch = actor.BranchId;
        if (settings.On("qr"))
        {
            branch = AttendanceProofRules.ReadQr(await SecretAsync(central, transaction, actor.BusinessId, cancellationToken), proof.Qr, now)
                ?? throw Refused(settings, "امسح رمز الدوام المعروض الآن في الفرع.");
        }
        else if (settings.On("manualBranch"))
        {
            branch = proof.BranchId ?? throw new AttendanceException("اختر الفرع الذي تعمل فيه.");
        }

        if (branch != actor.BranchId && await CountAsync(central, transaction,
                "SELECT COUNT(*) FROM dbo.UserBranchAccess AS access INNER JOIN dbo.Branches AS branch ON branch.BranchID = access.BranchID WHERE access.UserID = @employee AND access.BranchID = @branch AND access.IsActive = 1 AND branch.BusinessID = @business;",
                cancellationToken, ("@employee", actor.UserId), ("@branch", branch), ("@business", actor.BusinessId)) == 0)
        {
            throw new AttendanceException("لست مصرحاً بالعمل في هذا الفرع.", StatusCodes.Status403Forbidden);
        }

        return branch;
    }

    private static async Task<Verified> VerifyAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, Guid branch, AttendanceProof proof, PunchContext context, bool arriving, CancellationToken cancellationToken)
    {
        if (arriving && settings.On("homeOnly") && Guid.TryParse(settings.Value("homeOnly"), out var home) && home != branch) throw Refused(settings, "تسجيل حضورك محصور في فرعك المحدد.");
        var methods = new List<string>();
        if (settings.On("qr")) methods.Add("qr");
        if (settings.On("network"))
        {
            if (!AttendanceProofRules.OnBranchNetwork(settings, context.Address)) throw Refused(settings, "التسجيل من شبكة الفرع فقط. اتصل بإنترنت الفرع ثم أعد المحاولة.");
            methods.Add("network");
        }

        if (settings.On("devices"))
        {
            if (!settings.Lists("devices", actor.DeviceId.ToString())) throw Refused(settings, "هذا الجهاز غير معتمد لتسجيل الدوام.");
            methods.Add("device");
        }

        int? distance = null;
        var outside = false;
        if (settings.On("location"))
        {
            var place = (await ListAsync(Command(central, transaction, "SELECT Latitude, Longitude FROM dbo.Branches WHERE BranchID = @branch AND Latitude IS NOT NULL AND Longitude IS NOT NULL;", ("@branch", branch)),
                reader => (Latitude: reader.GetDecimal(0), Longitude: reader.GetDecimal(1)), cancellationToken)).Cast<(decimal Latitude, decimal Longitude)?>().FirstOrDefault();
            var known = proof is { Latitude: >= -90 and <= 90, Longitude: >= -180 and <= 180 } && (proof.Accuracy ?? 0) <= AttendanceProofRules.WorstAccuracy;
            if (known && place is not null)
            {
                distance = AttendanceProofRules.Distance(proof.Latitude!.Value, proof.Longitude!.Value, place.Value.Latitude, place.Value.Longitude);
                outside = AttendanceProofRules.Outside(distance.Value, settings.Number("location") ?? 150, proof.Accuracy);
                methods.Add("location");
            }

            // فرع بلا موقع محفوظ لا يُمنع أحد فيه.
            if (settings.On("blockOutside") && place is not null)
            {
                if (!known) throw Refused(settings, "تعذر تحديد موقعك بدقة. اسمح للتطبيق بالموقع ثم أعد المحاولة.");
                if (outside) throw Refused(settings, $"أنت خارج الفرع بنحو {distance} متر. سجّل دوامك من داخل الفرع.");
            }
        }

        if (settings.On("pin"))
        {
            await CheckPinAsync(central, transaction, actor, proof, cancellationToken);
            methods.Add("pin");
        }

        (byte[], string)? photo = null;
        if (settings.On("photo"))
        {
            photo = AttendanceProofRules.Image(proof.Photo) ?? throw new AttendanceException("التقط صورتك لتسجيل الدوام.");
            methods.Add("photo");
        }

        // آخرها: تحدي البصمة لمرة واحدة، فلا يضيع بسبب خطأ قبله.
        if (settings.On("fingerprint") && context.Fingerprint is not null && await context.Fingerprint()) methods.Add("fingerprint");

        return new(branch, methods, distance, outside, proof, settings.On("network") ? context.Address?.ToString() : null, photo);
    }

    private static async Task SaveCheckAsync(
        SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceSettings settings, Guid key, Guid? attendance, string side, Verified verified, DateTime now, CancellationToken cancellationToken)
    {
        // بلا إعداد مفعّل لا يُكتب شيء، والبصمة وحدها لا تحتاج سجلاً.
        if (verified.Methods.All(method => method == "fingerprint") && !settings.On("deviceInfo") && !settings.On("location")) return;
        var info = settings.On("deviceInfo") ? verified.Proof.DeviceInfo?.Trim() : null;
        await RunAsync(Command(central, transaction,
            """
            INSERT INTO dbo.StaffAttendanceChecks
                (PunchID, BusinessID, AttendanceID, EmployeeID, Side, PunchedAt, Methods, OutsideBranch, DistanceMeters, Latitude, Longitude, Accuracy, IpAddress, DeviceInfo, Photo, PhotoType)
            VALUES (@id, @business, @attendance, @employee, @side, @now, @methods, @outside, @distance, @latitude, @longitude, @accuracy, @address, @info, @photo, @type);
            """,
            ("@id", key), ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@side", side), ("@now", now), ("@methods", string.Join(',', verified.Methods)), ("@outside", verified.Outside))
            .With("@attendance", SqlDbType.UniqueIdentifier, attendance)
            .With("@distance", SqlDbType.Int, verified.Distance)
            .With("@latitude", SqlDbType.Decimal, settings.On("location") && verified.Distance is not null ? Math.Round(verified.Proof.Latitude!.Value, 6) : null)
            .With("@longitude", SqlDbType.Decimal, settings.On("location") && verified.Distance is not null ? Math.Round(verified.Proof.Longitude!.Value, 6) : null)
            .With("@accuracy", SqlDbType.Int, settings.On("location") && verified.Proof.Accuracy is >= 0 and < 1_000_000 ? (int)verified.Proof.Accuracy.Value : null)
            .With("@address", SqlDbType.NVarChar, verified.Address)
            .With("@info", SqlDbType.NVarChar, info is { Length: > 300 } ? info[..300] : info)
            .With("@photo", SqlDbType.VarBinary, verified.Photo?.Bytes)
            .With("@type", SqlDbType.NVarChar, verified.Photo?.Type), cancellationToken);
    }

    /// <summary>خمس محاولات خاطئة تقفل الرمز عشر دقائق. تُحفظ المحاولة خارج معاملة التسجيل حتى لا تضيع مع رفضه.</summary>
    private static async Task CheckPinAsync(SqlConnection central, SqlTransaction transaction, PosDeviceContext actor, AttendanceProof proof, CancellationToken cancellationToken)
    {
        (string, object?)[] self = [("@business", actor.BusinessId), ("@employee", actor.UserId)];
        var saved = await ListAsync(Command(central, transaction, "SELECT PinHash, CASE WHEN LockedUntil > SYSUTCDATETIME() THEN 1 ELSE 0 END FROM dbo.StaffAttendancePins WHERE BusinessID = @business AND EmployeeID = @employee;", self),
            reader => (Hash: reader.GetString(0), Locked: reader.GetInt32(1) == 1), cancellationToken);
        if (saved.Count == 0)
        {
            if (!AttendanceProofRules.ValidPin(proof.NewPin)) throw new AttendanceException("اختر رمز دوام خاصاً بك من 4 إلى 8 أرقام.", StatusCodes.Status403Forbidden, new { newPin = true });
            await RunAsync(Command(central, transaction, "INSERT INTO dbo.StaffAttendancePins (BusinessID, EmployeeID, PinHash) VALUES (@business, @employee, @hash);",
                [.. self, ("@hash", PinHasher.HashPassword(actor, proof.NewPin!))]), cancellationToken);
            return;
        }

        if (saved[0].Locked) throw new AttendanceException("محاولات خاطئة كثيرة. أعد المحاولة بعد عشر دقائق.", StatusCodes.Status429TooManyRequests);
        if (proof.Pin is not null && PinHasher.VerifyHashedPassword(actor, saved[0].Hash, proof.Pin) != PasswordVerificationResult.Failed)
        {
            await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendancePins SET Failures = 0, LockedUntil = NULL WHERE BusinessID = @business AND EmployeeID = @employee AND Failures > 0;", self), cancellationToken);
            return;
        }

        throw new WrongPinException();
    }

    private sealed class WrongPinException() : AttendanceException("رمز الدوام غير صحيح.", StatusCodes.Status403Forbidden);

    private static Task CountWrongPinAsync(SqlConnection central, PosDeviceContext actor, CancellationToken cancellationToken) =>
        RunAsync(Command(central, null,
            """
            UPDATE dbo.StaffAttendancePins
            SET LockedUntil = CASE WHEN Failures + 1 >= @tries THEN DATEADD(SECOND, @lock, SYSUTCDATETIME()) ELSE LockedUntil END,
                Failures = CASE WHEN Failures + 1 >= @tries THEN 0 ELSE Failures + 1 END
            WHERE BusinessID = @business AND EmployeeID = @employee;
            """, ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@tries", PinTries), ("@lock", (int)PinLock.TotalSeconds)), cancellationToken);

    public async Task<object> ResetPinAsync(PosDeviceContext actor, bool all, Guid employee, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        if ((await EmployeesAsync(central, ScopeValues(actor, all), cancellationToken)).All(person => person.Id != employee)) throw new AttendanceException("الموظف غير موجود ضمن فروعك.", StatusCodes.Status404NotFound);
        if (employee == actor.UserId && !all) throw new AttendanceException("يعيد تعيين رمزك مسؤول آخر.", StatusCodes.Status403Forbidden);
        await RunAsync(Command(central, null, "DELETE FROM dbo.StaffAttendancePins WHERE BusinessID = @business AND EmployeeID = @employee;", ("@business", actor.BusinessId), ("@employee", employee)), cancellationToken);
        logger.LogInformation("Attendance code of {Employee} reset by {User}.", employee, actor.UserId);
        return new { message = "حُذف الرمز. يختار الموظف رمزاً جديداً عند أول تسجيل." };
    }

    private static async Task<byte[]> SecretAsync(SqlConnection central, SqlTransaction? transaction, Guid business, CancellationToken cancellationToken)
    {
        await using var command = Command(central, transaction,
            """
            INSERT INTO dbo.StaffAttendanceSecrets (BusinessID, Secret)
            SELECT @business, @new WHERE NOT EXISTS (SELECT 1 FROM dbo.StaffAttendanceSecrets WITH (UPDLOCK, HOLDLOCK) WHERE BusinessID = @business);
            SELECT Secret FROM dbo.StaffAttendanceSecrets WHERE BusinessID = @business;
            """, ("@business", business), ("@new", RandomNumberGenerator.GetBytes(32)));
        return (byte[])(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>الرمز المعروض على شاشة الفرع. للمسؤول فقط، حتى لا يعرضه الموظف على هاتفه وهو بعيد.</summary>
    public async Task<object> QrAsync(PosDeviceContext actor, bool all, Guid? branchId, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var branches = await BranchesAsync(central, ScopeValues(actor, all), cancellationToken);
        var branch = branches.FirstOrDefault(entry => entry.Id == (branchId ?? actor.BranchId)) ?? throw new AttendanceException("الفرع غير موجود ضمن فروعك.", StatusCodes.Status404NotFound);
        var (code, expiresIn) = AttendanceProofRules.Qr(await SecretAsync(central, null, actor.BusinessId, cancellationToken), branch.Id, await NowAsync(central, null, cancellationToken));
        return new { code, expiresIn, branchId = branch.Id, branchName = branch.Name };
    }

    /// <summary>«تثبيت موقع الفرع»: نفس الموقع المستعمل في «تحديد المواقع» والجرد.</summary>
    public async Task<object> SetLocationAsync(PosDeviceContext actor, bool all, Guid branch, decimal latitude, decimal longitude, CancellationToken cancellationToken)
    {
        if (latitude is < -90 or > 90 || longitude is < -180 or > 180) throw new AttendanceException("الموقع غير صالح.");
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var changed = await RunAsync(Command(central, null,
            $"UPDATE branch SET Latitude = @latitude, Longitude = @longitude, LocationSetAt = SYSUTCDATETIME(), LocationSetBy = @name FROM dbo.Branches AS branch WHERE branch.BranchID = @branch AND branch.BusinessID = @business AND {string.Format(Scope, "branch")};",
            [.. ScopeValues(actor, all), ("@branch", branch), ("@latitude", Math.Round(latitude, 6)), ("@longitude", Math.Round(longitude, 6)), ("@name", actor.DisplayName)]), cancellationToken);
        if (changed == 0) throw new AttendanceException("الفرع غير موجود ضمن فروعك.", StatusCodes.Status404NotFound);
        return new { message = "حُفظ موقع الفرع." };
    }

    public sealed record CheckRow(Guid Id, Guid? AttendanceId, Guid EmployeeId, string Side, DateTime At, string Methods, bool Outside, int? Distance, string? Address, string? DeviceInfo, bool HasPhoto);

    private static Task<List<CheckRow>> ChecksAsync(SqlConnection central, Guid business, DateTime from, DateTime to, CancellationToken cancellationToken) =>
        ListAsync(Command(central, null,
            """
            SELECT PunchID, AttendanceID, EmployeeID, Side, PunchedAt, Methods, OutsideBranch, DistanceMeters, IpAddress, DeviceInfo, CASE WHEN Photo IS NULL THEN 0 ELSE 1 END
            FROM dbo.StaffAttendanceChecks WHERE BusinessID = @business AND PunchedAt >= @from AND PunchedAt < @to;
            """, ("@business", business), ("@from", from), ("@to", to)),
            reader => new CheckRow(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), Utc(reader, 4), reader.GetString(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7), Text(reader, 8), Text(reader, 9), reader.GetInt32(10) == 1), cancellationToken);

    /// <summary>صورة التسجيل أو إثبات الطلب، لمن يدير هذا الموظف فقط.</summary>
    public async Task<(byte[] Bytes, string Type)> ImageAsync(PosDeviceContext actor, bool all, Guid id, bool evidence, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var sql = evidence
            ? $"SELECT request.Evidence, request.EvidenceType FROM dbo.StaffAttendanceRequests AS request WHERE request.RequestID = @id AND request.BusinessID = @business AND request.Evidence IS NOT NULL AND {string.Format(Scope, "request")};"
            : $"SELECT proof.Photo, proof.PhotoType FROM dbo.StaffAttendanceChecks AS proof INNER JOIN dbo.StaffAttendance AS period ON period.AttendanceID = proof.AttendanceID WHERE proof.PunchID = @id AND proof.BusinessID = @business AND proof.Photo IS NOT NULL AND {string.Format(Scope, "period")};";
        var found = await ListAsync(Command(central, null, sql, [.. ScopeValues(actor, all), ("@id", id)]), reader => (Bytes: (byte[])reader.GetValue(0), Type: reader.GetString(1)), cancellationToken);
        return found.Count > 0 ? found[0] : throw new AttendanceException("الصورة غير موجودة، أو انتهت مدة حفظها.", StatusCodes.Status404NotFound);
    }

    /// <summary>بعد مدة الاحتفاظ تُمحى الصور والمواقع والعناوين، وتبقى الحركة ونوع التحقق.</summary>
    private static async Task ForgetOldChecksAsync(SqlConnection central, Guid business, AttendanceSettings general, CancellationToken cancellationToken)
    {
        if (general.Number("keepChecks") is not int days) return;
        await RunAsync(Command(central, null,
            """
            UPDATE dbo.StaffAttendanceChecks SET Photo = NULL, PhotoType = NULL, Latitude = NULL, Longitude = NULL, Accuracy = NULL, IpAddress = NULL, DeviceInfo = NULL
            WHERE BusinessID = @business AND PunchedAt < DATEADD(DAY, -@days, SYSUTCDATETIME())
              AND (Photo IS NOT NULL OR Latitude IS NOT NULL OR IpAddress IS NOT NULL OR DeviceInfo IS NOT NULL);
            """, ("@business", business), ("@days", days)), cancellationToken);
    }

    public sealed record ActivityRow(Guid EmployeeId, DateOnly Date, DateTime First, DateTime Last, int Count);

    /// <summary>أول وآخر عملية بيع مكتملة لكل موظف في اليوم. للمقارنة فقط، ولا تغيّر الدوام.</summary>
    private static async Task<List<ActivityRow>> ActivityAsync(SqlConnection central, Guid business, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        if (await CountAsync(central, null, "SELECT CASE WHEN OBJECT_ID(N'dbo.Sales', N'U') IS NULL THEN 0 ELSE 1 END;", cancellationToken) == 0) return [];
        var start = AttendanceRules.ToUtc(from, "00:00", Zone)!.Value;
        var end = AttendanceRules.ToUtc(to.AddDays(1), "00:00", Zone)!.Value;
        var hours = await ListAsync(Command(central, null,
            """
            SELECT CashierUserID, MIN(CompletedAt), MAX(CompletedAt), COUNT(*) FROM dbo.Sales
            WHERE BusinessID = @business AND Status = N'Completed' AND CompletedAt >= @from AND CompletedAt < @to
            GROUP BY CashierUserID, DATEDIFF(HOUR, @from, CompletedAt);
            """, ("@business", business), ("@from", start), ("@to", end)),
            reader => (Employee: reader.GetGuid(0), First: Utc(reader, 1), Last: Utc(reader, 2), Count: reader.GetInt32(3)), cancellationToken);
        return hours.GroupBy(row => (row.Employee, Day: AttendanceRules.LocalDay(row.First, Zone)))
            .Select(group => new ActivityRow(group.Key.Employee, group.Key.Day, group.Min(row => row.First), group.Max(row => row.Last), group.Sum(row => row.Count))).ToList();
    }
}
