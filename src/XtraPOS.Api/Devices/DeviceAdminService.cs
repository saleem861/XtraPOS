using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Devices;

/// <summary>آخر موظف عمل على الجهاز، أو أكثرهم عملاً عليه. Sales = عدد العمليات (فواتير وجرد).</summary>
public sealed record DeviceAdminWorker(string Name, DateTime? At, int Sales);

/// <summary>جهاز (موبايل أو حاسوب) كما يظهر للمدير في «أجهزة الشركة».</summary>
public sealed record DeviceAdminRow(
    int PosNumber,
    string Name,
    Guid BranchId,
    string? BranchName,
    string Kind,
    string? Platform,
    bool Stopped,
    bool IsCurrent,
    DateTime? LastSeenAt,
    DeviceAdminWorker? LastUser,
    DeviceAdminWorker? TopUser,
    bool Managed = true,
    Guid? DeviceId = null,
    bool SetupPending = false);

public sealed record DeviceAdminList(IReadOnlyList<DeviceAdminRow> Devices, int ActivityDays);

public sealed record DeviceRenameRequest(string? Name);

/// <summary>فحص توفر اسم الجهاز: Name بعد التنظيف، Message سبب عدم التوفر.</summary>
public sealed record DeviceNameCheck(string Name, bool Available, string? Message);

