using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Targets.SalesTargetRules;

namespace XtraPOS.Api.Targets;

/// <summary>
/// «أهداف البائعين» (الإعدادات)، ومؤشر التقدم في شاشة البيع، و«أهداف الموظفين» في التدقيق والمراجعة،
/// و«ملاحظات الزبائن» (شاشة البيع) و«شكاوى الزبائن» (المدير والمشرف). كلها على المركز (الترحيل 088).
/// الإنجاز يُحسب من بيانات المركز: المبيعات المرحّلة، عدّ الجرار، هويات العضوية، والملاحظات.
/// </summary>
public sealed class SalesTargetsService(InventoryCountService inventory, ILogger<SalesTargetsService> logger)
{
    public const string CentralRequired = "الأهداف وملاحظات الزبائن تُحفظ على المركز، والمركز غير متاح الآن.";
    public const string MigrationMissing = "قاعدة المركز لم تُحدَّث بعد للأهداف وملاحظات الزبائن (الترحيل 088).";

    public sealed class TargetRequest
    {
        public Guid? TargetId { get; set; }
        public string? ScopeType { get; set; }
        public string? ShiftKind { get; set; }
        public Guid? UserId { get; set; }
        public string? Metric { get; set; }
        public Guid? ItemId { get; set; }

        /// <summary>لهدف «عدد العروض المبيوعة»: عرض واحد، أو فارغ لكل العروض.</summary>
        public Guid? OfferId { get; set; }
        public decimal? TargetValue { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
    }

    public sealed class FeedbackRequest
    {
        public string? Kind { get; set; }
        public Guid? ItemId { get; set; }
        public string? ItemNumber { get; set; }
        public string? ItemName { get; set; }
        public decimal? RequestedPrice { get; set; }
        public string? QualityIssue { get; set; }
        public Guid? CustomerId { get; set; }
        public string? CustomerNumber { get; set; }
        public string? CustomerName { get; set; }
    }

    private static TimeZoneInfo Zone => XtraPOS.Api.Endpoints.SalesInquiryEndpoints.BusinessZone();

    private static DateTime NowLocal => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone);

