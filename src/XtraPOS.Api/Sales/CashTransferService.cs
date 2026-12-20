using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Operations;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Sales;

public sealed class CashTransferException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// تحويل المال بين نقاط البيع من شاشة الجرار.
/// - الإرسال محلي: يُحفظ في CashTransfers مع سطر في BranchOperationLog في معاملة واحدة، ويُخصم من الجرار فوراً.
/// - الترحيل للمركز مستقل عن رأس الطابور (CashTransferRelayWorker): لا يؤخر البيع ولا يتأخر بسببه.
/// - الاستقبال: تُسحب التحويلات المعلقة الموجهة للفرع من المركز إلى القاعدة المحلية، ثم القبول/الرفض محلياً ويُرحَّل.
/// </summary>
public sealed class CashTransferService(SqlConnectionFactory connections, SyncEndpointStore endpoints, CashSessionService sessions)
{
    private static readonly TimeSpan CentralTimeout = TimeSpan.FromSeconds(5);

    private const string TransferColumns =
        "TransferID, ReferenceNumber, BusinessID, Kind, ReturnOfTransferID, Amount, Note, FromBranchID, FromBranchName, FromStationID, " +
        "FromStationNumber, FromStationName, FromDeviceID, FromCashSessionID, SentByUserID, SentByName, SentAt, ToBranchID, ToBranchName, " +
        "ToStationID, ToStationNumber, ToStationName, Status, ReceivedByUserID, ReceivedByName, ReceivedDeviceID, ReceiverCashSessionID, " +
        "ReceivedAt, RejectReason, UpdatedAt";

    /// <summary>ملاحظة التحويل الأصلي للمرتجع (لزر «إعادة إرسال»)؛ العمود 31 بعد RelayedAt.</summary>
    private const string OriginalNoteColumn =
        "(SELECT original.Note FROM dbo.CashTransfers AS original WHERE original.TransferID = dbo.CashTransfers.ReturnOfTransferID) AS OriginalNote";

    private const string EventColumns =
        "EventID, TransferID, EventType, Amount, BranchID, StationID, DeviceID, UserID, UserName, Note, OccurredAt";

    // ---------------------------------------------------------------- screen

    /// <summary>ملخص لشاشة الجرار: عدد الوارد المعلق لهذه النقطة. يسحب من المركز أولاً إن أمكن ولا يفشل بغيابه.</summary>
    public async Task<object> SummaryAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        if (!await LocalReadyAsync(local, cancellationToken))
        {
            return new { enabled = false, incoming = 0 };
        }