public sealed class DeviceAdminException(string message, int status = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// «أجهزة الشركة» في شاشة الترخيص (طلب المالك 16 ديسمبر 2026)، للمدير فقط:
/// كل نقاط البيع والموبايلات من سجل نقاط المركز، مع آخر موظف عمل على كل جهاز وأكثرهم عملاً عليه،
/// وإعادة تسمية الجهاز، وإيقافه («فصل») فلا يُفتح عليه حتى يعيد المدير تشغيله. لا يُحذف شيء.
/// يعمل من حاسوب الفرع (عبر اتصال المركز المحفوظ) ومن الجهاز التابع (المركز مباشرة).
/// </summary>
public sealed class DeviceAdminService(CentralConnectionFileStore centrals, IServiceScopeFactory? scopes = null)
{
    public const int ActivityDays = 30;
    public const int MaxName = 100;
    public const string Stopped = "Stopped";

    public const string NoCentral = "هذا الجهاز غير مربوط بالمركز، فلا توجد أجهزة شركة لعرضها.";
    public const string Unreachable = "تعذر الاتصال بقاعدة المركز. تأكد من الإنترنت ثم حاول.";
    public const string SelfStop = "لا يمكنك إيقاف الجهاز الذي تعمل عليه الآن. افعل ذلك من جهاز آخر.";
    public const string UnknownPoint = "هذا الجهاز غير موجود. أعد فتح القائمة.";
    public const string NameTaken = "يوجد جهاز آخر بهذا الاسم في نفس الفرع. اختر اسماً مختلفاً.";

    public async Task<DeviceAdminList> ListAsync(CurrentPoint current, CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        var hasMobile = await TableExistsAsync(central, "dbo.CentralMobileDevices", cancellationToken);
        var hasLastUser = hasMobile && await ColumnExistsAsync(central, "dbo.CentralMobileDevices", "LastUserID", cancellationToken);
        var hasPointType = await ColumnExistsAsync(central, "dbo.CentralPosRegistry", "PointType", cancellationToken);

        var rows = new List<DeviceAdminRow>();
        await using (var command = new SqlCommand(
            $"""
            SELECT registry.PosNumber, registry.PosName, registry.BranchID, branch.BranchName, registry.Status, registry.DeviceID,
                   {(hasMobile ? "mobile.Platform, mobile.LastSeenAt" : "CAST(NULL AS nvarchar(20)), CAST(NULL AS datetime2(0))")},
                   {(hasLastUser ? "mobile.LastLoginAt, COALESCE(NULLIF(LTRIM(RTRIM(lastUser.FullName)), N''), lastUser.DisplayName, lastUser.Username)" : "CAST(NULL AS datetime2(0)), CAST(NULL AS nvarchar(200))")}
            FROM dbo.CentralPosRegistry AS registry
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
            {(hasMobile ? "LEFT JOIN dbo.CentralMobileDevices AS mobile ON mobile.DeviceID = registry.DeviceID AND mobile.PosNumber = registry.PosNumber" : "")}
            {(hasLastUser ? "LEFT JOIN dbo.Users AS lastUser ON lastUser.UserID = mobile.LastUserID" : "")}
            WHERE registry.Status IN (N'Active', N'Stopped')
              {(hasPointType ? "AND registry.PointType = N'Sales'" : "")}
              AND (branch.BranchID IS NULL OR branch.IsActive = 1);
            """,
            central))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var number = reader.GetInt32(0);
                var branchId = reader.GetGuid(2);
                Guid? deviceId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
                var platform = reader.IsDBNull(6) ? null : reader.GetString(6);
                var lastLogin = reader.IsDBNull(8) ? (DateTime?)null : Utc(reader.GetDateTime(8));
                var neverLoggedIn = hasLastUser && platform is not null && lastLogin is null;
                var lastName = reader.IsDBNull(9) ? null : reader.GetString(9);
                rows.Add(new DeviceAdminRow(
                    number,
                    reader.GetString(1),
                    branchId,
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    KindOf(platform),
                    platform,
                    string.Equals(reader.GetString(4), Stopped, StringComparison.Ordinal),
                    current.Matches(number, branchId, deviceId),
                    reader.IsDBNull(7) ? null : Utc(reader.GetDateTime(7)),
                    lastName is null ? null : new DeviceAdminWorker(lastName, lastLogin, 0),
                    null,
                    true,
                    deviceId,
                    neverLoggedIn));
            }
        }

        rows.AddRange(await MainStationsAsync(central, rows, current, cancellationToken));
        var (byDevice, byStation) = await ActivityAsync(central, cancellationToken);
        var result = rows
            .Select(row => WithActivity(row, Merge(
                row.DeviceId is Guid id ? byDevice.GetValueOrDefault(id) : null,
                StationActivity(row) ? byStation.GetValueOrDefault((row.BranchId, row.PosNumber)) : null)))
            .OrderByDescending(row => row.IsCurrent)
            .ThenBy(row => row.BranchName ?? "", StringComparer.CurrentCulture)
            .ThenBy(row => row.PosNumber)
            .ToArray();
        return new DeviceAdminList(result, ActivityDays);
    }

    public async Task RenameAsync(int posNumber, string? name, CancellationToken cancellationToken)
    {
        var text = NormalizeName(name);
        await using var central = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        var point = await ReadPointAsync(central, transaction, posNumber, cancellationToken)
            ?? throw new DeviceAdminException(UnknownPoint, StatusCodes.Status404NotFound);
        await RenamePointAsync(central, transaction, posNumber, point, text, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// «أجهزة الشركة»: إعادة تسمية كاونتر فرع رئيسي (محطة على المركز خارج سجل النقاط، رقمها لكل فرع)
    /// من أي جهاز للمدير (طلب المالك 17 ديسمبر 2026). يتغير في المركز فيظهر عند كل النقاط؛ شاشة الحاسوب نفسه تبقى باسمها المحلي.
    /// </summary>
    public async Task RenameStationAsync(Guid branchId, int number, string? name, CancellationToken cancellationToken)
    {
        var text = NormalizeName(name);
        if (number <= 0 || number >= CentralFollowerRoute.StationNumberBase) throw new DeviceAdminException(UnknownPoint, StatusCodes.Status404NotFound);
        await using var central = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        if (!await TableExistsAsync(central, "dbo.POSStations", cancellationToken, transaction))
        {
            throw new DeviceAdminException(UnknownPoint, StatusCodes.Status404NotFound);
        }

        if (await NameTakenAsync(central, transaction, branchId, new NameExclusion(null, number, number), text, cancellationToken))
        {
            throw new DeviceAdminException(NameTaken, StatusCodes.Status409Conflict);
        }

        var hasDevices = await TableExistsAsync(central, "dbo.Devices", cancellationToken, transaction);
        await using var update = new SqlCommand(
            $"""
            {(hasDevices ? "UPDATE device SET DeviceName = @name FROM dbo.Devices AS device JOIN dbo.POSStations AS station ON station.StationID = device.StationID WHERE station.BranchID = @branch AND station.StationNumber = @number;" : "")}
            UPDATE dbo.POSStations SET StationName = @name WHERE BranchID = @branch AND StationNumber = @number AND IsActive = 1;
            SELECT @@ROWCOUNT;
            """,
            central,
            transaction);
        update.Parameters.Add("@name", SqlDbType.NVarChar, MaxName).Value = text;
        update.Parameters.Add("@number", SqlDbType.Int).Value = number;
        update.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        if (Convert.ToInt32(await update.ExecuteScalarAsync(cancellationToken)) == 0)
        {
            throw new DeviceAdminException(UnknownPoint, StatusCodes.Status404NotFound);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>هل هذا الجهاز مربوط بالمركز (جهاز تابع، أو حاسوب فرع له اتصال مركز محفوظ)؟</summary>
    public async Task<bool> HasCentralAsync(CancellationToken cancellationToken) =>
        CentralFollowerRoute.Current is not null || await CentralSettingsAsync(cancellationToken) is not null;

    /// <summary>
    /// اتصال المركز على حاسوب الفرع: ملف central-connection.json إن وُجد، وإلا ما يستعمله الترحيل ونقل النقود
    /// (dbo.SyncEndpoints في قاعدة الفرع). حاسوب المخزن (17 ديسمبر 2026) ليس عنده الملف، فكانت إعادة التسمية تُحفظ محلياً فقط.
    /// </summary>
    private async Task<SqlEndpointSettings?> CentralSettingsAsync(CancellationToken cancellationToken)
    {
        var saved = await centrals.ReadAsync(cancellationToken);
        if (saved is not null || scopes is null) return saved;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<SyncEndpointStore>().ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// «إعادة تسمية الجهاز» من إعدادات الجهاز نفسه (طلب المالك 17 ديسمبر 2026):
    /// هل الاسم مستخدم لجهاز آخر في نفس الفرع (سجل النقاط أو محطات المركز)؟
    /// </summary>
    public async Task<bool> CurrentNameTakenAsync(CurrentPoint current, string name, CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        var point = await ReadPointAsync(central, null, current.PosNumber, cancellationToken);
        return await NameTakenAsync(central, null, current.BranchId, Exclusion(current, point), name, cancellationToken);
    }

    /// <summary>
    /// يعيد تسمية الجهاز الحالي على المركز: نقطة في السجل (موبايل، تابع، حاسوب فرع مسجل) كما في «أجهزة الشركة»،
    /// وكاونتر الفرع الرئيسي (خارج السجل) في محطات المركز وأجهزته.
    /// </summary>
    public async Task RenameCurrentAsync(CurrentPoint current, string name, CancellationToken cancellationToken)
    {
        var text = NormalizeName(name);
        await using var central = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        var point = await ReadPointAsync(central, transaction, current.PosNumber, cancellationToken);
        if (OwnsPoint(current, point))
        {
            await RenamePointAsync(central, transaction, current.PosNumber, point!, text, cancellationToken, Exclusion(current, point));
        }
        else
        {
            if (await NameTakenAsync(central, transaction, current.BranchId, Exclusion(current, null), text, cancellationToken))
            {
                throw new DeviceAdminException(NameTaken, StatusCodes.Status409Conflict);
            }

            var hasStations = await TableExistsAsync(central, "dbo.POSStations", cancellationToken, transaction);
            var hasDevices = await TableExistsAsync(central, "dbo.Devices", cancellationToken, transaction);
            if (hasStations || hasDevices)
            {
                await using var update = new SqlCommand(
                    $"""
                    {(hasStations ? "UPDATE dbo.POSStations SET StationName = @name WHERE BranchID = @branch AND StationNumber = @number;" : "")}
                    {(hasDevices ? "UPDATE dbo.Devices SET DeviceName = @name WHERE DeviceID = @device;" : "")}
                    """,
                    central,
                    transaction);
                update.Parameters.Add("@name", SqlDbType.NVarChar, MaxName).Value = text;
                update.Parameters.Add("@number", SqlDbType.Int).Value = current.PosNumber;
                update.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = current.BranchId;
                update.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = (object?)current.DeviceId ?? DBNull.Value;
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>ما يُستثنى من فحص التكرار: الجهاز نفسه (رقمه في السجل ومحطتاه، أو محطة الكاونتر الرئيسي وحدها).</summary>
    private static NameExclusion Exclusion(CurrentPoint current, Point? point) =>
        !OwnsPoint(current, point)
            ? new NameExclusion(null, current.PosNumber, current.PosNumber)
            : CentralFollowerRoute.Current is not null
                ? new NameExclusion(current.PosNumber, CentralFollowerRoute.StationNumber(current.PosNumber), CentralFollowerRoute.StationNumber(current.PosNumber))
                : new NameExclusion(current.PosNumber, current.PosNumber, current.PosNumber);

    /// <summary>
    /// نقطة السجل بهذا الرقم هي هذا الجهاز؟ الجهاز التابع: نعم (رقمه من ربطه). حاسوب الفرع: فقط إن كانت مربوطة بجهازه،
    /// لأن رقم محطة الكاونتر الرئيسي لكل فرع وقد يساوي رقم موبايل في السجل (17 ديسمبر 2026: تسمية «جرار المخزن»).
    /// </summary>
    private static bool OwnsPoint(CurrentPoint current, Point? point) =>
        point is not null
        && point.BranchId == current.BranchId
        && (CentralFollowerRoute.Current is not null || (current.DeviceId is Guid id && point.DeviceId == id));

    private async Task RenamePointAsync(SqlConnection central, SqlTransaction transaction, int posNumber, Point point, string text, CancellationToken cancellationToken, NameExclusion? own = null)
    {
        var exclusion = own ?? new NameExclusion(posNumber, posNumber, CentralFollowerRoute.StationNumber(posNumber));
        if (await NameTakenAsync(central, transaction, point.BranchId, exclusion, text, cancellationToken))
        {
            throw new DeviceAdminException(NameTaken, StatusCodes.Status409Conflict);
        }

        var hasMobile = await TableExistsAsync(central, "dbo.CentralMobileDevices", cancellationToken, transaction);
        var hasSettings = await ColumnExistsAsync(central, "dbo.CentralPosDeviceSettings", "DeviceName", cancellationToken, transaction);
        var hasStations = await TableExistsAsync(central, "dbo.POSStations", cancellationToken, transaction);
        var hasDevices = await TableExistsAsync(central, "dbo.Devices", cancellationToken, transaction);
        await using var update = new SqlCommand(
            $"""
            UPDATE dbo.CentralPosRegistry SET PosName = @name WHERE PosNumber = @number;
            {(hasMobile ? "UPDATE dbo.CentralMobileDevices SET DeviceName = @name WHERE PosNumber = @number;" : "")}
            {(hasSettings ? "UPDATE dbo.CentralPosDeviceSettings SET DeviceName = @name WHERE DeviceID = @device;" : "")}
            {(hasStations ? StationRenameSql(hasMobile) : "")}
            {(hasDevices ? "UPDATE dbo.Devices SET DeviceName = @name WHERE DeviceID = @device;" : "")}
            """,
            central,
            transaction);
        update.Parameters.Add("@name", SqlDbType.NVarChar, MaxName).Value = text;
        update.Parameters.Add("@number", SqlDbType.Int).Value = posNumber;
        update.Parameters.Add("@followerNumber", SqlDbType.Int).Value = CentralFollowerRoute.StationNumber(posNumber);
        update.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = point.BranchId;
        update.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = (object?)point.DeviceId ?? DBNull.Value;
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// محطة النقطة على المركز: الموبايل/التابع محطته 100000 + رقمه فقط؛ حاسوب الفرع المسجل محطته برقمه.
    /// لا تُمس المحطتان معاً: رقم كاونتر الفرع الرئيسي قد يساوي رقم موبايل في نفس الفرع (المخزن: الكاونتر 1 و«موبايل الدكتور» 1).
    /// </summary>
    public static string StationRenameSql(bool hasMobile) => hasMobile
        ? """
          UPDATE dbo.POSStations SET StationName = @name
          WHERE BranchID = @branch
            AND StationNumber = CASE WHEN EXISTS (SELECT 1 FROM dbo.CentralMobileDevices WHERE PosNumber = @number) THEN @followerNumber ELSE @number END;
          """
        : "UPDATE dbo.POSStations SET StationName = @name WHERE BranchID = @branch AND StationNumber = @number;";

    /// <summary>
    /// الاسم مستخدم إن حمله جهاز آخر فعّال أو موقوف في نفس الفرع: نقطة في السجل، أو محطة على المركز
    /// (كاونترات الفروع الرئيسية ومحطات النقاط التابعة). المقارنة بلا فرق أحرف كبيرة/صغيرة ومسافات الأطراف.
    /// </summary>
    private static async Task<bool> NameTakenAsync(SqlConnection central, SqlTransaction? transaction, Guid branchId, NameExclusion exclusion, string name, CancellationToken cancellationToken)
    {
        var hasStations = await TableExistsAsync(central, "dbo.POSStations", cancellationToken, transaction);
        await using var command = new SqlCommand(
            $"""
            SELECT COUNT(*) FROM (
                SELECT PosName AS Name FROM dbo.CentralPosRegistry
                WHERE BranchID = @branch AND (@exceptPos IS NULL OR PosNumber <> @exceptPos) AND Status IN (N'Active', N'Stopped')
                {(hasStations ? "UNION ALL SELECT StationName FROM dbo.POSStations WHERE BranchID = @branch AND IsActive = 1 AND StationNumber NOT IN (@exceptStation, @exceptFollower)" : "")}
            ) AS taken
            WHERE LOWER(LTRIM(RTRIM(taken.Name))) = LOWER(@name);
            """,
            central,
            transaction);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@exceptPos", SqlDbType.Int).Value = (object?)exclusion.RegistryPos ?? DBNull.Value;
        command.Parameters.Add("@exceptStation", SqlDbType.Int).Value = exclusion.Station;
        command.Parameters.Add("@exceptFollower", SqlDbType.Int).Value = exclusion.FollowerStation;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = name;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }

    /// <summary>«فصل»: النقطة تبقى برقمها واسمها، والجهاز لا يُفتح حتى «إعادة التشغيل».</summary>
    public async Task SetStoppedAsync(int posNumber, bool stop, CurrentPoint current, CancellationToken cancellationToken)
    {
        await using var central = await OpenAsync(cancellationToken);
        var point = await ReadPointAsync(central, null, posNumber, cancellationToken)
            ?? throw new DeviceAdminException(UnknownPoint, StatusCodes.Status404NotFound);
        if (stop && current.Matches(posNumber, point.BranchId, point.DeviceId))
        {
            throw new DeviceAdminException(SelfStop, StatusCodes.Status409Conflict);
        }

        await using var update = new SqlCommand(
            "UPDATE dbo.CentralPosRegistry SET Status = @to WHERE PosNumber = @number AND Status = @from;",
            central);
        update.Parameters.Add("@to", SqlDbType.NVarChar, 20).Value = stop ? Stopped : "Active";
        update.Parameters.Add("@from", SqlDbType.NVarChar, 20).Value = stop ? "Active" : Stopped;
        update.Parameters.Add("@number", SqlDbType.Int).Value = posNumber;
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    public static string NormalizeName(string? name)
    {
        var text = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) throw new DeviceAdminException("اكتب اسم الجهاز.");
        if (text.Length > MaxName) throw new DeviceAdminException($"اسم الجهاز طويل جداً (حتى {MaxName} حرفاً).");
        return text;
    }

    /// <summary>Android/iOS = موبايل، Windows تابع = حاسوب تابع، بلا سجل موبايل = حاسوب فرع (قاعدة خاصة به).</summary>
    public static string KindOf(string? platform) => platform switch
    {
        null => "Computer",
        "Windows" => "FollowerComputer",
        _ => "Phone",
    };

    /// <summary>
    /// كاونترات الفروع الرئيسية (حاسوب بقاعدة فرع) التي لا رقم لها في سجل النقاط: تظهر من محطات المركز
    /// بفواتيرها، للعرض فقط (رقم المحطة لكل فرع وقد يتكرر مع رقم نقطة في السجل).
    /// </summary>
    /// <summary>نقطة في السجل محطتها برقمها نفسه (حاسوب فرع بقاعدة خاصة)، لا 100000 + رقمها (موبايل أو تابع).</summary>
    public static bool OwnsMainStation(DeviceAdminRow row) => row.Kind == "Computer";

    /// <summary>فواتير محطة الفرع (الفرع + رقم المحطة) تخص الحواسيب فقط؛ الموبايل والتابع يُحسب عمله بمعرّف جهازه.</summary>
    public static bool StationActivity(DeviceAdminRow row) => row.Kind == "Computer";

    private static async Task<IReadOnlyList<DeviceAdminRow>> MainStationsAsync(
        SqlConnection central,
        IReadOnlyList<DeviceAdminRow> registered,
        CurrentPoint current,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(central, "dbo.POSStations", cancellationToken)) return [];
        // الموبايل والجهاز التابع محطتهما 100000 + الرقم، فلا يحجبان كاونتراً رئيسياً بالرقم نفسه في فرعهما
        // (المخزن: «موبايل الدكتور» نقطة 1 وحاسوب المخزن الرئيسي محطة 1 — كان الحاسوب يختفي من القائمة، 17 ديسمبر 2026).
        var known = registered.Where(OwnsMainStation).Select(row => (row.BranchId, row.PosNumber)).ToHashSet();
        var registeredDevices = registered.Where(row => row.DeviceId is not null).Select(row => row.DeviceId!.Value).ToHashSet();
        var rows = new List<DeviceAdminRow>();
        // جهاز الكاونتر على المركز (لجلسات الجرد التي تمت عليه).
        var device = await TableExistsAsync(central, "dbo.Devices", cancellationToken)
            ? "(SELECT TOP (1) d.DeviceID FROM dbo.Devices AS d WHERE d.StationID = station.StationID ORDER BY d.IsActive DESC)"
            : "CAST(NULL AS uniqueidentifier)";
        await using var command = new SqlCommand(
            string.Format(System.Globalization.CultureInfo.InvariantCulture,
            """
            SELECT station.StationNumber, station.StationName, station.BranchID, branch.BranchName,
                   {0}
            FROM dbo.POSStations AS station
            JOIN dbo.Branches AS branch ON branch.BranchID = station.BranchID
            WHERE station.IsActive = 1 AND branch.IsActive = 1 AND station.StationNumber > 0 AND station.StationNumber < @followerBase;
            """,
            device),
            central);
        command.Parameters.Add("@followerBase", SqlDbType.Int).Value = CentralFollowerRoute.StationNumberBase;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var number = reader.GetInt32(0);
            var branchId = reader.GetGuid(2);
            Guid? stationDevice = reader.IsDBNull(4) ? null : reader.GetGuid(4);
            if (!known.Add((branchId, number))) continue;
            if (stationDevice is Guid bound && registeredDevices.Contains(bound)) continue;
            rows.Add(new DeviceAdminRow(
                number,
                reader.GetString(1),
                branchId,
                reader.GetString(3),
                "Computer",
                null,
                false,
                current.Matches(number, branchId, stationDevice),
                null,
                null,
                null,
                Managed: false,
                DeviceId: stationDevice));
        }

        return rows;
    }

    /// <summary>
    /// عمل آخر 30 يوماً من المركز:
    /// - لكل جهاز تابع/موبايل (بمعرّفه): جلسات الجرد (InventorySessions) وفواتيره على محطته 100000 + رقم النقطة.
    /// - لكل كاونتر فرع (الفرع + رقم المحطة): الفواتير التي وصلت المركز من حاسوب الفرع.
    /// كل سطر = موظف، عدد عملياته، وآخر وقت عمل.
    /// </summary>
    private static async Task<(Dictionary<Guid, List<DeviceAdminWorker>> ByDevice, Dictionary<(Guid Branch, int Number), List<DeviceAdminWorker>> ByStation)> ActivityAsync(
        SqlConnection central,
        CancellationToken cancellationToken)
    {
        var byDevice = new Dictionary<Guid, List<DeviceAdminWorker>>();
        var byStation = new Dictionary<(Guid, int), List<DeviceAdminWorker>>();
        var hasSales = await TableExistsAsync(central, "dbo.Sales", cancellationToken) && await TableExistsAsync(central, "dbo.POSStations", cancellationToken);
        var hasSessions = await ColumnExistsAsync(central, "dbo.InventorySessions", "UserName", cancellationToken);
        if (!hasSales && !hasSessions) return (byDevice, byStation);

        var deviceParts = new List<string>();
        if (hasSales)
        {
            deviceParts.Add(
                """
                SELECT sale.DeviceID, sale.CashierUserID AS UserID, CAST(NULL AS nvarchar(200)) AS UserName, COALESCE(sale.CompletedAt, sale.CreatedAt) AS At
                FROM dbo.Sales AS sale
                JOIN dbo.POSStations AS station ON station.StationID = sale.POSStationID
                WHERE sale.Status = N'Completed' AND sale.CreatedAt >= @since AND station.StationNumber >= @followerBase
                """);
        }

        if (hasSessions)
        {
            deviceParts.Add(
                """
                SELECT inv.DeviceID, inv.UserID, inv.UserName, COALESCE(inv.LastSavedAt, inv.StartedAt) AS At
                FROM dbo.InventorySessions AS inv
                WHERE COALESCE(inv.LastSavedAt, inv.StartedAt) >= @since
                """);
        }

        var sql = $"""
            SELECT w.DeviceID, w.Name, COUNT(*), MAX(w.At)
            FROM (
                SELECT activity.DeviceID, activity.At,
                       COALESCE(NULLIF(LTRIM(RTRIM(person.FullName)), N''), person.DisplayName, person.Username, activity.UserName, N'—') AS Name
                FROM ({string.Join(" UNION ALL ", deviceParts)}) AS activity
                LEFT JOIN dbo.Users AS person ON person.UserID = activity.UserID
                WHERE activity.DeviceID IS NOT NULL
            ) AS w
            GROUP BY w.DeviceID, w.Name;
            """;
        if (hasSales)
        {
            sql += """

                SELECT station.BranchID, station.StationNumber,
                       COALESCE(NULLIF(LTRIM(RTRIM(person.FullName)), N''), person.DisplayName, person.Username, N'—'),
                       COUNT(*), MAX(COALESCE(sale.CompletedAt, sale.CreatedAt))
                FROM dbo.Sales AS sale
                JOIN dbo.POSStations AS station ON station.StationID = sale.POSStationID
                LEFT JOIN dbo.Users AS person ON person.UserID = sale.CashierUserID
                WHERE sale.Status = N'Completed' AND sale.CreatedAt >= @since AND station.StationNumber < @followerBase
                GROUP BY station.BranchID, station.StationNumber, person.UserID, person.FullName, person.DisplayName, person.Username;
                """;
        }

        await using var command = new SqlCommand(sql, central) { CommandTimeout = 20 };
        command.Parameters.Add("@followerBase", SqlDbType.Int).Value = CentralFollowerRoute.StationNumberBase;
        command.Parameters.Add("@since", SqlDbType.DateTime2).Value = DateTime.UtcNow.AddDays(-ActivityDays);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = reader.GetGuid(0);
                if (!byDevice.TryGetValue(key, out var list)) byDevice[key] = list = [];
                list.Add(new DeviceAdminWorker(reader.GetString(1), Utc(reader.GetDateTime(3)), reader.GetInt32(2)));
            }

            if (hasSales && await reader.NextResultAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var key = (reader.GetGuid(0), reader.GetInt32(1));
                    if (!byStation.TryGetValue(key, out var list)) byStation[key] = list = [];
                    list.Add(new DeviceAdminWorker(reader.GetString(2), Utc(reader.GetDateTime(4)), reader.GetInt32(3)));
                }
            }
        }
        catch (SqlException)
        {
            // النشاط إضافة للقائمة: إن تعذّر (مهلة) تظهر الأجهزة بلا أسماء الموظفين.
        }

        return (byDevice, byStation);
    }

    /// <summary>يجمع عمل الموظف نفسه من المصدرين (جرد الجهاز وفواتير محطته).</summary>
    public static IReadOnlyList<DeviceAdminWorker>? Merge(IReadOnlyList<DeviceAdminWorker>? first, IReadOnlyList<DeviceAdminWorker>? second)
    {
        if (first is null || first.Count == 0) return second;
        if (second is null || second.Count == 0) return first;
        return first.Concat(second)
            .GroupBy(worker => worker.Name, StringComparer.Ordinal)
            .Select(group => new DeviceAdminWorker(group.Key, group.Max(worker => worker.At), group.Sum(worker => worker.Sales)))
            .ToArray();
    }

    /// <summary>آخر مستخدم = الأحدث بين آخر دخول على الموبايل وآخر فاتورة؛ الأكثر عملاً = الأكثر فواتير.</summary>
    public static DeviceAdminRow WithActivity(DeviceAdminRow row, IReadOnlyList<DeviceAdminWorker>? workers)
    {
        if (workers is null || workers.Count == 0) return row;
        var top = workers.OrderByDescending(worker => worker.Sales).ThenByDescending(worker => worker.At).First();
        var lastSale = workers.OrderByDescending(worker => worker.At).First();
        var last = row.LastUser is { } login && (login.At ?? DateTime.MinValue) >= (lastSale.At ?? DateTime.MinValue)
            ? login
            : lastSale with { Sales = 0 };
        var seen = new[] { row.LastSeenAt, lastSale.At }.Max();
        return row with { LastUser = last, TopUser = top, LastSeenAt = seen, SetupPending = false };
    }

    private sealed record Point(Guid BranchId, Guid? DeviceId);

    /// <summary>RegistryPos: رقم الجهاز في السجل (null لكاونتر رئيسي خارجه)؛ Station/FollowerStation: محطتاه على المركز.</summary>
    private sealed record NameExclusion(int? RegistryPos, int Station, int FollowerStation);

    private static async Task<Point?> ReadPointAsync(SqlConnection central, SqlTransaction? transaction, int posNumber, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT BranchID, DeviceID FROM dbo.CentralPosRegistry WHERE PosNumber = @number AND Status IN (N'Active', N'Stopped');",
            central,
            transaction);
        command.Parameters.Add("@number", SqlDbType.Int).Value = posNumber;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new Point(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        string connectionString;
        if (CentralFollowerRoute.Current is { } route)
        {
            connectionString = route.ConnectionString;
        }
        else
        {
            var settings = await CentralSettingsAsync(cancellationToken)
                ?? throw new DeviceAdminException(NoCentral, StatusCodes.Status409Conflict);
            connectionString = settings.BuildConnectionString(settings.DatabaseName);
        }

        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException)
        {
            await connection.DisposeAsync();
            throw new DeviceAdminException(Unreachable, StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<bool> TableExistsAsync(SqlConnection connection, string name, CancellationToken cancellationToken, SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(@name, N'U') IS NULL THEN 0 ELSE 1 END;", connection, transaction);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 256).Value = name;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<bool> ColumnExistsAsync(SqlConnection connection, string table, string column, CancellationToken cancellationToken, SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN COL_LENGTH(@table, @column) IS NULL THEN 0 ELSE 1 END;", connection, transaction);
        command.Parameters.Add("@table", SqlDbType.NVarChar, 256).Value = table;
        command.Parameters.Add("@column", SqlDbType.NVarChar, 128).Value = column;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>الجهاز الذي يعمل عليه المدير الآن: لا يظهر زر إيقافه.</summary>
public sealed record CurrentPoint(Guid? DeviceId, Guid BranchId, int PosNumber)
{
    /// <summary>بمعرّف الجهاز حين يُعرف الطرفان (رقم كاونتر الفرع قد يساوي رقم موبايل في نفس الفرع)، وإلا بالفرع والرقم.</summary>
    public bool Matches(int posNumber, Guid branchId, Guid? deviceId) =>
        DeviceId is Guid id && deviceId is Guid other
            ? id == other
            : PosNumber > 0 && posNumber == PosNumber && branchId == BranchId;
}
