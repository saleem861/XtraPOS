using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Diagnostics;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «مؤشر النمو اليومي والوردية» على شاشة البيع. مبيعات الفرع كله (كل نقاطه) من المركز، ومعها أرشيف مبيعات
/// النظام القديم (الواجهة dbo.LegacySalesForGrowth إن وُجدت). إن لم يتصل المركز تُقرأ قاعدة الفرع وحدها.
/// المعادلة والتقويم وبداية الوردية المسائية من «القيم الأولية» (يرسلها جهاز البيع).
/// </summary>
public static class SalesGrowthEndpoints
{
    public const string LegacyView = "dbo.LegacySalesForGrowth";

    public static void MapSalesGrowthEndpoints(this WebApplication app)
    {
        app.MapGet("/api/pos/sales-growth", GrowthAsync);
    }

    private static async Task<IResult> GrowthAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        SqlConnectionFactory connections,
        string? formula,
        string? calendar,
        string? shiftStart,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.PosSell, cancellationToken)) return Results.Forbid();
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (actor is null) return Results.Unauthorized();

        var chosen = SalesGrowthRules.NormalizeFormula(formula);
        var chosenCalendar = SalesGrowthRules.NormalizeCalendar(calendar);
        var zone = SalesInquiryEndpoints.BusinessZone();
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
        var today = DateOnly.FromDateTime(now);
        var time = now.TimeOfDay;
        var shift = SalesGrowthRules.ShiftAt(time, SalesGrowthRules.NormalizeShiftStart(shiftStart));
        var dates = SalesGrowthRules.BaselineDates(today, chosen, chosenCalendar);

        GrowthDaySales? localToday = null;
        IReadOnlyList<GrowthDaySales>? centralDays = null;
        try
        {
            var localString = connections.TryCreateBranchConnectionString();
            if (localString is not null)
            {
                await using var local = new SqlConnection(localString);
                await local.OpenAsync(cancellationToken);
                localToday = (await ReadAsync(local, actor.BranchId, [today], time, shift, zone, cancellationToken))[0];
            }
        }
        catch (SqlException exception)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "sales-growth", exception.Number + " " + exception.Message);
        }

        var source = "local";
        await using (var central = await OpenCentralAsync(http, cancellationToken))
        {
            if (central is not null)
            {
                try
                {
                    centralDays = await ReadAsync(central, actor.BranchId, [today, .. dates], time, shift, zone, cancellationToken);
                    source = "central";
                }
                catch (SqlException exception)
                {
                    DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "sales-growth", exception.Number + " " + exception.Message);
                }
            }
        }

        IReadOnlyList<GrowthDaySales> baseline;
        GrowthDaySales todaySales;
        if (centralDays is not null)
        {
            // مبيعات المركز تشمل النقاط التابعة، ومبيعات الفرع أحدث إن تأخر الترحيل: يؤخذ الأكبر.
            var centralToday = centralDays[0];
            todaySales = localToday is null ? centralToday : new GrowthDaySales(
                today,
                Math.Max(centralToday.Full, localToday.Full),
                Math.Max(centralToday.SoFar, localToday.SoFar),
                Math.Max(centralToday.ShiftFull, localToday.ShiftFull),
                Math.Max(centralToday.ShiftSoFar, localToday.ShiftSoFar));
            baseline = centralDays.Skip(1).ToList();
        }
        else
        {
            var localString = connections.TryCreateBranchConnectionString();
            if (localString is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            try
            {
                await using var local = new SqlConnection(localString);
                await local.OpenAsync(cancellationToken);
                var days = await ReadAsync(local, actor.BranchId, [today, .. dates], time, shift, zone, cancellationToken);
                todaySales = days[0];
                baseline = days.Skip(1).ToList();
            }
            catch (SqlException exception)
            {
                DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "sales-growth", exception.Number + " " + exception.Message);
                return Results.Json(new { message = "تعذر قراءة مؤشر النمو." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }

        return Results.Ok(new
        {
            formula = chosen,
            calendar = chosenCalendar,
            basis = SalesGrowthRules.Describe(chosen, chosenCalendar),
            source,
            asOf = now.ToString("HH:mm"),
            day = SalesGrowthRules.DayGauge(todaySales.SoFar, baseline),
            shift = SalesGrowthRules.ShiftGauge(shift.Label, todaySales.ShiftSoFar, baseline),
        });
    }

    /// <summary>مبيعات الفرع لكل يوم من الأيام المطلوبة (اليوم كله، وحتى نفس الساعة، والوردية).</summary>
    internal static async Task<IReadOnlyList<GrowthDaySales>> ReadAsync(
        SqlConnection connection,
        Guid branchId,
        IReadOnlyList<DateOnly> dates,
        TimeSpan time,
        GrowthShift shift,
        TimeZoneInfo zone,
        CancellationToken cancellationToken)
    {
        var legacy = await HasLegacyViewAsync(connection, cancellationToken);
        var result = new List<GrowthDaySales>(dates.Count);
        foreach (var date in dates)
        {
            var sales = await ReadSalesAsync(connection, branchId, date, time, shift, zone, cancellationToken);
            if (legacy)
            {
                var old = await ReadLegacyAsync(connection, branchId, date, time, shift, cancellationToken);
                sales = new GrowthDaySales(date, sales.Full + old.Full, sales.SoFar + old.SoFar, sales.ShiftFull + old.ShiftFull, sales.ShiftSoFar + old.ShiftSoFar);
            }

            result.Add(sales);
        }

        return result;
    }

    private static DateTime Utc(DateOnly date, TimeSpan time, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue).Add(time), DateTimeKind.Unspecified);
        try
        {
            return TimeZoneInfo.ConvertTimeToUtc(local, zone);
        }
        catch (ArgumentException)
        {
            // وقت غير موجود عند تقديم الساعة: تُزاح ساعة.
            return TimeZoneInfo.ConvertTimeToUtc(local.AddHours(1), zone);
        }
    }

    private static async Task<GrowthDaySales> ReadSalesAsync(
        SqlConnection connection, Guid branchId, DateOnly date, TimeSpan time, GrowthShift shift, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var start = Utc(date, TimeSpan.Zero, zone);
        var end = Utc(date.AddDays(1), TimeSpan.Zero, zone);
        var cut = Utc(date, time, zone);
        var shiftFrom = Utc(date, shift.From, zone);
        var shiftTo = shift.To >= TimeSpan.FromHours(24) ? end : Utc(date, shift.To, zone);
        var shiftCut = cut < shiftTo ? cut : shiftTo;
        const string sql = """
            SELECT
                COALESCE(SUM(Total), 0),
                COALESCE(SUM(CASE WHEN CompletedAt < @cut THEN Total END), 0),
                COALESCE(SUM(CASE WHEN CompletedAt >= @shiftFrom AND CompletedAt < @shiftTo THEN Total END), 0),
                COALESCE(SUM(CASE WHEN CompletedAt >= @shiftFrom AND CompletedAt < @shiftCut THEN Total END), 0)
            FROM dbo.Sales
            WHERE BranchID = @branch AND Status = N'Completed'
              AND CreatedAt >= DATEADD(day, -1, @start) AND CreatedAt < DATEADD(day, 1, @end)
              AND CompletedAt >= @start AND CompletedAt < @end;
            """;
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@start", SqlDbType.DateTime2).Value = start;
        command.Parameters.Add("@end", SqlDbType.DateTime2).Value = end;
        command.Parameters.Add("@cut", SqlDbType.DateTime2).Value = cut;
        command.Parameters.Add("@shiftFrom", SqlDbType.DateTime2).Value = shiftFrom;
        command.Parameters.Add("@shiftTo", SqlDbType.DateTime2).Value = shiftTo;
        command.Parameters.Add("@shiftCut", SqlDbType.DateTime2).Value = shiftCut;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new GrowthDaySales(date, reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3));
    }

    private static async Task<GrowthDaySales> ReadLegacyAsync(
        SqlConnection connection, Guid branchId, DateOnly date, TimeSpan time, GrowthShift shift, CancellationToken cancellationToken)
    {
        var toEnd = shift.To >= TimeSpan.FromHours(24);
        var shiftCut = time < shift.To ? time : shift.To;
        var sql = $"""
            SELECT
                COALESCE(SUM(CAST(Total AS decimal(19, 4))), 0),
                COALESCE(SUM(CASE WHEN SaleTime < @cut THEN CAST(Total AS decimal(19, 4)) END), 0),
                COALESCE(SUM(CASE WHEN SaleTime >= @shiftFrom AND (@toEnd = 1 OR SaleTime < @shiftTo) THEN CAST(Total AS decimal(19, 4)) END), 0),
                COALESCE(SUM(CASE WHEN SaleTime >= @shiftFrom AND SaleTime < @shiftCut THEN CAST(Total AS decimal(19, 4)) END), 0)
            FROM {LegacyView}
            WHERE BranchID = @branch AND SaleDate = @date;
            """;
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@date", SqlDbType.Date).Value = date.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@cut", SqlDbType.Time).Value = Clip(time);
        command.Parameters.Add("@shiftFrom", SqlDbType.Time).Value = Clip(shift.From);
        command.Parameters.Add("@shiftTo", SqlDbType.Time).Value = Clip(shift.To);
        command.Parameters.Add("@shiftCut", SqlDbType.Time).Value = Clip(shiftCut);
        command.Parameters.Add("@toEnd", SqlDbType.Bit).Value = toEnd;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new GrowthDaySales(date, reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3));
    }

    /// <summary>عمود time لا يقبل 24:00: آخر ثانية في اليوم.</summary>
    private static TimeSpan Clip(TimeSpan value) => value >= TimeSpan.FromHours(24) ? new TimeSpan(23, 59, 59) : value;

    private static async Task<bool> HasLegacyViewAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"SELECT CASE WHEN OBJECT_ID(N'{LegacyView}') IS NULL THEN 0 ELSE 1 END;", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<SqlConnection?> OpenCentralAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        try
        {
            var settings = await http.RequestServices.GetRequiredService<SyncEndpointStore>().ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
            if (settings is null) return null;
            var connection = new SqlConnection(settings.BuildConnectionString(settings.DatabaseName));
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