    private static DateTime ToUtc(DateTime local) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Zone);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    // ------------------------------------------------------------------ الإعدادات: الأهداف

    public async Task<object> ConfigAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await RequireCentralAsync(cancellationToken);
        var targets = await ReadTargetsAsync(central, actor.BusinessId, null, cancellationToken);
        var employees = new List<object>();
        await using (var command = new SqlCommand(
            "SELECT UserID, DisplayName, EmployeeNumber FROM dbo.Users WHERE IsActive = 1 ORDER BY DisplayName;", central))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                employees.Add(new
                {
                    userId = reader.GetGuid(0),
                    name = reader.GetString(1),
                    employeeNumber = reader.IsDBNull(2) ? null : reader.GetString(2),
                });
            }
        }

        var today = DateOnly.FromDateTime(NowLocal);
        var offers = await XtraPOS.Api.Offers.BundleOfferStore.ReadyAsync(central, cancellationToken)
            ? await XtraPOS.Api.Offers.BundleOfferStore.ReadAsync(central, actor.BusinessId, cancellationToken)
            : [];
        return new
        {
            today,
            offers = offers.Where(row => row.Offer.IsActive && row.Offer.EndDate >= today)
                .Select(row => new { offerId = row.Offer.OfferId, name = row.Offer.Name, startDate = row.Offer.StartDate, endDate = row.Offer.EndDate }),
            eveningStart = FormatTime(await EveningStartAsync(central, actor.BusinessId, cancellationToken)),
            targets = targets.Select(TargetView),
            employees,
        };
    }

    public async Task<object> SaveTargetAsync(PosDeviceContext actor, TargetRequest request, CancellationToken cancellationToken)
    {
        var scope = request.ScopeType == ScopeEmployee ? ScopeEmployee : ScopeShift;
        var shift = scope == ScopeShift ? (request.ShiftKind is ShiftMorning or ShiftEvening ? request.ShiftKind : ShiftAll) : null;
        if (!IsMetric(request.Metric)) throw new InventoryException("اختر نوع الهدف.");
        var metric = request.Metric!;
        var value = NormalizeValue(request.TargetValue) ?? throw new InventoryException("أدخل قيمة الهدف (أكبر من صفر).");
        if (metric != "SalesTotal" && value != Math.Floor(value)) throw new InventoryException("قيمة هذا الهدف عدد صحيح.");
        var today = DateOnly.FromDateTime(NowLocal);
        var start = request.StartDate ?? today;
        var end = request.EndDate ?? start.AddDays(7);
        if (end < start) throw new InventoryException("تاريخ النهاية قبل تاريخ البداية.");
        if (end.DayNumber - start.DayNumber > 366) throw new InventoryException("أقصى مدة للهدف سنة.");

        await using var central = await RequireCentralAsync(cancellationToken);
        string? userName = null;
        if (scope == ScopeEmployee && request.UserId is Guid userId && userId != Guid.Empty)
        {
            await using var read = new SqlCommand("SELECT DisplayName FROM dbo.Users WHERE UserID = @id AND IsActive = 1;", central);
            read.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = userId;
            userName = await read.ExecuteScalarAsync(cancellationToken) as string
                ?? throw new InventoryException("الموظف غير موجود أو موقوف.");
        }

        if (metric == "OfferCount" && !await XtraPOS.Api.Offers.BundleOfferStore.ReadyAsync(central, cancellationToken))
        {
            throw new InventoryException(XtraPOS.Api.Offers.BundleOffersService.MigrationMissing, StatusCodes.Status503ServiceUnavailable);
        }

        XtraPOS.Api.Offers.BundleOffer? offer = null;
        if (metric == "OfferCount" && request.OfferId is Guid offerId && offerId != Guid.Empty)
        {
            offer = (await XtraPOS.Api.Offers.BundleOfferStore.ReadAsync(central, actor.BusinessId, cancellationToken))
                .FirstOrDefault(row => row.Offer.OfferId == offerId)?.Offer ?? throw new InventoryException("العرض غير موجود.");
        }

        (string Number, string? Name)? item = null;
        if (metric == "ItemQty")
        {
            if (request.ItemId is not Guid itemId || itemId == Guid.Empty) throw new InventoryException("ابحث عن الصنف وحدده.");
            await using var read = new SqlCommand("SELECT ItemNumber, ItemName FROM dbo.Items WHERE ItemID = @id;", central);
            read.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InventoryException("الصنف غير موجود.");
            item = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }

        var id = request.TargetId is Guid existing && existing != Guid.Empty ? existing : Guid.NewGuid();
        await using (var count = new SqlCommand("SELECT COUNT(*) FROM dbo.SalesTargets WHERE BusinessID = @business AND IsActive = 1 AND TargetID <> @id;", central))
        {
            count.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            count.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            if (Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)) >= MaxTargets)
            {
                throw new InventoryException($"أقصى عدد للأهداف {MaxTargets}.");
            }
        }

        await using (var save = new SqlCommand(
            """
            UPDATE dbo.SalesTargets
            SET ScopeType = @scope, ShiftKind = @shift, UserID = @user, UserName = @userName, Metric = @metric,
                ItemID = @item, ItemNumber = @itemNumber, ItemName = @itemName, TargetValue = @value,
                StartDate = @start, EndDate = @end, IsActive = 1, UpdatedAt = SYSUTCDATETIME()
            WHERE TargetID = @id AND BusinessID = @business;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.SalesTargets
                    (TargetID, BusinessID, ScopeType, ShiftKind, UserID, UserName, Metric, ItemID, ItemNumber, ItemName, TargetValue, StartDate, EndDate, CreatedByName)
                VALUES (@id, @business, @scope, @shift, @user, @userName, @metric, @item, @itemNumber, @itemName, @value, @start, @end, @by);
            """,
            central))
        {
            save.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            save.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            save.Parameters.Add("@scope", SqlDbType.NVarChar, 10).Value = scope;
            save.Parameters.Add("@shift", SqlDbType.NVarChar, 10).Value = (object?)shift ?? DBNull.Value;
            save.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userName is null ? DBNull.Value : request.UserId!.Value;
            save.Parameters.Add("@userName", SqlDbType.NVarChar, 200).Value = (object?)userName ?? DBNull.Value;
            save.Parameters.Add("@metric", SqlDbType.NVarChar, 20).Value = metric;
            save.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = (object?)offer?.OfferId ?? (item is null ? DBNull.Value : request.ItemId!.Value);
            save.Parameters.Add("@itemNumber", SqlDbType.NVarChar, 100).Value = (object?)item?.Number ?? DBNull.Value;
            save.Parameters.Add("@itemName", SqlDbType.NVarChar, 500).Value = (object?)offer?.Name ?? (object?)item?.Name ?? DBNull.Value;
            var valueParameter = save.Parameters.Add("@value", SqlDbType.Decimal);
            valueParameter.Precision = 19;
            valueParameter.Scale = 4;
            valueParameter.Value = value;
            save.Parameters.Add("@start", SqlDbType.Date).Value = start.ToDateTime(TimeOnly.MinValue);
            save.Parameters.Add("@end", SqlDbType.Date).Value = end.ToDateTime(TimeOnly.MinValue);
            save.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = actor.DisplayName;
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        logger.LogInformation("Sales target {Target} saved by {User}.", id, actor.UserId);
        return await ConfigAsync(actor, cancellationToken);
    }

    public async Task<object> DeleteTargetAsync(PosDeviceContext actor, Guid targetId, CancellationToken cancellationToken)
    {
        await using (var central = await RequireCentralAsync(cancellationToken))
        {
            await using var delete = new SqlCommand("UPDATE dbo.SalesTargets SET IsActive = 0, UpdatedAt = SYSUTCDATETIME() WHERE TargetID = @id AND BusinessID = @business;", central);
            delete.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = targetId;
            delete.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        return await ConfigAsync(actor, cancellationToken);
    }

    public async Task<object> SaveEveningStartAsync(PosDeviceContext actor, string? eveningStart, CancellationToken cancellationToken)
    {
        var value = FormatTime(NormalizeEveningStart(eveningStart));
        await using (var central = await RequireCentralAsync(cancellationToken))
        {
            await using var save = new SqlCommand(
                """
                UPDATE dbo.SalesTargetSettings SET EveningShiftStart = @value, UpdatedAt = SYSUTCDATETIME() WHERE BusinessID = @business;
                IF @@ROWCOUNT = 0 INSERT INTO dbo.SalesTargetSettings (BusinessID, EveningShiftStart) VALUES (@business, @value);
                """,
                central);
            save.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            save.Parameters.Add("@value", SqlDbType.NVarChar, 5).Value = value;
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        return await ConfigAsync(actor, cancellationToken);
    }

    /// <summary>بحث صنف على المركز: الرقم المطابق أولاً، ثم ما يبدأ به الرقم أو يحتويه الاسم.</summary>
    public async Task<object> SearchItemsAsync(string? query, CancellationToken cancellationToken)
    {
        var text = (query ?? "").Trim();
        if (text.Length == 0) return new { items = Array.Empty<object>() };
        await using var central = await RequireCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TOP (40) ItemID, ItemNumber, ItemName
            FROM dbo.Items
            WHERE IsActive = 1 AND (ItemNumber = @text OR ItemNumber LIKE @prefix OR ItemName LIKE @contains)
            ORDER BY CASE WHEN ItemNumber = @text THEN 0 WHEN ItemNumber LIKE @prefix THEN 1 ELSE 2 END, ItemNumber;
            """,
            central);
        var escaped = text.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        command.Parameters.Add("@text", SqlDbType.NVarChar, 100).Value = text;
        command.Parameters.Add("@prefix", SqlDbType.NVarChar, 110).Value = escaped + "%";
        command.Parameters.Add("@contains", SqlDbType.NVarChar, 520).Value = "%" + escaped.Replace(' ', '%') + "%";
        var items = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new { itemId = reader.GetGuid(0), itemNumber = reader.GetString(1), itemName = reader.IsDBNull(2) ? null : reader.GetString(2) });
        }

        return new { items };
    }

    // ------------------------------------------------------------------ الإنجاز

    /// <summary>
    /// مؤشر شاشة البيع: أهداف اليوم التي تخص هذا البائع (حسب الموظف) أو الشيفت الحالي في فرعه (حسب الشيفت).
    /// بلا مركز أو قبل الترحيل: قائمة فارغة دون خطأ، فالطلب يتكرر.
    /// </summary>
    public async Task<object> ProgressAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var empty = new { available = false, shift = (string?)null, items = Array.Empty<object>() };
        SqlConnection? central;
        try
        {
            central = await inventory.OpenCentralAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return empty;
        }

        if (central is null) return empty;
        await using var lease = central;
        try
        {
            if (!await HasTablesAsync(central, cancellationToken)) return empty;
            var now = NowLocal;
            var today = DateOnly.FromDateTime(now);
            var evening = await EveningStartAsync(central, actor.BusinessId, cancellationToken);
            var shift = ShiftAt(now.TimeOfDay, evening);
            var targets = (await ReadTargetsAsync(central, actor.BusinessId, today, cancellationToken))
                .Where(target => target.ScopeType == ScopeShift
                    ? AppliesToShift(target.ShiftKind, shift)
                    : target.UserId is null || target.UserId == actor.UserId)
                .ToList();
            if (targets.Count == 0) return new { available = true, shift = (string?)ShiftLabel(shift), items = Array.Empty<object>() };

            var branchIds = await SameBranchIdsAsync(central, actor.BranchId, cancellationToken);
            var events = await LoadEventsAsync(central, actor.BusinessId, today, today, targets, cancellationToken);
            // فروع بنفس الاسم (نقاط تابعة) تُحسب فرعاً واحداً.
            var mine = events.Select(entry => branchIds.Contains(entry.BranchId) ? entry with { BranchId = actor.BranchId } : entry).ToList();
            var rows = Evaluate(targets, mine, today, today, now, evening, [actor.BranchId]);
            var items = new List<object>();
            foreach (var target in targets)
            {
                var row = target.ScopeType == ScopeShift
                    ? rows.FirstOrDefault(entry => entry.TargetId == target.TargetId && entry.Shift == shift && entry.BranchId == actor.BranchId)
                    : rows.FirstOrDefault(entry => entry.TargetId == target.TargetId && entry.UserId == actor.UserId);
                var actual = row?.Actual ?? 0m;
                items.Add(new
                {
                    targetId = target.TargetId,
                    metric = target.Metric,
                    label = Label(target),
                    scope = target.ScopeType == ScopeShift ? ShiftLabel(shift) : "هدفك اليوم",
                    target = target.TargetValue,
                    actual,
                    percent = Percent(actual, target.TargetValue),
                });
            }

            return new { available = true, shift = (string?)ShiftLabel(shift), items };
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Sales target progress was not read from central.");
            return empty;
        }
    }

    /// <summary>«أهداف الموظفين» في التدقيق والمراجعة: نتيجة كل هدف لكل يوم في الفترة.</summary>
    public async Task<object> ReportAsync(PosDeviceContext actor, DateOnly? from, DateOnly? to, CancellationToken cancellationToken, bool seeProfit = false)
    {
        var today = DateOnly.FromDateTime(NowLocal);
        var start = from ?? today.AddDays(-6);
        var end = to ?? today;
        if (end < start) (start, end) = (end, start);
        if (end.DayNumber - start.DayNumber >= MaxReportDays) start = end.AddDays(-(MaxReportDays - 1));

        await using var central = await RequireCentralAsync(cancellationToken);
        var evening = await EveningStartAsync(central, actor.BusinessId, cancellationToken);
        var targets = (await ReadTargetsAsync(central, actor.BusinessId, null, cancellationToken))
            .Where(target => target.StartDate <= end && target.EndDate >= start)
            .ToList();
        var branches = new Dictionary<Guid, string>();
        await using (var read = new SqlCommand(
            "SELECT BranchID, BranchName, ISNULL(BranchType, N'') FROM dbo.Branches WHERE BusinessID = @business AND IsActive = 1;", central))
        {
            read.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                branches[reader.GetGuid(0)] = reader.GetString(1).Trim();
            }
        }

        // نقاط الفرع الواحد (بنفس الاسم) تُجمع تحت أول معرّف لذلك الاسم.
        var canonical = branches.GroupBy(pair => pair.Value).ToDictionary(group => group.Key, group => group.Min(pair => pair.Key));
        var events = (await LoadEventsAsync(central, actor.BusinessId, start, end, targets, cancellationToken))
            .Select(entry => branches.TryGetValue(entry.BranchId, out var name) ? entry with { BranchId = canonical[name] } : entry)
            .ToList();
        var users = new Dictionary<Guid, string>();
        await using (var read = new SqlCommand("SELECT UserID, DisplayName FROM dbo.Users;", central))
        {
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                users[reader.GetGuid(0)] = reader.GetString(1);
            }
        }

        var rows = Evaluate(targets, events, start, end, NowLocal, evening, []);
        var byId = targets.ToDictionary(target => target.TargetId);
        return new
        {
            from = start,
            to = end,
            seeProfit,
            eveningStart = FormatTime(evening),
            targets = targets.Select(TargetView),
            rows = rows
                .OrderByDescending(row => row.Date)
                .ThenBy(row => Label(byId[row.TargetId]))
                .Select(row => new
                {
                    targetId = row.TargetId,
                    date = row.Date,
                    metric = row.Metric,
                    label = Label(byId[row.TargetId]),
                    scopeType = row.ScopeType,
                    shift = row.Shift is null ? null : ShiftLabel(row.Shift),
                    branchName = row.BranchId is Guid branch && branches.TryGetValue(branch, out var branchName) ? branchName : null,
                    userId = row.UserId,
                    userName = row.UserId is Guid user && users.TryGetValue(user, out var userName) ? userName : null,
                    target = row.Target,
                    actual = row.Actual,
                    offerSales = row.Sales,
                    offerProfit = seeProfit ? row.Profit : null,
                    percent = row.Percent,
                    achieved = row.Achieved,
                }),
        };
    }

    private static string Label(Target target) => target.Metric switch
    {
        "ItemQty" => $"{MetricLabel(target.Metric)}: {target.ItemNumber} {target.ItemName}".Trim(),
        "OfferCount" => target.ItemId is null ? "العروض المبيوعة" : $"عرض: {target.ItemName}",
        _ => MetricLabel(target.Metric),
    };

    private static object TargetView(Target target) => new
    {
        targetId = target.TargetId,
        scopeType = target.ScopeType,
        shiftKind = target.ShiftKind,
        userId = target.UserId,
        userName = target.UserName,
        metric = target.Metric,
        metricLabel = MetricLabel(target.Metric),
        itemId = target.ItemId,
        itemNumber = target.ItemNumber,
        itemName = target.ItemName,
        targetValue = target.TargetValue,
        startDate = target.StartDate,
        endDate = target.EndDate,
    };

    private static async Task<List<Target>> ReadTargetsAsync(SqlConnection central, Guid businessId, DateOnly? on, CancellationToken cancellationToken)
    {
        var result = new List<Target>();
        await using var command = new SqlCommand(
            """
            SELECT TargetID, ScopeType, ShiftKind, UserID, UserName, Metric, ItemID, ItemNumber, ItemName, TargetValue, StartDate, EndDate
            FROM dbo.SalesTargets
            WHERE BusinessID = @business AND IsActive = 1
              AND (@on IS NULL OR (StartDate <= @on AND EndDate >= @on))
            ORDER BY EndDate DESC, CreatedAt DESC;
            """,
            central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@on", SqlDbType.Date).Value = on is DateOnly day ? day.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new Target(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetDecimal(9),
                DateOnly.FromDateTime(reader.GetDateTime(10)),
                DateOnly.FromDateTime(reader.GetDateTime(11))));
        }

        return result;
    }

    private static async Task<HashSet<Guid>> SameBranchIdsAsync(SqlConnection central, Guid branchId, CancellationToken cancellationToken)
    {
        var result = new HashSet<Guid> { branchId };
        await using var command = new SqlCommand(
            """
            SELECT other.BranchID FROM dbo.Branches AS other
            INNER JOIN dbo.Branches AS mine ON mine.BranchID = @branch
            WHERE other.BusinessID = mine.BusinessID AND LTRIM(RTRIM(other.BranchName)) = LTRIM(RTRIM(mine.BranchName));
            """,
            central);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetGuid(0));
        }

        return result;
    }

    /// <summary>
    /// أحداث الفترة من المركز، لكل مقياس مطلوب فقط. الأوقات في المركز UTC وتُحوَّل لتوقيت المحل.
    /// العضوية: هوية عضوية نشطة أُنشئت في الفترة. تُنسب لبائع بيعة ذلك الزبون الأقرب وقتاً (±3 ساعات) وفرعها؛
    /// «تسجيل» إن أُنشئ الزبون خلال 24 ساعة قبلها، وإلا «ربط». بلا بيعة قريبة لا تُنسب لأحد.
    /// </summary>
    private async Task<List<TargetEvent>> LoadEventsAsync(
        SqlConnection central, Guid businessId, DateOnly from, DateOnly to, IReadOnlyCollection<Target> targets, CancellationToken cancellationToken)
    {
        var events = new List<TargetEvent>();
        if (targets.Count == 0) return events;
        var metrics = targets.Select(target => target.Metric).ToHashSet();
        var fromUtc = ToUtc(from.ToDateTime(TimeOnly.MinValue));
        var toUtc = ToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue));

        DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(Utc(utc), Zone);

        SqlCommand Command(string sql)
        {
            var command = new SqlCommand(sql, central) { CommandTimeout = 60 };
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@from", SqlDbType.DateTime2).Value = fromUtc;
            command.Parameters.Add("@to", SqlDbType.DateTime2).Value = toUtc;
            return command;
        }

        // كل بيعة مكتملة: لمجموع المبيعات، ولمعرفة من عمل في اليوم (الكل).
        await using (var command = Command(
            """
            SELECT BranchID, CashierUserID, CompletedAt, Total FROM dbo.Sales
            WHERE BusinessID = @business AND Status = N'Completed' AND CompletedAt >= @from AND CompletedAt < @to;
            """))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new TargetEvent("SalesTotal", reader.GetGuid(0), reader.GetGuid(1), Local(reader.GetDateTime(2)), reader.GetDecimal(3)));
            }
        }

        var numbers = targets.Where(target => target.Metric == "ItemQty" && !string.IsNullOrWhiteSpace(target.ItemNumber))
            .Select(target => target.ItemNumber!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
        if (numbers.Count > 0)
        {
            await using var command = Command(
                $"""
                 SELECT sale.BranchID, sale.CashierUserID, sale.CompletedAt, line.Quantity, line.ItemNumberSnapshot
                 FROM dbo.SaleItems AS line
                 INNER JOIN dbo.Sales AS sale ON sale.SaleID = line.SaleID
                 WHERE sale.BusinessID = @business AND sale.Status = N'Completed' AND sale.CompletedAt >= @from AND sale.CompletedAt < @to
                   AND line.ItemNumberSnapshot IN ({string.Join(", ", numbers.Select((_, index) => $"@n{index}"))});
                 """);
            for (var index = 0; index < numbers.Count; index++)
            {
                command.Parameters.Add($"@n{index}", SqlDbType.NVarChar, 100).Value = numbers[index];
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new TargetEvent("ItemQty", reader.GetGuid(0), reader.GetGuid(1), Local(reader.GetDateTime(2)), reader.GetDecimal(3), reader.GetString(4)));
            }
        }

        if (metrics.Contains("OfferCount") && await HasObjectAsync(central, "dbo.SaleOffers", cancellationToken))
        {
            await using var command = Command(
                """
                SELECT sale.BranchID, sale.CashierUserID, sale.CompletedAt, entry.OfferCount, entry.OfferID,
                       entry.RegularTotal - entry.DiscountTotal, entry.CostTotal
                FROM dbo.SaleOffers AS entry
                INNER JOIN dbo.Sales AS sale ON sale.SaleID = entry.SaleID
                WHERE sale.BusinessID = @business AND sale.Status = N'Completed' AND sale.CompletedAt >= @from AND sale.CompletedAt < @to;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sales = reader.GetDecimal(5);
                events.Add(new TargetEvent(
                    "OfferCount", reader.GetGuid(0), reader.GetGuid(1), Local(reader.GetDateTime(2)), reader.GetInt32(3),
                    OfferId: reader.GetGuid(4), Sales: sales, Profit: reader.IsDBNull(6) ? null : sales - reader.GetDecimal(6)));
            }
        }

        if (metrics.Contains("DrawerMatch"))
        {
            await using var command = Command(
                """
                SELECT BranchID, CountedByUserID, CountedAt FROM dbo.CashDrawerCounts
                WHERE BusinessID = @business AND IsFinal = 1 AND Status = N'Matched' AND CountedAt >= @from AND CountedAt < @to;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new TargetEvent("DrawerMatch", reader.GetGuid(0), reader.GetGuid(1), Local(reader.GetDateTime(2)), 1m));
            }
        }

        if (metrics.Contains("CustomerNotes"))
        {
            await using var command = Command(
                "SELECT BranchID, UserID, CreatedAt FROM dbo.CustomerFeedback WHERE BusinessID = @business AND CreatedAt >= @from AND CreatedAt < @to;");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new TargetEvent("CustomerNotes", reader.GetGuid(0), reader.GetGuid(1), Local(reader.GetDateTime(2)), 1m));
            }
        }

        if ((metrics.Contains("MemberLink") || metrics.Contains("MemberRegister"))
            && await HasObjectAsync(central, "dbo.CustomerMembershipIdentities", cancellationToken))
        {
            await using var command = Command(
                """
                WITH firsts AS (
                    SELECT identity_row.CustomerID, MIN(identity_row.CreatedAt) AS CreatedAt
                    FROM dbo.CustomerMembershipIdentities AS identity_row
                    WHERE identity_row.BusinessID = @business AND identity_row.Status = N'Active'
                      AND identity_row.CreatedAt >= @from AND identity_row.CreatedAt < @to
                    GROUP BY identity_row.CustomerID
                )
                SELECT near.BranchID, near.CashierUserID, firsts.CreatedAt,
                       CASE WHEN customer.CreatedAt >= DATEADD(HOUR, -24, firsts.CreatedAt) THEN 1 ELSE 0 END AS IsNew
                FROM firsts
                INNER JOIN dbo.Customers AS customer ON customer.CustomerID = firsts.CustomerID
                CROSS APPLY (
                    SELECT TOP (1) sale.BranchID, sale.CashierUserID
                    FROM dbo.Sales AS sale
                    WHERE sale.CustomerID = firsts.CustomerID AND sale.BusinessID = @business
                      AND sale.CreatedAt >= DATEADD(HOUR, -3, firsts.CreatedAt) AND sale.CreatedAt <= DATEADD(HOUR, 3, firsts.CreatedAt)
                    ORDER BY ABS(DATEDIFF(SECOND, sale.CreatedAt, firsts.CreatedAt))
                ) AS near;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var metric = reader.GetInt32(3) == 1 ? "MemberRegister" : "MemberLink";
                events.Add(new TargetEvent(metric, reader.GetGuid(0), reader.GetGuid(1), Local(reader.GetDateTime(2)), 1m));
            }
        }

        return events;
    }

    // ------------------------------------------------------------------ ملاحظات الزبائن وشكاواهم

    public async Task<object> CreateFeedbackAsync(PosDeviceContext actor, FeedbackRequest request, CancellationToken cancellationToken)
    {
        var kind = request.Kind == "Price" ? "Price" : request.Kind == "Quality" ? "Quality" : throw new InventoryException("اختر نوع الملاحظة: الجودة أو السعر.");
        var number = Clean(request.ItemNumber, 100);
        var name = Clean(request.ItemName, 500);
        if (number is null && name is null) throw new InventoryException("أدخل رقم الصنف أو اسمه.");
        decimal? price = null;
        string? issue = null;
        if (kind == "Price")
        {
            if (request.RequestedPrice is not decimal value || value < 0 || value > 1_000_000m) throw new InventoryException("أدخل السعر الذي يطلبه الزبون.");
            price = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        }
        else
        {
            issue = Clean(request.QualityIssue, 1000) ?? throw new InventoryException("اكتب مشكلة الجودة.");
        }

        var customerName = Clean(request.CustomerName, 300);
        var customerNumber = Clean(request.CustomerNumber, 50);

        await using var central = await RequireCentralAsync(cancellationToken);
        Guid? itemId = request.ItemId is Guid chosen && chosen != Guid.Empty ? chosen : null;
        if (itemId is null && number is not null)
        {
            await using var read = new SqlCommand("SELECT TOP (1) ItemID, ItemName FROM dbo.Items WHERE ItemNumber = @number;", central);
            read.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = number;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                itemId = reader.GetGuid(0);
                name ??= reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        string? branchName;
        await using (var read = new SqlCommand("SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch;", central))
        {
            read.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
            branchName = await read.ExecuteScalarAsync(cancellationToken) as string;
        }

        var id = Guid.NewGuid();
        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.CustomerFeedback
                (FeedbackID, BusinessID, BranchID, BranchName, StationID, UserID, UserName, Kind, ItemID, ItemNumber, ItemName,
                 RequestedPrice, QualityIssue, CustomerID, CustomerNumber, CustomerName)
            VALUES (@id, @business, @branch, @branchName, @station, @user, @userName, @kind, @item, @number, @name,
                    @price, @issue, @customer, @customerNumber, @customerName);
            """,
            central))
        {
            insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            insert.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            insert.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
            insert.Parameters.Add("@branchName", SqlDbType.NVarChar, 200).Value = (object?)branchName ?? DBNull.Value;
            insert.Parameters.Add("@station", SqlDbType.UniqueIdentifier).Value = actor.StationId;
            insert.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = actor.UserId;
            insert.Parameters.Add("@userName", SqlDbType.NVarChar, 200).Value = actor.DisplayName;
            insert.Parameters.Add("@kind", SqlDbType.NVarChar, 10).Value = kind;
            insert.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = (object?)itemId ?? DBNull.Value;
            insert.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = (object?)number ?? DBNull.Value;
            insert.Parameters.Add("@name", SqlDbType.NVarChar, 500).Value = (object?)name ?? DBNull.Value;
            var priceParameter = insert.Parameters.Add("@price", SqlDbType.Decimal);
            priceParameter.Precision = 19;
            priceParameter.Scale = 4;
            priceParameter.Value = (object?)price ?? DBNull.Value;
            insert.Parameters.Add("@issue", SqlDbType.NVarChar, 1000).Value = (object?)issue ?? DBNull.Value;
            insert.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = request.CustomerId is Guid customer && customer != Guid.Empty ? customer : DBNull.Value;
            insert.Parameters.Add("@customerNumber", SqlDbType.NVarChar, 50).Value = (object?)customerNumber ?? DBNull.Value;
            insert.Parameters.Add("@customerName", SqlDbType.NVarChar, 300).Value = (object?)customerName ?? DBNull.Value;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        logger.LogInformation("Customer feedback {Feedback} ({Kind}) saved by {User}.", id, kind, actor.UserId);
        return new { feedbackId = id };
    }

    /// <summary>المدير يرى كل الفروع، والمشرف فرعه (بالاسم).</summary>
    public async Task<object> ListFeedbackAsync(PosDeviceContext actor, bool allBranches, string? status, CancellationToken cancellationToken)
    {
        await using var central = await RequireCentralAsync(cancellationToken);
        var filter = status is "Open" or "Done" ? status : null;
        await using var command = new SqlCommand(
            """
            SELECT TOP (300) FeedbackID, BranchName, UserName, Kind, ItemNumber, ItemName, RequestedPrice, QualityIssue,
                   CustomerNumber, CustomerName, Status, ActionTaken, ActionByName, ActionAt, CreatedAt
            FROM dbo.CustomerFeedback AS feedback
            WHERE BusinessID = @business
              AND (@status IS NULL OR Status = @status)
              AND (@all = 1 OR LTRIM(RTRIM(ISNULL(feedback.BranchName, N''))) =
                   (SELECT LTRIM(RTRIM(mine.BranchName)) FROM dbo.Branches AS mine WHERE mine.BranchID = @branch))
            ORDER BY CASE WHEN Status = N'Open' THEN 0 ELSE 1 END, CreatedAt DESC;
            """,
            central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
        command.Parameters.Add("@status", SqlDbType.NVarChar, 10).Value = (object?)filter ?? DBNull.Value;
        command.Parameters.Add("@all", SqlDbType.Bit).Value = allBranches;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
        var rows = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new
            {
                feedbackId = reader.GetGuid(0),
                branchName = reader.IsDBNull(1) ? null : reader.GetString(1),
                userName = reader.IsDBNull(2) ? null : reader.GetString(2),
                kind = reader.GetString(3),
                itemNumber = reader.IsDBNull(4) ? null : reader.GetString(4),
                itemName = reader.IsDBNull(5) ? null : reader.GetString(5),
                requestedPrice = reader.IsDBNull(6) ? (decimal?)null : reader.GetDecimal(6),
                qualityIssue = reader.IsDBNull(7) ? null : reader.GetString(7),
                customerNumber = reader.IsDBNull(8) ? null : reader.GetString(8),
                customerName = reader.IsDBNull(9) ? null : reader.GetString(9),
                status = reader.GetString(10),
                actionTaken = reader.IsDBNull(11) ? null : reader.GetString(11),
                actionByName = reader.IsDBNull(12) ? null : reader.GetString(12),
                actionAt = reader.IsDBNull(13) ? (DateTime?)null : Utc(reader.GetDateTime(13)),
                createdAt = Utc(reader.GetDateTime(14)),
            });
        }

        return new { allBranches, rows };
    }

    public async Task<object> ResolveFeedbackAsync(PosDeviceContext actor, Guid feedbackId, string? action, bool allBranches, CancellationToken cancellationToken)
    {
        var text = Clean(action, 1000) ?? throw new InventoryException("اكتب الإجراء المنفذ.");
        await using (var central = await RequireCentralAsync(cancellationToken))
        {
            await using var update = new SqlCommand(
                """
                UPDATE dbo.CustomerFeedback
                SET Status = N'Done', ActionTaken = @action, ActionByName = @by, ActionAt = SYSUTCDATETIME()
                WHERE FeedbackID = @id AND BusinessID = @business
                  AND (@all = 1 OR LTRIM(RTRIM(ISNULL(BranchName, N''))) =
                       (SELECT LTRIM(RTRIM(mine.BranchName)) FROM dbo.Branches AS mine WHERE mine.BranchID = @branch));
                """,
                central);
            update.Parameters.Add("@action", SqlDbType.NVarChar, 1000).Value = text;
            update.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = actor.DisplayName;
            update.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = feedbackId;
            update.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            update.Parameters.Add("@all", SqlDbType.Bit).Value = allBranches;
            update.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 0) throw new InventoryException("الملاحظة غير موجودة.", StatusCodes.Status404NotFound);
        }

        return await ListFeedbackAsync(actor, allBranches, null, cancellationToken);
    }

    /// <summary>شارة الهيدر: عدد الشكاوى المفتوحة (جودة/سعر) وآخر وقت. بلا مركز: لا شارة ولا خطأ.</summary>
    public async Task<object> FeedbackAlertsAsync(PosDeviceContext actor, bool allBranches, CancellationToken cancellationToken)
    {
        var empty = new { available = false, open = 0, quality = 0, price = 0, latestAt = (DateTime?)null };
        SqlConnection? central;
        try
        {
            central = await inventory.OpenCentralAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return empty;
        }

        if (central is null) return empty;
        await using var lease = central;
        try
        {
            if (!await HasTablesAsync(central, cancellationToken)) return empty;
            await using var command = new SqlCommand(
                """
                SELECT COUNT(*), SUM(CASE WHEN Kind = N'Quality' THEN 1 ELSE 0 END), MAX(CreatedAt)
                FROM dbo.CustomerFeedback
                WHERE BusinessID = @business AND Status = N'Open'
                  AND (@all = 1 OR LTRIM(RTRIM(ISNULL(BranchName, N''))) =
                       (SELECT LTRIM(RTRIM(mine.BranchName)) FROM dbo.Branches AS mine WHERE mine.BranchID = @branch));
                """,
                central);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            command.Parameters.Add("@all", SqlDbType.Bit).Value = allBranches;
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var open = reader.GetInt32(0);
            var quality = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            return new
            {
                available = true,
                open,
                quality,
                price = open - quality,
                latestAt = reader.IsDBNull(2) ? (DateTime?)null : Utc(reader.GetDateTime(2)),
            };
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Customer feedback alerts were not read from central.");
            return empty;
        }
    }

    // ------------------------------------------------------------------ مساعدات

    private static string? Clean(string? text, int max)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        return value.Length > max ? value[..max] : value;
    }

    private static async Task<TimeSpan> EveningStartAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT EveningShiftStart FROM dbo.SalesTargetSettings WHERE BusinessID = @business;", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        return NormalizeEveningStart(await command.ExecuteScalarAsync(cancellationToken) as string);
    }

    private async Task<SqlConnection> RequireCentralAsync(CancellationToken cancellationToken)
    {
        var central = await inventory.OpenCentralAsync(cancellationToken)
            ?? throw new InventoryException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        if (!await HasTablesAsync(central, cancellationToken))
        {
            await central.DisposeAsync();
            throw new InventoryException(MigrationMissing, StatusCodes.Status503ServiceUnavailable);
        }

        return central;
    }

    private static Task<bool> HasTablesAsync(SqlConnection central, CancellationToken cancellationToken) =>
        HasObjectAsync(central, "dbo.CustomerFeedback", cancellationToken);

    private static async Task<bool> HasObjectAsync(SqlConnection central, string name, CancellationToken cancellationToken)
    {
        await using var check = new SqlCommand("SELECT CASE WHEN OBJECT_ID(@name, N'U') IS NULL THEN 0 ELSE 1 END;", central);
        check.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = name;
        return Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) == 1;
    }
}