        await using (var central = await OpenCentralAsync(cancellationToken))
        {
            if (central is not null)
            {
                await PublishPointAsync(local, central, actor.BranchId, actor.StationId, actor.DeviceId, actor.UserId, cancellationToken);
                // يحدّث النسخة المحلية من نقاط الاستلام عند كل فتح للجرار والإنترنت متصل.
                await PointsAsync(central, local, cancellationToken);
            }

            await TryPullAsync(local, central, actor.BranchId, cancellationToken);
        }

        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM dbo.CashTransfers WHERE (ToStationID = @station OR (ToBranchID = @branch AND ToStationNumber = @number)) AND Status = N'Pending';",
            local);
        command.Parameters.AddWithValue("@station", actor.StationId);
        command.Parameters.AddWithValue("@branch", actor.BranchId);
        command.Parameters.AddWithValue("@number", await StationNumberAsync(local, actor.StationId, cancellationToken));
        var incoming = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        return new { enabled = true, incoming };
    }

    /// <summary>
    /// إشارة «مبلغ وارد» في الهيدر (طلب المالك 17 ديسمبر 2026): عدد ومجموع التحويلات المعلقة لهذه النقطة.
    /// استعلام واحد على القاعدة المحلية بلا اتصال بالمركز، لأنها تُطلب دورياً؛ السحب من المركز يقوم به CashTransferRelayWorker كل 15 ثانية.
    /// </summary>
    public async Task<object> IncomingCountAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await using var command = new SqlCommand(
            "IF OBJECT_ID(N'dbo.CashTransfers', N'U') IS NULL SELECT 0, CAST(0 AS decimal(18,2)), CAST(NULL AS datetime2); " +
            "ELSE SELECT COUNT(*), ISNULL(SUM(t.Amount), 0), MAX(t.SentAt) FROM dbo.CashTransfers t " +
            "WHERE t.Status = N'Pending' AND (t.ToStationID = @station OR (t.ToBranchID = @branch AND t.ToStationNumber = " +
            "(SELECT s.StationNumber FROM dbo.POSStations s WHERE s.StationID = @station)));",
            local);
        command.Parameters.AddWithValue("@station", actor.StationId);
        command.Parameters.AddWithValue("@branch", actor.BranchId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var incoming = 0;
        var total = 0m;
        string? latest = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            incoming = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            total = Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture);
            // أحدث مبلغ معلق: الإشارة تختفي بالنقر وتعود فقط إذا ورد مبلغ أحدث (طلب المالك 17 ديسمبر 2026).
            if (!reader.IsDBNull(2))
            {
                latest = Convert.ToDateTime(reader.GetValue(2), CultureInfo.InvariantCulture).ToString("O", CultureInfo.InvariantCulture);
            }
        }

        return new { incoming, total, latest };
    }

    public async Task<IReadOnlyList<object>> DestinationsAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await using var local = await OpenLocalAsync(cancellationToken);
        var myNumber = await StationNumberAsync(local, actor.StationId, cancellationToken);
        var points = await PointsAsync(central, local, cancellationToken);
        return points
            .Where(point => point.StationId != actor.StationId && !(point.BranchId == actor.BranchId && point.StationNumber == myNumber))
            .Where(point => CashTransferRules.SwitchOn(point.CanReceive))
            .OrderBy(point => point.BranchId == actor.BranchId ? 0 : 1)
            .ThenBy(point => point.BranchName, StringComparer.CurrentCulture)
            .ThenBy(point => point.StationNumber)
            .Select(point => (object)new
            {
                stationId = point.StationId,
                stationNumber = point.StationNumber,
                stationName = point.StationName,
                branchId = point.BranchId,
                branchName = point.BranchName,
                sameBranch = point.BranchId == actor.BranchId,
            })
            .ToList();
    }

    // ---------------------------------------------------------------- «نقاط إرسال واستقبال المال» (الإعدادات)

    public const string PointsCentralRequired = "إعداد نقاط المال يحتاج الاتصال بالمركز، والمركز غير متاح الآن.";
    public const string PointsMigrationMissing = "قاعدة المركز لم تُحدَّث بعد لنقاط المال (الترحيل 081).";

    /// <summary>كل النقاط (كل الفروع) مع مفتاحي الإرسال والاستقبال، من المركز فقط.</summary>
    public async Task<object> PointSwitchesAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        if (central is null) return new { points = Array.Empty<object>(), notice = PointsCentralRequired };
        if (!await SwitchTableExistsAsync(central, cancellationToken)) return new { points = Array.Empty<object>(), notice = PointsMigrationMissing };
        await using var local = await OpenLocalAsync(cancellationToken);
        var myNumber = await StationNumberAsync(local, actor.StationId, cancellationToken);
        var points = await PointsAsync(central, local, cancellationToken);
        var rows = points
            .OrderBy(point => point.BranchId == actor.BranchId ? 0 : 1)
            .ThenBy(point => point.BranchName, StringComparer.CurrentCulture)
            .ThenBy(point => point.StationNumber)
            .Select(point => (object)new
            {
                branchId = point.BranchId,
                branchName = point.BranchName,
                stationNumber = point.StationNumber,
                stationName = point.StationName,
                sharedWith = point.SharedWith,
                canSend = point.CanSend == true,
                canReceive = point.CanReceive == true,
                current = point.BranchId == actor.BranchId && point.StationNumber == myNumber,
            })
            .ToList();
        return new { points = rows, notice = (string?)null };
    }

    public async Task<object> SavePointSwitchAsync(
        PosDeviceContext actor,
        Guid branchId,
        int stationNumber,
        bool canSend,
        bool canReceive,
        CancellationToken cancellationToken)
    {
        if (branchId == Guid.Empty || stationNumber <= 0)
        {
            throw new CashTransferException("اختر النقطة.", StatusCodes.Status400BadRequest);
        }

        await using var central = await OpenCentralAsync(cancellationToken)
            ?? throw new CashTransferException(PointsCentralRequired, StatusCodes.Status503ServiceUnavailable);
        if (!await SwitchTableExistsAsync(central, cancellationToken))
        {
            throw new CashTransferException(PointsMigrationMissing, StatusCodes.Status503ServiceUnavailable);
        }

        await using var command = new SqlCommand(
            """
            UPDATE dbo.CashTransferPoints
            SET CanSend = @send, CanReceive = @receive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHERE BranchID = @branch AND PosNumber = @number;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.CashTransferPoints (BranchID, PosNumber, CanSend, CanReceive, UpdatedBy)
                VALUES (@branch, @number, @send, @receive, @by);
            """,
            central);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@number", SqlDbType.Int).Value = stationNumber;
        command.Parameters.Add("@send", SqlDbType.Bit).Value = canSend;
        command.Parameters.Add("@receive", SqlDbType.Bit).Value = canReceive;
        command.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = Name(actor.DisplayName);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new { saved = true, canSend, canReceive };
    }

    private static async Task<bool> SwitchTableExistsAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.CashTransferPoints', N'U') IS NULL THEN 0 ELSE 1 END;", central);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>
    /// كل نقاط البيع النشطة: نقاط POSStations في المركز، ونقاط سجل المركز (CentralPosRegistry) التي لم تُرحّل منها
    /// أي عملية بعد (فرع جديد لا تظهر نقطته في POSStations المركز إلا مع أول بيعة/جرد). بلا مركز: نقاط قاعدة الفرع.
    /// النقطة تُعرف بالفرع + رقم النقطة؛ لنقطة السجل وحدها معرّف ثابت مشتق منهما.
    /// </summary>
    private static async Task<IReadOnlyList<StationInfo>> PointsAsync(SqlConnection? central, SqlConnection local, CancellationToken cancellationToken)
    {
        List<StationInfo> points = [];
        var source = central ?? local;
        try
        {
            points.AddRange(await ReadStationsAsync(source, cancellationToken));
            if (central is not null)
            {
                await using var registry = new SqlCommand(
                    """
                    IF OBJECT_ID(N'dbo.CentralPosRegistry', N'U') IS NOT NULL
                        SELECT registry.PosNumber, registry.PosName, registry.BranchID, COALESCE(branch.BranchName, registry.PosName)
                        FROM dbo.CentralPosRegistry AS registry
                        LEFT JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
                        WHERE registry.Status = N'Active' AND (branch.BranchID IS NULL OR branch.IsActive = 1);
                    """,
                    central);
                await using var reader = await registry.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var number = reader.GetInt32(0);
                    var branchId = reader.GetGuid(2);
                    var same = points.FindIndex(point => point.BranchId == branchId && point.StationNumber == number);
                    if (same >= 0)
                    {
                        // جهاز آخر يحمل رقم النقطة نفسه (موبايل المالك 1 مع جرار المخزن 1): نقطة واحدة للتحويل، ويظهر الاسمان.
                        var other = reader.GetString(1);
                        if (!string.Equals(other, points[same].StationName, StringComparison.Ordinal))
                        {
                            points[same] = points[same] with { SharedWith = other };
                        }

                        continue;
                    }

                    points.Add(new StationInfo(CashTransferRules.PointId(branchId, number), number, reader.GetString(1), branchId, reader.GetString(3)));
                }
            }
        }
        catch (SqlException) when (central is not null)
        {
            points.Clear();
            central = null;
        }

        if (central is not null)
        {
            try
            {
                points = await WithSwitchesAsync(central, points, cancellationToken);
            }
            catch (SqlException)
            {
                // المفاتيح تُقرأ في المرة القادمة؛ لا تُوقف التحويل.
            }

            // نسخة محلية من قائمة النقاط: تبقى الوجهات ظاهرة حين ينقطع الإنترنت (قرار المالك 13 ديسمبر 2026).
            PointsCache.Save(local.Database, points);
            return points;
        }

        // بلا مركز: آخر قائمة وصلت من المركز + نقاط قاعدة الفرع نفسها.
        var cached = PointsCache.Load(local.Database);
        foreach (var station in await ReadStationsAsync(local, cancellationToken))
        {
            if (!cached.Any(point => point.StationId == station.StationId
                || (point.BranchId == station.BranchId && point.StationNumber == station.StationNumber)))
            {
                cached.Add(station);
            }
        }

        return cached;
    }

    /// <summary>
    /// «نقاط تحويل المال» (المالك 17 ديسمبر 2026): مفتاحا الإرسال والاستقبال لكل نقطة من dbo.CashTransferPoints.
    /// نقطة بلا سطر = غير فعّالة للاثنين (كل نقطة جديدة). بلا جدول (المركز قبل الترحيل 081) تبقى null فيُسمح كما كان.
    /// </summary>
    private static async Task<List<StationInfo>> WithSwitchesAsync(SqlConnection central, List<StationInfo> points, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.CashTransferPoints', N'U') IS NULL SELECT CAST(0 AS bit);
            ELSE BEGIN
                SELECT CAST(1 AS bit);
                SELECT BranchID, PosNumber, CanSend, CanReceive FROM dbo.CashTransferPoints;
            END
            """,
            central);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || !reader.GetBoolean(0))
        {
            return points;
        }

        var switches = new Dictionary<(Guid, int), (bool Send, bool Receive)>();
        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                switches[(reader.GetGuid(0), reader.GetInt32(1))] = (reader.GetBoolean(2), reader.GetBoolean(3));
            }
        }

        return points
            .Select(point => switches.TryGetValue((point.BranchId, point.StationNumber), out var value)
                ? point with { CanSend = value.Send, CanReceive = value.Receive }
                : point with { CanSend = false, CanReceive = false })
            .ToList();
    }

    /// <summary>ملف JSON في ProgramData\XtraPOS لكل قاعدة فرع. أي خطأ في القراءة أو الكتابة لا يوقف التحويل.</summary>
    private static class PointsCache
    {
        private static string PathFor(string database)
        {
            var safe = new string((database ?? "branch").Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
            return System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "XtraPOS",
                $"cash-transfer-points-{(safe.Length == 0 ? "branch" : safe)}.json");
        }

        public static void Save(string database, IReadOnlyList<StationInfo> points)
        {
            try
            {
                var path = PathFor(database);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(points));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception)
            {
                // النسخة المحلية اختيارية.
            }
        }

        public static List<StationInfo> Load(string database)
        {
            try
            {
                var path = PathFor(database);
                if (!File.Exists(path)) return [];
                return JsonSerializer.Deserialize<List<StationInfo>>(File.ReadAllText(path)) ?? [];
            }
            catch (Exception)
            {
                return [];
            }
        }
    }

    private static async Task<List<StationInfo>> ReadStationsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT station.StationID, station.StationNumber, station.StationName, branch.BranchID, branch.BranchName
            FROM dbo.POSStations AS station
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = station.BranchID
            WHERE station.IsActive = 1 AND branch.IsActive = 1 AND station.StationNumber < @followerBase;
            """,
            connection);
        // محطات الأجهزة التابعة على المركز (100000+رقم النقطة) تظهر من سجل النقاط برقمها الحقيقي، فلا تتكرر.
        command.Parameters.AddWithValue("@followerBase", XtraPOS.Api.CentralHost.CentralFollowerRoute.StationNumberBase);
        var rows = new List<StationInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new StationInfo(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetGuid(3), reader.GetString(4)));
        }

        return rows;
    }

    private static async Task<int> StationNumberAsync(SqlConnection local, Guid stationId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT StationNumber FROM dbo.POSStations WHERE StationID = @station;", local);
        command.Parameters.AddWithValue("@station", stationId);
        return await command.ExecuteScalarAsync(cancellationToken) is int number ? PointNumber(number) : 0;
    }

    public async Task<object> ListAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireLocalReadyAsync(local, cancellationToken);
        await using var central = await OpenCentralAsync(cancellationToken);
        await TryPullAsync(local, central, actor.BranchId, cancellationToken);
        var number = await StationNumberAsync(local, actor.StationId, cancellationToken);
        var incoming = await ReadRowsAsync(
            local,
            "WHERE (ToStationID = @station OR (ToBranchID = @branch AND ToStationNumber = @number)) AND Status = N'Pending' ORDER BY SentAt",
            actor,
            number,
            cancellationToken);
        var recent = await ReadRowsAsync(
            local,
            "WHERE FromStationID = @station OR (ToStationID = @station OR (ToBranchID = @branch AND ToStationNumber = @number)) ORDER BY SentAt DESC OFFSET 0 ROWS FETCH NEXT 30 ROWS ONLY",
            actor,
            number,
            cancellationToken);
        return new { incoming, recent };
    }

    public async Task<object> SendAsync(
        PosDeviceContext actor,
        Guid requestId,
        Guid toStationId,
        decimal? amount,
        decimal? confirmAmount,
        string? note,
        CancellationToken cancellationToken,
        decimal? receiptsAmount = null,
        decimal? confirmReceiptsAmount = null)
    {
        if (requestId == Guid.Empty)
        {
            throw new CashTransferException("أعد فتح نافذة التحويل وحاول مرة أخرى.", StatusCodes.Status400BadRequest);
        }

        // «نقد ووصولات»: amount = النقد، receiptsAmount = الوصولات (اختيارية). المحفوظ Amount = المجموع.
        var split = receiptsAmount is not null || confirmReceiptsAmount is not null;
        var problem = split
            ? CashReceipts.CheckSplit(amount, confirmAmount, receiptsAmount, confirmReceiptsAmount, CashTransferRules.MaxAmount)
            : CashTransferRules.CheckAmount(amount, confirmAmount);
        if (problem is not null)
        {
            throw new CashTransferException(problem, StatusCodes.Status400BadRequest);
        }

        var receipts = split ? receiptsAmount ?? 0m : 0m;
        var total = (amount ?? 0m) + receipts;

        if (toStationId == Guid.Empty)
        {
            throw new CashTransferException("اختر وجهة التحويل.", StatusCodes.Status400BadRequest);
        }

        if (toStationId == actor.StationId)
        {
            throw new CashTransferException("لا يمكن التحويل إلى نفس النقطة.", StatusCodes.Status400BadRequest);
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireLocalReadyAsync(local, cancellationToken);
        await using var central = await OpenCentralAsync(cancellationToken);

        // مفتاح منع التكرار: نفس الطلب (نقرتان، إعادة إرسال بعد انقطاع) يعيد نفس التحويل ولا يخصم مرتين.
        var existing = await ReadRowAsync(local, requestId, cancellationToken);
        if (existing is not null)
        {
            if (existing.FromDeviceId != actor.DeviceId || existing.Amount != total || existing.ReceiptsAmount != receipts || existing.ToStationId != toStationId)
            {
                throw new CashTransferException("رقم الطلب مستخدم لتحويل آخر. أعد فتح نافذة التحويل.", StatusCodes.Status409Conflict);
            }

            return new { transfer = existing.ToView(actor.StationId), duplicate = true, message = "التحويل محفوظ مسبقاً." };
        }

        var points = await PointsAsync(central, local, cancellationToken);
        var destination = points.FirstOrDefault(point => point.StationId == toStationId)
            ?? throw new CashTransferException("وجهة التحويل غير موجودة أو موقوفة.", StatusCodes.Status400BadRequest);
        var origin = await ReadStationAsync(local, actor.StationId, cancellationToken)
            ?? throw new CashTransferException("بيانات هذه النقطة غير مكتملة.", StatusCodes.Status409Conflict);
        if (destination.BranchId == origin.BranchId && destination.StationNumber == origin.StationNumber)
        {
            throw new CashTransferException("لا يمكن التحويل إلى نفس النقطة.", StatusCodes.Status400BadRequest);
        }

        // «نقاط تحويل المال»: المرسل مفعّل للإرسال والوجهة مفعّلة للاستقبال. نقطة غير معروفة في القائمة تأخذ حكم الجديدة
        // (غير فعّالة) إذا عُرفت المفاتيح، وإلا يُسمح كما كان (المركز قبل الترحيل 081).
        var switchesKnown = points.Any(point => point.CanSend is not null);
        var self = points.FirstOrDefault(point => point.BranchId == origin.BranchId && point.StationNumber == origin.StationNumber);
        if (!CashTransferRules.SwitchOn(self?.CanSend ?? (switchesKnown ? false : null)))
        {
            throw new CashTransferException(CashTransferRules.SendOff, StatusCodes.Status403Forbidden);
        }

        if (!CashTransferRules.SwitchOn(destination.CanReceive))
        {
            throw new CashTransferException(CashTransferRules.ReceiveOff, StatusCodes.Status400BadRequest);
        }

        var session = await sessions.EnsureOpenAsync(actor, cancellationToken);
        var cleanNote = CashTransferRules.CleanNote(note);
        var reference = await ReferenceAsync(local, null, actor.BranchId, origin.StationNumber, cancellationToken);

        await using (var transaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken))
        {
            await InsertTransferAsync(local, transaction, new NewTransfer(
                requestId,
                reference,
                actor.BusinessId,
                CashTransferRules.KindTransfer,
                null,
                total,
                cleanNote,
                origin,
                actor.DeviceId,
                session.CashSessionId,
                actor.UserId,
                actor.DisplayName,
                destination,
                receipts), cancellationToken);
            await InsertEventAsync(local, transaction, requestId, "Sent", total, actor, cleanNote, cancellationToken);
            await BranchOperationLog.EnqueueAsync(local, transaction, new BranchOperationDraft(
                requestId,
                CashTransferRules.SendOperation,
                Payload(requestId, reference, total),
                $"تحويل مال إلى {destination.BranchName} — نقطة {destination.StationNumber}",
                "CashTransfers",
                requestId,
                actor.BranchId,
                actor.UserId,
                actor.StationId,
                DestinationName: "المركز"), cancellationToken);
            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            catch (SqlException exception) when (exception.Number is 2601 or 2627)
            {
                throw new CashTransferException("التحويل محفوظ مسبقاً.", StatusCodes.Status409Conflict);
            }
        }

        await TryRelayAsync(local, central, cancellationToken);
        await MarkFollowerRelayedAsync(local, requestId, cancellationToken);
        var saved = await ReadRowAsync(local, requestId, cancellationToken);
        return new { transfer = saved!.ToView(actor.StationId), duplicate = false, message = "تم التحويل وخُصم المبلغ من الجرار." };
    }

    public async Task<object> AcceptAsync(PosDeviceContext actor, Guid transferId, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireLocalReadyAsync(local, cancellationToken);
        await using var central = await OpenCentralAsync(cancellationToken);
        await TryPullAsync(local, central, actor.BranchId, cancellationToken);
        var row = await RequireIncomingAsync(local, actor, transferId, cancellationToken);
        if (row.Status == CashTransferRules.Accepted)
        {
            return new { transfer = row.ToView(actor.StationId), message = "التحويل مستلم مسبقاً." };
        }

        if (row.Status != CashTransferRules.Pending)
        {
            throw new CashTransferException("التحويل مرفوض ولا يُستلم.", StatusCodes.Status409Conflict);
        }

        var session = await sessions.EnsureOpenAsync(actor, cancellationToken);
        await using (var transaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken))
        {
            await using var update = new SqlCommand(
                """
                UPDATE dbo.CashTransfers
                SET Status = N'Accepted', ReceivedByUserID = @user, ReceivedByName = @name, ReceivedDeviceID = @device,
                    ReceiverCashSessionID = @session, ReceivedAt = SYSUTCDATETIME(), RelayedAt = NULL, UpdatedAt = SYSUTCDATETIME()
                WHERE TransferID = @id AND Status = N'Pending';
                """,
                local,
                transaction);
            update.Parameters.AddWithValue("@user", actor.UserId);
            update.Parameters.AddWithValue("@name", Name(actor.DisplayName));
            update.Parameters.AddWithValue("@device", actor.DeviceId);
            update.Parameters.AddWithValue("@session", session.CashSessionId);
            update.Parameters.AddWithValue("@id", transferId);
            update.Parameters.AddWithValue("@station", actor.StationId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new CashTransferException("تغيرت حالة التحويل. حدّث القائمة.", StatusCodes.Status409Conflict);
            }

            await InsertEventAsync(local, transaction, transferId, "Accepted", row.Amount, actor, null, cancellationToken);
            await BranchOperationLog.EnqueueAsync(local, transaction, new BranchOperationDraft(
                Guid.NewGuid(),
                CashTransferRules.AcceptOperation,
                Payload(transferId, row.ReferenceNumber, row.Amount),
                $"استلام تحويل مال من {row.FromBranchName} — نقطة {row.FromStationNumber}",
                "CashTransfers",
                transferId,
                actor.BranchId,
                actor.UserId,
                actor.StationId,
                DestinationName: "المركز"), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await TryRelayAsync(local, central, cancellationToken);
        await MarkFollowerRelayedAsync(local, transferId, cancellationToken);
        var saved = await ReadRowAsync(local, transferId, cancellationToken);
        return new { transfer = saved!.ToView(actor.StationId), message = "تم الاستلام وأُضيف المبلغ إلى الجرار." };
    }

    public async Task<object> RejectAsync(PosDeviceContext actor, Guid transferId, string? reason, CancellationToken cancellationToken)
    {
        var cleanReason = CashTransferRules.CleanReason(reason)
            ?? throw new CashTransferException("اكتب سبب الرفض.", StatusCodes.Status400BadRequest);
        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireLocalReadyAsync(local, cancellationToken);
        await using var central = await OpenCentralAsync(cancellationToken);
        await TryPullAsync(local, central, actor.BranchId, cancellationToken);
        var row = await RequireIncomingAsync(local, actor, transferId, cancellationToken);
        if (row.Status == CashTransferRules.Rejected)
        {
            return new { transfer = row.ToView(actor.StationId), message = "التحويل مرفوض مسبقاً." };
        }

        if (row.Status != CashTransferRules.Pending)
        {
            throw new CashTransferException("التحويل مستلم ولا يُرفض.", StatusCodes.Status409Conflict);
        }

        if (!CashTransferRules.CanReject(row.Kind))
        {
            throw new CashTransferException("هذا مبلغ مُرجَع من تحويل مرفوض. استلمه ليعود إلى الجرار.", StatusCodes.Status409Conflict);
        }

        var here = await ReadStationAsync(local, actor.StationId, cancellationToken)
            ?? throw new CashTransferException("بيانات هذه النقطة غير مكتملة.", StatusCodes.Status409Conflict);
        var returnId = Guid.NewGuid();
        var reference = await ReferenceAsync(local, null, actor.BranchId, here.StationNumber, cancellationToken);
        await using (var transaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken))
        {
            await using var update = new SqlCommand(
                """
                UPDATE dbo.CashTransfers
                SET Status = N'Rejected', ReceivedByUserID = @user, ReceivedByName = @name, ReceivedDeviceID = @device,
                    ReceivedAt = SYSUTCDATETIME(), RejectReason = @reason, RelayedAt = NULL, UpdatedAt = SYSUTCDATETIME()
                WHERE TransferID = @id AND Status = N'Pending' AND Kind = N'Transfer';
                """,
                local,
                transaction);
            update.Parameters.AddWithValue("@user", actor.UserId);
            update.Parameters.AddWithValue("@name", Name(actor.DisplayName));
            update.Parameters.AddWithValue("@device", actor.DeviceId);
            update.Parameters.AddWithValue("@reason", cleanReason);
            update.Parameters.AddWithValue("@id", transferId);
            update.Parameters.AddWithValue("@station", actor.StationId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new CashTransferException("تغيرت حالة التحويل. حدّث القائمة.", StatusCodes.Status409Conflict);
            }

            // التحويل المعاكس: لا يخرج من جرار الرافض (لم يستلم شيئاً)، ويعود للمرسل حين يستلمه.
            await InsertTransferAsync(local, transaction, new NewTransfer(
                returnId,
                reference,
                row.BusinessId,
                CashTransferRules.KindReturn,
                transferId,
                row.Amount,
                CashTransferRules.ReturnNote(cleanReason),
                here,
                actor.DeviceId,
                null,
                actor.UserId,
                actor.DisplayName,
                new StationInfo(row.FromStationId, row.FromStationNumber, row.FromStationName, row.FromBranchId, row.FromBranchName),
                row.ReceiptsAmount), cancellationToken);
            await InsertEventAsync(local, transaction, transferId, "Rejected", row.Amount, actor, cleanReason, cancellationToken);
            await InsertEventAsync(local, transaction, returnId, "ReturnSent", row.Amount, actor, cleanReason, cancellationToken);
            await BranchOperationLog.EnqueueAsync(local, transaction, new BranchOperationDraft(
                Guid.NewGuid(),
                CashTransferRules.RejectOperation,
                Payload(transferId, row.ReferenceNumber, row.Amount),
                $"رفض تحويل مال من {row.FromBranchName} — نقطة {row.FromStationNumber} وإرجاعه",
                "CashTransfers",
                transferId,
                actor.BranchId,
                actor.UserId,
                actor.StationId,
                DestinationName: "المركز"), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await TryRelayAsync(local, central, cancellationToken);
        await MarkFollowerRelayedAsync(local, transferId, cancellationToken);
        await MarkFollowerRelayedAsync(local, returnId, cancellationToken);
        var saved = await ReadRowAsync(local, transferId, cancellationToken);
        return new { transfer = saved!.ToView(actor.StationId), returnId, message = "تم الرفض وأُعيد المبلغ إلى المرسل." };
    }

    /// <summary>
    /// «رفض الحركة» من «حركات الجرار» (للمدير): يرفض تحويلاً معلّقاً نيابةً عن النقطة المستلمة، ويُنشئ تحويلاً معاكساً
    /// بانتظار استلام النقطة المرسلة («استقبال»)، فيعود المبلغ إلى جرارها حين تستلمه. يُكتب على المركز (مُرحَّلاً)؛
    /// النقطة المرسلة تسحب المعاكس، والمستلمة تعرف بالرفض في السحب التالي. بلا مركز (فرع مستقل): على قاعدة هذا الجهاز.
    /// </summary>
    public async Task<object> ManagerRejectAsync(PosDeviceContext actor, Guid transferId, string? reason, CancellationToken cancellationToken)
    {
        var cleanReason = CashTransferRules.CleanReason(reason)
            ?? throw new CashTransferException("اكتب سبب الرفض.", StatusCodes.Status400BadRequest);
        var hasCentral = XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null
            || CentralOpenerForTests is not null
            || await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken) is not null;
        await using var target = hasCentral
            ? await OpenCentralAsync(cancellationToken)
                ?? throw new CashTransferException("تعذر الوصول إلى الإدارة المركزية. أعد المحاولة بعد قليل.", StatusCodes.Status503ServiceUnavailable)
            : await OpenLocalAsync(cancellationToken);
        await RequireLocalReadyAsync(target, cancellationToken);
        var row = await ReadRowAsync(target, transferId, cancellationToken)
            ?? throw new CashTransferException("التحويل غير موجود. حدّث القائمة.", StatusCodes.Status404NotFound);
        if (!CashTransferRules.CanReject(row.Kind))
        {
            throw new CashTransferException("هذا مبلغ مُرجَع من تحويل مرفوض، ولا يُرفض.", StatusCodes.Status409Conflict);
        }

        if (row.Status == CashTransferRules.Rejected)
        {
            throw new CashTransferException("التحويل مرفوض مسبقاً.", StatusCodes.Status409Conflict);
        }

        if (row.Status != CashTransferRules.Pending)
        {
            throw new CashTransferException("التحويل مستلَم ولا يُرفض. تستطيع النقطة المستلمة تحويله بتحويل جديد.", StatusCodes.Status409Conflict);
        }

        var text = "رفض المدير: " + cleanReason;
        var note = text.Length > CashTransferRules.MaxNote ? text[..CashTransferRules.MaxNote] : text;
        var receiver = new StationInfo(row.ToStationId, row.ToStationNumber, row.ToStationName, row.ToBranchId, row.ToBranchName);
        var sender = new StationInfo(row.FromStationId, row.FromStationNumber, row.FromStationName, row.FromBranchId, row.FromBranchName);
        var returnId = Guid.NewGuid();
        await using (var transaction = (SqlTransaction)await target.BeginTransactionAsync(cancellationToken))
        {
            var reference = await ReferenceAsync(target, transaction, row.ToBranchId, row.ToStationNumber, cancellationToken);
            await using var update = new SqlCommand(
                $"""
                UPDATE dbo.CashTransfers
                SET Status = N'Rejected', ReceivedByUserID = @user, ReceivedByName = @name, ReceivedDeviceID = @device,
                    ReceivedAt = SYSUTCDATETIME(), RejectReason = @reason, UpdatedAt = SYSUTCDATETIME(){(hasCentral ? ", RelayedAt = SYSUTCDATETIME()" : "")}
                WHERE TransferID = @id AND Status = N'Pending' AND Kind = N'Transfer';
                """,
                target,
                transaction);
            update.Parameters.AddWithValue("@user", actor.UserId);
            update.Parameters.AddWithValue("@name", Name(actor.DisplayName));
            update.Parameters.AddWithValue("@device", actor.DeviceId);
            update.Parameters.AddWithValue("@reason", note);
            update.Parameters.AddWithValue("@id", transferId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new CashTransferException("تغيرت حالة التحويل. حدّث القائمة.", StatusCodes.Status409Conflict);
            }

            // المعاكس لا يخرج من جرار المستلم (لم يستلم شيئاً)، ويعود للمرسل حين يستلمه.
            await InsertTransferAsync(target, transaction, new NewTransfer(
                returnId,
                reference,
                row.BusinessId,
                CashTransferRules.KindReturn,
                transferId,
                row.Amount,
                CashTransferRules.ReturnNote(note),
                receiver,
                actor.DeviceId,
                null,
                actor.UserId,
                actor.DisplayName,
                sender,
                row.ReceiptsAmount), cancellationToken);
            await InsertEventAsync(target, transaction, transferId, "Rejected", row.Amount, actor, note, cancellationToken);
            await InsertEventAsync(target, transaction, returnId, "ReturnSent", row.Amount, actor, note, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        if (hasCentral)
        {
            await MarkRelayedAsync(target, transferId, cancellationToken);
            await MarkRelayedAsync(target, returnId, cancellationToken);
        }

        return new
        {
            returnId,
            message = $"تم رفض التحويل. يظهر المبلغ ({row.Amount:0.00}) في «استقبال» عند {row.FromBranchName} — نقطة {row.FromStationNumber}، ويعود إلى جرارها حين تستلمه.",
        };
    }

    // ---------------------------------------------------------------- relay & pull

    /// <summary>
    /// يرسل عمليات التحويل غير المرحّلة بترتيب السجل. فشل تحويل يوقف عملياته اللاحقة فقط، لا غيره ولا المبيعات.
    /// </summary>
    public static async Task<int> RelayAsync(SqlConnection local, SqlConnection central, CancellationToken cancellationToken)
    {
        if (!await LocalReadyAsync(local, cancellationToken))
        {
            return 0;
        }

        var pending = new List<(Guid OperationId, string Type, Guid TransferId)>();
        await using (var read = new SqlCommand(
            """
            SELECT OperationID, OperationType, SourceEntityID
            FROM dbo.BranchOperationLog
            WHERE Status NOT IN (N'Completed', N'Cancelled')
              AND OperationType IN (N'CashTransferSend', N'CashTransferAccept', N'CashTransferReject')
            ORDER BY Serial;
            """,
            local))
        {
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                pending.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2)));
            }
        }

        if (pending.Count == 0)
        {
            return 0;
        }

        if (!await LocalReadyAsync(central, cancellationToken))
        {
            foreach (var operation in pending)
            {
                await BranchOperationLog.MarkAsync(local, null, operation.OperationId, "Blocked", "قاعدة المركز لم تُحدَّث بعد لاستقبال التحويلات. سيُعاد الترحيل.", cancellationToken);
            }

            return 0;
        }

        var failed = new HashSet<Guid>();
        var sent = 0;
        foreach (var operation in pending)
        {
            if (failed.Contains(operation.TransferId))
            {
                await BranchOperationLog.MarkAsync(local, null, operation.OperationId, "Blocked", "بانتظار ترحيل عملية سابقة لنفس التحويل.", cancellationToken);
                continue;
            }

            try
            {
                var error = await RelayOneAsync(local, central, operation.Type, operation.TransferId, cancellationToken);
                if (error is null)
                {
                    await BranchOperationLog.MarkAsync(local, null, operation.OperationId, "Completed", "تم ترحيل التحويل إلى المركز.", cancellationToken);
                    sent++;
                }
                else
                {
                    failed.Add(operation.TransferId);
                    await BranchOperationLog.MarkAsync(local, null, operation.OperationId, "Blocked", error, cancellationToken);
                }
            }
            catch (SqlException exception)
            {
                failed.Add(operation.TransferId);
                await BranchOperationLog.MarkAsync(
                    local,
                    null,
                    operation.OperationId,
                    "Blocked",
                    "تعذر ترحيل التحويل: " + SalesInquiryLocal.SqlFailure(exception.Number, exception.Message),
                    cancellationToken);
            }
        }

        return sent;
    }

    /// <returns>null عند النجاح، وإلا سبب التوقف.</returns>
    private static async Task<string?> RelayOneAsync(SqlConnection local, SqlConnection central, string type, Guid transferId, CancellationToken cancellationToken)
    {
        var row = await ReadRowAsync(local, transferId, cancellationToken);
        if (row is null)
        {
            return "التحويل غير موجود في قاعدة الفرع.";
        }

        // الإرسال (وأيضاً ضمان وجود السطر قبل القبول/الرفض): إدراج مرة واحدة فقط بالمفتاح.
        await CopyTransferAsync(local, central, transferId, cancellationToken);
        if (type is CashTransferRules.AcceptOperation or CashTransferRules.RejectOperation)
        {
            var expected = type == CashTransferRules.AcceptOperation ? CashTransferRules.Accepted : CashTransferRules.Rejected;
            if (row.Status != expected)
            {
                return "حالة التحويل في الفرع لا تطابق العملية.";
            }

            await using var update = new SqlCommand(
                """
                UPDATE dbo.CashTransfers
                SET Status = @status, ReceivedByUserID = @user, ReceivedByName = @name, ReceivedDeviceID = @device,
                    ReceiverCashSessionID = @session, ReceivedAt = @at, RejectReason = @reason, RelayedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
                WHERE TransferID = @id AND Status = N'Pending';
                SELECT Status, ReceivedByUserID FROM dbo.CashTransfers WHERE TransferID = @id;
                """,
                central);
            update.Parameters.AddWithValue("@status", row.Status);
            update.Parameters.AddWithValue("@user", (object?)row.ReceivedByUserId ?? DBNull.Value);
            update.Parameters.AddWithValue("@name", (object?)row.ReceivedByName ?? DBNull.Value);
            update.Parameters.AddWithValue("@device", (object?)row.ReceivedDeviceId ?? DBNull.Value);
            update.Parameters.AddWithValue("@session", (object?)row.ReceiverCashSessionId ?? DBNull.Value);
            update.Parameters.Add("@at", SqlDbType.DateTime2).Value = (object?)row.ReceivedAt ?? DBNull.Value;
            update.Parameters.AddWithValue("@reason", (object?)row.RejectReason ?? DBNull.Value);
            update.Parameters.AddWithValue("@id", transferId);
            await using (var reader = await update.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return "التحويل غير موجود في المركز.";
                }

                var centralStatus = reader.GetString(0);
                var centralUser = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
                if (centralStatus != row.Status || centralUser != row.ReceivedByUserId)
                {
                    return $"تعارض: التحويل في المركز «{CashTransferRules.StatusText(centralStatus)}». راجع الإدارة.";
                }
            }

            if (type == CashTransferRules.RejectOperation)
            {
                var returnId = await ReturnIdAsync(local, transferId, cancellationToken);
                if (returnId is null)
                {
                    return "التحويل المعاكس غير موجود في قاعدة الفرع.";
                }

                await CopyTransferAsync(local, central, returnId.Value, cancellationToken);
                await CopyEventsAsync(local, central, returnId.Value, cancellationToken);
                await MarkRelayedAsync(local, returnId.Value, cancellationToken);
            }
        }

        await CopyEventsAsync(local, central, transferId, cancellationToken);
        await MarkRelayedAsync(local, transferId, cancellationToken);
        return null;
    }

    /// <summary>
    /// يسحب من المركز: (1) التحويلات المعلقة الموجهة لهذا الفرع، (2) حالة تحويلاتي المرسلة إلى فروع أخرى.
    /// </summary>
    public static async Task<int> PullAsync(SqlConnection local, SqlConnection central, Guid branchId, CancellationToken cancellationToken)
    {
        if (!await LocalReadyAsync(local, cancellationToken) || !await LocalReadyAsync(central, cancellationToken))
        {
            return 0;
        }

        var changed = 0;
        var incoming = new List<Guid>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (200) TransferID FROM dbo.CashTransfers
            WHERE ToBranchID = @branch AND Status = N'Pending'
            ORDER BY SentAt;
            """,
            central))
        {
            command.Parameters.AddWithValue("@branch", branchId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                incoming.Add(reader.GetGuid(0));
            }
        }

        foreach (var id in incoming)
        {
            if (await CopyTransferAsync(central, local, id, cancellationToken))
            {
                changed++;
            }
        }

        var mine = new List<Guid>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (200) TransferID FROM dbo.CashTransfers
            WHERE FromBranchID = @branch AND ToBranchID <> @branch AND Status = N'Pending' AND RelayedAt IS NOT NULL
            ORDER BY SentAt;
            """,
            local))
        {
            command.Parameters.AddWithValue("@branch", branchId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                mine.Add(reader.GetGuid(0));
            }
        }

        foreach (var id in mine)
        {
            var remote = await ReadRowAsync(central, id, cancellationToken);
            if (remote is null || remote.Status == CashTransferRules.Pending)
            {
                continue;
            }

            await using var update = new SqlCommand(
                """
                UPDATE dbo.CashTransfers
                SET Status = @status, ReceivedByUserID = @user, ReceivedByName = @name, ReceivedDeviceID = @device,
                    ReceiverCashSessionID = @session, ReceivedAt = @at, RejectReason = @reason, UpdatedAt = SYSUTCDATETIME()
                WHERE TransferID = @id AND Status = N'Pending';
                """,
                local);
            update.Parameters.AddWithValue("@status", remote.Status);
            update.Parameters.AddWithValue("@user", (object?)remote.ReceivedByUserId ?? DBNull.Value);
            update.Parameters.AddWithValue("@name", (object?)remote.ReceivedByName ?? DBNull.Value);
            update.Parameters.AddWithValue("@device", (object?)remote.ReceivedDeviceId ?? DBNull.Value);
            update.Parameters.AddWithValue("@session", (object?)remote.ReceiverCashSessionId ?? DBNull.Value);
            update.Parameters.Add("@at", SqlDbType.DateTime2).Value = (object?)remote.ReceivedAt ?? DBNull.Value;
            update.Parameters.AddWithValue("@reason", (object?)remote.RejectReason ?? DBNull.Value);
            update.Parameters.AddWithValue("@id", id);
            changed += await update.ExecuteNonQueryAsync(cancellationToken);
        }

        // تحويلات واردة ما زالت معلّقة هنا ورفضها المدير على المركز: تصير مرفوضة فلا تُستلم.
        var stale = new List<Guid>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (200) TransferID FROM dbo.CashTransfers
            WHERE ToBranchID = @branch AND Status = N'Pending' AND Kind = N'Transfer'
            ORDER BY SentAt;
            """,
            local))
        {
            command.Parameters.AddWithValue("@branch", branchId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                stale.Add(reader.GetGuid(0));
            }
        }

        foreach (var id in stale)
        {
            var remote = await ReadRowAsync(central, id, cancellationToken);
            if (remote is null || remote.Status != CashTransferRules.Rejected)
            {
                continue;
            }

            await using var update = new SqlCommand(
                """
                UPDATE dbo.CashTransfers
                SET Status = N'Rejected', ReceivedByUserID = @user, ReceivedByName = @name, ReceivedDeviceID = @device,
                    ReceivedAt = @at, RejectReason = @reason, RelayedAt = COALESCE(RelayedAt, SYSUTCDATETIME()), UpdatedAt = SYSUTCDATETIME()
                WHERE TransferID = @id AND Status = N'Pending';
                """,
                local);
            update.Parameters.AddWithValue("@user", (object?)remote.ReceivedByUserId ?? DBNull.Value);
            update.Parameters.AddWithValue("@name", (object?)remote.ReceivedByName ?? DBNull.Value);
            update.Parameters.AddWithValue("@device", (object?)remote.ReceivedDeviceId ?? DBNull.Value);
            update.Parameters.Add("@at", SqlDbType.DateTime2).Value = (object?)remote.ReceivedAt ?? DBNull.Value;
            update.Parameters.AddWithValue("@reason", (object?)remote.RejectReason ?? DBNull.Value);
            update.Parameters.AddWithValue("@id", id);
            changed += await update.ExecuteNonQueryAsync(cancellationToken);
        }

        return changed;
    }

    /// <summary>
    /// ينسخ الفرع والنقطة والجهاز (والموظف) إلى المركز إن لم تكن فيه، لتظهر النقطة وجهةً للتحويل
    /// حتى قبل أول بيعة أو جرد منها (فرع جديد مثل Store). لا يفشل: تعارض أو غياب جدول يُتجاهل.
    /// </summary>
    public static async Task PublishPointAsync(SqlConnection local, SqlConnection central, Guid branchId, Guid? stationId, Guid? deviceId, Guid? userId, CancellationToken cancellationToken)
    {
        try
        {
            await SaleCentralRelay.EnsureReferencesAsync(local, central, branchId, stationId, deviceId, userId, cancellationToken);
        }
        catch (SqlException)
        {
            // نقطة بنفس الرقم في نفس الفرع بمعرّف آخر، أو مخطط قديم: لا يوقف شيئاً.
        }
    }

    /// <summary>نقاط البيع المسجلة على أجهزة هذه القاعدة.</summary>
    public static async Task<IReadOnlyList<(Guid BranchId, Guid StationId, Guid DeviceId)>> LocalPointsAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        var rows = new List<(Guid, Guid, Guid)>();
        await using var command = new SqlCommand(
            """
            SELECT device.BranchID, device.StationID, device.DeviceID
            FROM dbo.Devices AS device
            INNER JOIN dbo.POSStations AS station ON station.StationID = device.StationID
            WHERE device.IsActive = 1 AND station.IsActive = 1 AND device.StationID IS NOT NULL;
            """,
            local);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
        }

        return rows;
    }

    /// <summary>فروع هذه القاعدة التي لها ورديات (لسحب الوارد في الخلفية).</summary>
    public static async Task<IReadOnlyList<Guid>> LocalBranchesAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        var rows = new List<Guid>();
        await using var command = new SqlCommand("SELECT DISTINCT BranchID FROM dbo.POSCashSessions WHERE Status = N'Open';", local);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(reader.GetGuid(0));
        }

        return rows;
    }

    public static async Task<bool> LocalReadyAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.CashTransfers', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.CashTransferEvents', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
            connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task TryRelayAsync(SqlConnection local, SqlConnection? central, CancellationToken cancellationToken)
    {
        if (central is null)
        {
            return;
        }

        try
        {
            await RelayAsync(local, central, cancellationToken);
        }
        catch (SqlException)
        {
            // يبقى في السجل ويعيده العامل.
        }
    }

    private static async Task TryPullAsync(SqlConnection local, SqlConnection? central, Guid branchId, CancellationToken cancellationToken)
    {
        if (central is null)
        {
            return;
        }

        try
        {
            await RelayAsync(local, central, cancellationToken);
            await PullAsync(local, central, branchId, cancellationToken);
        }
        catch (SqlException)
        {
            // القائمة المحلية تبقى صالحة بلا مركز.
        }
    }

    // ---------------------------------------------------------------- data helpers

    private static async Task<bool> CopyTransferAsync(SqlConnection from, SqlConnection to, Guid transferId, CancellationToken cancellationToken)
    {
        await using (var exists = new SqlCommand("SELECT 1 FROM dbo.CashTransfers WHERE TransferID = @id;", to))
        {
            exists.Parameters.AddWithValue("@id", transferId);
            if (await exists.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return false;
            }
        }

        // الوصولات تُنسخ فقط إن كان العمود في الطرفين (المركز أو الفرع قد يتأخر تحديثه)؛ الغائب يبقى صفراً.
        var columns = await CashReceipts.HasColumnAsync(from, "CashTransfers", cancellationToken)
            && await CashReceipts.HasColumnAsync(to, "CashTransfers", cancellationToken)
            ? TransferColumns + ", ReceiptsAmount"
            : TransferColumns;
        var values = await ReadValuesAsync(from, $"SELECT {columns} FROM dbo.CashTransfers WHERE TransferID = @id;", transferId, cancellationToken);
        if (values.Count == 0)
        {
            return false;
        }

        var row = values[0];
        var names = row.Keys.ToArray();
        await using var insert = new SqlCommand(
            $"""
             IF NOT EXISTS (SELECT 1 FROM dbo.CashTransfers WHERE TransferID = @TransferID)
                 INSERT INTO dbo.CashTransfers ({string.Join(", ", names)}, RelayedAt)
                 VALUES ({string.Join(", ", names.Select(name => "@" + name))}, SYSUTCDATETIME());
             """,
            to);
        foreach (var name in names)
        {
            insert.Parameters.AddWithValue("@" + name, row[name] ?? DBNull.Value);
        }

        try
        {
            return await insert.ExecuteNonQueryAsync(cancellationToken) > 0;
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            // نسخة أخرى (العامل أو الطلب) أدرجته في نفس اللحظة.
            return false;
        }
    }

    private static async Task CopyEventsAsync(SqlConnection from, SqlConnection to, Guid transferId, CancellationToken cancellationToken)
    {
        var rows = await ReadValuesAsync(from, $"SELECT {EventColumns} FROM dbo.CashTransferEvents WHERE TransferID = @id;", transferId, cancellationToken);
        foreach (var row in rows)
        {
            var names = row.Keys.ToArray();
            await using var insert = new SqlCommand(
                $"""
                 IF NOT EXISTS (SELECT 1 FROM dbo.CashTransferEvents WHERE EventID = @EventID)
                     INSERT INTO dbo.CashTransferEvents ({string.Join(", ", names)}, RelayedAt)
                     VALUES ({string.Join(", ", names.Select(name => "@" + name))}, SYSUTCDATETIME());
                 """,
                to);
            foreach (var name in names)
            {
                insert.Parameters.AddWithValue("@" + name, row[name] ?? DBNull.Value);
            }

            try
            {
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException exception) when (exception.Number is 2601 or 2627)
            {
                // أُدرج في نفس اللحظة.
            }
        }
    }

    private static async Task<List<Dictionary<string, object?>>> ReadValuesAsync(SqlConnection connection, string sql, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var index = 0; index < reader.FieldCount; index++)
            {
                row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>الجهاز التابع بلا قاعدة: التحويل كُتب على المركز نفسه، فهو مُرحَّل.</summary>
    private static async Task MarkFollowerRelayedAsync(SqlConnection local, Guid transferId, CancellationToken cancellationToken)
    {
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null)
        {
            await MarkRelayedAsync(local, transferId, cancellationToken);
        }
    }

    private static async Task MarkRelayedAsync(SqlConnection local, Guid transferId, CancellationToken cancellationToken)
    {
        await using var mark = new SqlCommand(
            """
            UPDATE dbo.CashTransfers SET RelayedAt = SYSUTCDATETIME() WHERE TransferID = @id;
            UPDATE dbo.CashTransferEvents SET RelayedAt = SYSUTCDATETIME() WHERE TransferID = @id AND RelayedAt IS NULL;
            """,
            local);
        mark.Parameters.AddWithValue("@id", transferId);
        await mark.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Guid?> ReturnIdAsync(SqlConnection connection, Guid transferId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT TransferID FROM dbo.CashTransfers WHERE ReturnOfTransferID = @id;", connection);
        command.Parameters.AddWithValue("@id", transferId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static async Task InsertTransferAsync(SqlConnection connection, SqlTransaction transaction, NewTransfer draft, CancellationToken cancellationToken)
    {
        if (draft.ReceiptsAmount != 0m && !await HasReceiptsColumnAsync(connection, transaction, cancellationToken))
        {
            throw new CashTransferException("حدّث قاعدة البيانات أولاً (خانة الوصولات غير مفعّلة بعد).", StatusCodes.Status409Conflict);
        }

        await using var insert = new SqlCommand(
            """
            INSERT INTO dbo.CashTransfers
            (
                TransferID, ReferenceNumber, BusinessID, Kind, ReturnOfTransferID, Amount, Note,
                FromBranchID, FromBranchName, FromStationID, FromStationNumber, FromStationName, FromDeviceID, FromCashSessionID,
                SentByUserID, SentByName, SentAt,
                ToBranchID, ToBranchName, ToStationID, ToStationNumber, ToStationName, Status, UpdatedAt
            )
            VALUES
            (
                @id, @reference, @business, @kind, @returnOf, @amount, @note,
                @fromBranch, @fromBranchName, @fromStation, @fromStationNumber, @fromStationName, @device, @session,
                @user, @userName, SYSUTCDATETIME(),
                @toBranch, @toBranchName, @toStation, @toStationNumber, @toStationName, N'Pending', SYSUTCDATETIME()
            );
            """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("@id", draft.TransferId);
        insert.Parameters.AddWithValue("@reference", draft.Reference);
        insert.Parameters.AddWithValue("@business", draft.BusinessId);
        insert.Parameters.AddWithValue("@kind", draft.Kind);
        insert.Parameters.AddWithValue("@returnOf", (object?)draft.ReturnOf ?? DBNull.Value);
        AddMoney(insert, "@amount", draft.Amount);
        insert.Parameters.AddWithValue("@note", (object?)draft.Note ?? DBNull.Value);
        insert.Parameters.AddWithValue("@fromBranch", draft.From.BranchId);
        insert.Parameters.AddWithValue("@fromBranchName", draft.From.BranchName);
        insert.Parameters.AddWithValue("@fromStation", draft.From.StationId);
        insert.Parameters.AddWithValue("@fromStationNumber", draft.From.StationNumber);
        insert.Parameters.AddWithValue("@fromStationName", draft.From.StationName);
        insert.Parameters.AddWithValue("@device", draft.DeviceId);
        insert.Parameters.AddWithValue("@session", (object?)draft.CashSessionId ?? DBNull.Value);
        insert.Parameters.AddWithValue("@user", draft.UserId);
        insert.Parameters.AddWithValue("@userName", Name(draft.UserName));
        insert.Parameters.AddWithValue("@toBranch", draft.To.BranchId);
        insert.Parameters.AddWithValue("@toBranchName", draft.To.BranchName);
        insert.Parameters.AddWithValue("@toStation", draft.To.StationId);
        insert.Parameters.AddWithValue("@toStationNumber", draft.To.StationNumber);
        insert.Parameters.AddWithValue("@toStationName", draft.To.StationName);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        if (draft.ReceiptsAmount != 0m)
        {
            await using var receipts = new SqlCommand("UPDATE dbo.CashTransfers SET ReceiptsAmount = @receipts WHERE TransferID = @id;", connection, transaction);
            AddMoney(receipts, "@receipts", draft.ReceiptsAmount);
            receipts.Parameters.AddWithValue("@id", draft.TransferId);
            await receipts.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<bool> HasReceiptsColumnAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT COL_LENGTH(N'dbo.CashTransfers', N'ReceiptsAmount');", connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
    }

    private static async Task InsertEventAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid transferId,
        string type,
        decimal amount,
        PosDeviceContext actor,
        string? note,
        CancellationToken cancellationToken)
    {
        await using var insert = new SqlCommand(
            """
            INSERT INTO dbo.CashTransferEvents (EventID, TransferID, EventType, Amount, BranchID, StationID, DeviceID, UserID, UserName, Note, OccurredAt)
            VALUES (@id, @transfer, @type, @amount, @branch, @station, @device, @user, @name, @note, SYSUTCDATETIME());
            """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("@id", Guid.NewGuid());
        insert.Parameters.AddWithValue("@transfer", transferId);
        insert.Parameters.AddWithValue("@type", type);
        AddMoney(insert, "@amount", amount);
        insert.Parameters.AddWithValue("@branch", actor.BranchId);
        insert.Parameters.AddWithValue("@station", actor.StationId);
        insert.Parameters.AddWithValue("@device", actor.DeviceId);
        insert.Parameters.AddWithValue("@user", actor.UserId);
        insert.Parameters.AddWithValue("@name", Name(actor.DisplayName));
        insert.Parameters.AddWithValue("@note", (object?)note ?? DBNull.Value);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<StationInfo?> ReadStationAsync(SqlConnection connection, Guid stationId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT station.StationID, station.StationNumber, station.StationName, branch.BranchID, branch.BranchName
            FROM dbo.POSStations AS station
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = station.BranchID
            WHERE station.StationID = @station AND station.IsActive = 1 AND branch.IsActive = 1;
            """,
            connection);
        command.Parameters.AddWithValue("@station", stationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StationInfo(reader.GetGuid(0), PointNumber(reader.GetInt32(1)), reader.GetString(2), reader.GetGuid(3), reader.GetString(4))
            : null;
    }

    /// <summary>رقم النقطة الظاهر: محطة الجهاز التابع على المركز 100000+رقمها، ورقمها الحقيقي هو الباقي.</summary>
    internal static int PointNumber(int stationNumber) =>
        stationNumber >= XtraPOS.Api.CentralHost.CentralFollowerRoute.StationNumberBase
            ? stationNumber - XtraPOS.Api.CentralHost.CentralFollowerRoute.StationNumberBase
            : stationNumber;

    private static async Task<string> ReferenceAsync(SqlConnection connection, SqlTransaction? transaction, Guid branchId, int stationNumber, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT ISNULL(BranchCode, N'') FROM dbo.Branches WHERE BranchID = @branch;", connection, transaction);
        command.Parameters.AddWithValue("@branch", branchId);
        var code = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (string.IsNullOrWhiteSpace(code)) code = "0";
        return string.Create(CultureInfo.InvariantCulture, $"MT-{code}-{stationNumber}-{DateTime.UtcNow:yyMMddHHmmss}");
    }

    private static async Task<TransferRow> RequireIncomingAsync(SqlConnection local, PosDeviceContext actor, Guid transferId, CancellationToken cancellationToken)
    {
        var row = await ReadRowAsync(local, transferId, cancellationToken)
            ?? throw new CashTransferException("التحويل غير موجود. حدّث القائمة.", StatusCodes.Status404NotFound);
        if (row.ToStationId != actor.StationId
            && !(row.ToBranchId == actor.BranchId && row.ToStationNumber == await StationNumberAsync(local, actor.StationId, cancellationToken)))
        {
            throw new CashTransferException("هذا التحويل موجّه إلى نقطة أخرى.", StatusCodes.Status403Forbidden);
        }

        return row;
    }

    private static async Task<TransferRow?> ReadRowAsync(SqlConnection connection, Guid transferId, CancellationToken cancellationToken)
    {
        var receipts = await CashReceipts.SelectAsync(connection, "CashTransfers", cancellationToken);
        await using var command = new SqlCommand($"SELECT {TransferColumns}, RelayedAt, {OriginalNoteColumn}, {receipts} FROM dbo.CashTransfers WHERE TransferID = @id;", connection);
        command.Parameters.AddWithValue("@id", transferId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? TransferRow.Read(reader) : null;
    }

    private static async Task<IReadOnlyList<object>> ReadRowsAsync(SqlConnection connection, string tail, PosDeviceContext actor, int stationNumber, CancellationToken cancellationToken)
    {
        var receipts = await CashReceipts.SelectAsync(connection, "CashTransfers", cancellationToken);
        await using var command = new SqlCommand($"SELECT {TransferColumns}, RelayedAt, {OriginalNoteColumn}, {receipts} FROM dbo.CashTransfers {tail};", connection);
        command.Parameters.AddWithValue("@station", actor.StationId);
        command.Parameters.AddWithValue("@branch", actor.BranchId);
        command.Parameters.AddWithValue("@number", stationNumber);
        var rows = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(TransferRow.Read(reader).ToView(actor.StationId));
        }

        return rows;
    }

    private static async Task RequireLocalReadyAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        if (!await LocalReadyAsync(local, cancellationToken))
        {
            throw new CashTransferException("حدّث قاعدة البيانات أولاً (تحويل المال غير مفعّل بعد).", StatusCodes.Status409Conflict);
        }
    }

    private static string Payload(Guid transferId, string reference, decimal amount) =>
        JsonSerializer.Serialize(new { transferId, reference, amount });

    private static string Name(string? name)
    {
        var text = string.IsNullOrWhiteSpace(name) ? "—" : name.Trim();
        return text.Length > 150 ? text[..150] : text;
    }

    private async Task<SqlConnection> OpenLocalAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>للاختبارات فقط: يفتح قاعدة «المركز» بدل إعدادات الجهاز.</summary>
    public Func<CancellationToken, Task<SqlConnection?>>? CentralOpenerForTests { get; init; }

    /// <summary>اتصال بالمركز بمهلة قصيرة؛ null إن لم يتوفر (العمل المحلي يستمر).</summary>
    public async Task<SqlConnection?> OpenCentralAsync(CancellationToken cancellationToken)
    {
        if (CentralOpenerForTests is not null)
        {
            return await CentralOpenerForTests(cancellationToken);
        }

        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;

        // الجهاز التابع بلا قاعدة: «قاعدته» هي المركز، فالمركز متاح بالاتصال نفسه (للوجهات وسجل النقاط).
        // كل نسخ بين القاعدتين يصبح بلا أثر لأن السطر موجود أصلاً.
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is { } follower)
        {
            var direct = new SqlConnection(follower.ConnectionString);
            await direct.OpenAsync(cancellationToken);
            return direct;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CentralTimeout);
        try
        {
            var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, timeout.Token);
            if (settings is null)
            {
                return null;
            }

            var builder = new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName))
            {
                ConnectTimeout = XtraPOS.Api.Sync.CentralReachability.ConnectTimeout((int)CentralTimeout.TotalSeconds),
            };
            var connection = new SqlConnection(builder.ConnectionString);
            try
            {
                await connection.OpenAsync(timeout.Token);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
        catch (Exception exception) when (
            exception is SqlException or InvalidOperationException or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private static void AddMoney(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 19;
        parameter.Scale = 4;
        parameter.Value = value;
    }

    /// <summary>CanSend/CanReceive من «نقاط تحويل المال» في المركز؛ null = غير معروف (المركز قبل الترحيل 081 أو نسخة محلية قديمة) فيُسمح كما كان.</summary>
    private sealed record StationInfo(
        Guid StationId,
        int StationNumber,
        string StationName,
        Guid BranchId,
        string BranchName,
        bool? CanSend = null,
        bool? CanReceive = null,
        string? SharedWith = null);

    private sealed record NewTransfer(
        Guid TransferId,
        string Reference,
        Guid BusinessId,
        string Kind,
        Guid? ReturnOf,
        decimal Amount,
        string? Note,
        StationInfo From,
        Guid DeviceId,
        Guid? CashSessionId,
        Guid UserId,
        string UserName,
        StationInfo To,
        decimal ReceiptsAmount = 0m);

    private sealed record TransferRow(
        Guid TransferId,
        string ReferenceNumber,
        Guid BusinessId,
        string Kind,
        Guid? ReturnOfTransferId,
        decimal Amount,
        string? Note,
        Guid FromBranchId,
        string FromBranchName,
        Guid FromStationId,
        int FromStationNumber,
        string FromStationName,
        Guid FromDeviceId,
        string SentByName,
        DateTime SentAt,
        Guid ToBranchId,
        string ToBranchName,
        Guid ToStationId,
        int ToStationNumber,
        string ToStationName,
        string Status,
        Guid? ReceivedByUserId,
        string? ReceivedByName,
        Guid? ReceivedDeviceId,
        Guid? ReceiverCashSessionId,
        DateTime? ReceivedAt,
        string? RejectReason,
        DateTime? RelayedAt,
        string? OriginalNote = null,
        decimal ReceiptsAmount = 0m)
    {
        // Column order = TransferColumns + RelayedAt (+ OriginalNote, + ReceiptsAmount).
        public static TransferRow Read(SqlDataReader reader) => new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetGuid(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.GetDecimal(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetGuid(7),
            reader.GetString(8),
            reader.GetGuid(9),
            reader.GetInt32(10),
            reader.GetString(11),
            reader.GetGuid(12),
            reader.GetString(15),
            Utc(reader.GetDateTime(16)),
            reader.GetGuid(17),
            reader.GetString(18),
            reader.GetGuid(19),
            reader.GetInt32(20),
            reader.GetString(21),
            reader.GetString(22),
            reader.IsDBNull(23) ? null : reader.GetGuid(23),
            reader.IsDBNull(24) ? null : reader.GetString(24),
            reader.IsDBNull(25) ? null : reader.GetGuid(25),
            reader.IsDBNull(26) ? null : reader.GetGuid(26),
            reader.IsDBNull(27) ? null : Utc(reader.GetDateTime(27)),
            reader.IsDBNull(28) ? null : reader.GetString(28),
            reader.IsDBNull(30) ? null : Utc(reader.GetDateTime(30)),
            reader.FieldCount > 31 && !reader.IsDBNull(31) ? reader.GetString(31) : null,
            reader.FieldCount > 32 && !reader.IsDBNull(32) ? reader.GetDecimal(32) : 0m);

        public object ToView(Guid stationId)
        {
            var outgoing = FromStationId == stationId;
            return new
            {
                transferId = TransferId,
                reference = ReferenceNumber,
                kind = Kind,
                direction = outgoing ? "out" : "in",
                amount = Amount,
                cashAmount = CashReceipts.Cash(Amount, ReceiptsAmount),
                receiptsAmount = ReceiptsAmount,
                note = Note,
                originalNote = OriginalNote,
                fromBranch = FromBranchName,
                fromStation = FromStationNumber,
                fromStationName = FromStationName,
                toBranch = ToBranchName,
                toStation = ToStationNumber,
                toStationName = ToStationName,
                sentBy = SentByName,
                sentAt = SentAt,
                status = Status,
                statusText = CashTransferRules.StatusText(Status),
                receivedBy = ReceivedByName,
                receivedAt = ReceivedAt,
                rejectReason = RejectReason,
                relayed = RelayedAt is not null,
                canReject = !outgoing && Status == CashTransferRules.Pending && CashTransferRules.CanReject(Kind),
            };
        }

        private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }
}
