using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Diagnostics;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Endpoints;

public static class SalesInquiryEndpoints
{
    private const int PageSize = 50;
    private const int ExportCap = 5000;

    public static void MapSalesInquiryEndpoints(this WebApplication app)
    {
        app.MapGet("/api/pos/sales-inquiry", InquiryAsync);
        app.MapGet("/api/pos/sales-inquiry/export", ExportAsync);
        app.MapGet("/api/pos/sales-inquiry/{saleId:guid}", DocumentAsync);
    }

    private static async Task<IResult> InquiryAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        SqlConnectionFactory connections,
        bool? sumsOnly,
        bool? useDate,
        string? dateFrom,
        string? dateTo,
        bool? useTime,
        string? timeFrom,
        string? timeTo,
        bool? useStation,
        int? stationNumber,
        bool? useItem,
        bool? matchItem,
        string? itemNumber,
        bool? useName,
        string? itemName,
        bool? useUser,
        string? userId,
        bool? useCustomer,
        string? customerNumber,
        bool? useCustomerName,
        string? customerName,
        bool? useSaleNumber,
        string? saleNumber,
        bool? useBranch,
        string? branchName,
        string? branchCode,
        bool? useClass,
        string? classifications,
        bool? modifiedOnly,
        int? skip,
        int? take,
        string? sortBy,
        bool? sortDescending,
        CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(http, auth, permissions, cancellationToken);
        if (actor.Error is not null) return actor.Error;
        var connectionString = connections.TryCreateBranchConnectionString();
        if (connectionString is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        var seeEarns = CanSeeEarns(actor.User!);
        var sort = SalesInquirySort.Parse(sortBy, sortDescending, seeEarns);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var options = await SafeOptionsAsync(http, connection, actor.Context!.BusinessId, cancellationToken);
        var optionPayload = OptionsPayload(options);
        var deviceRow = await LocalBranchAsync(connection, actor.Context.BranchId, cancellationToken);
        if (ReversedDates(useDate, dateFrom, dateTo))
        {
            return Results.Json(new { message = "تاريخ البداية أكبر من تاريخ النهاية." }, statusCode: StatusCodes.Status400BadRequest);
        }

        // قرار المالك 14 ديسمبر 2026: عند تحديد فرع تُجلب البيانات من المركز أولاً. إن فشل المركز وكان الفرع المختار
        // هو فرع هذا الجهاز تُقرأ من قاعدة الفرع؛ لفرع آخر تظهر رسالة «غير متاحة».
        // الفرع يُحدَّد برمزه لا باسمه، حتى لا يفرغ البحث إن اختلف اسم الفرع بين قاعدة الجهاز والمركز (مثلاً بعد تغيير الأسماء).
        var branchSelected = SalesInquiryLocal.ReadsCentralFirst(useBranch, branchName);
        var selectedCode = branchSelected ? await SelectedBranchCodeAsync(connection, actor.Context.BusinessId, options, branchName, branchCode, cancellationToken) : "";
        var otherBranch = branchSelected && !SalesInquiryLocal.IsDeviceBranch(deviceRow.Name, deviceRow.Code, branchName, selectedCode);
        if (branchSelected)
        {
            var central = await OpenCentralAsync(http, cancellationToken);
            if (central is not null)
            {
                await using (central)
                {
                    try
                    {
                        return await InquiryResultAsync(central, actor.Context!, seeEarns, optionPayload, sumsOnly, skip, take, sort, useDate, dateFrom, dateTo, useTime, timeFrom, timeTo, useStation, stationNumber, useItem, matchItem, itemNumber, useName, itemName, useUser, userId, useCustomer, customerNumber, useCustomerName, customerName, useSaleNumber, saleNumber, useClass, classifications, modifiedOnly, true, branchName, selectedCode, cancellationToken);
                    }
                    catch (SqlException exception) when (!otherBranch)
                    {
                        http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("SalesInquiry")
                            .LogWarning(exception, "Central sales inquiry failed; reading the device branch database.");
                    }
                }
            }

            if (otherBranch)
            {
                return Results.Ok(new InquiryResponse
                {
                    total = 0,
                    salesTotal = 0m,
                    seeEarns = seeEarns,
                    unavailable = true,
                    message = "بيانات الفرع المحدد غير متاحة من نقطة البيع الحالية.",
                    lines = [],
                    options = optionPayload,
                });
            }
        }

        try
        {
            return await InquiryResultAsync(connection, actor.Context!, seeEarns, optionPayload, sumsOnly, skip, take, sort, useDate, dateFrom, dateTo, useTime, timeFrom, timeTo, useStation, stationNumber, useItem, matchItem, itemNumber, useName, itemName, useUser, userId, useCustomer, customerNumber, useCustomerName, customerName, useSaleNumber, saleNumber, useClass, classifications, modifiedOnly, false, null, null, cancellationToken);
        }
        catch (SqlException exception)
        {
            return ReadFailure(http, exception);
        }
    }

    /// <summary>نتيجة البحث من قاعدة واحدة (الفرع أو المركز). عامة ليختبرها SalesInquirySortTests على قاعدة حقيقية.</summary>
    public static async Task<IResult> InquiryResultAsync(
        SqlConnection connection,
        PosDeviceContext context,
        bool seeEarns,
        object optionPayload,
        bool? sumsOnly,
        int? skip,
        int? take,
        SalesInquirySort? sort,
        bool? useDate, string? dateFrom, string? dateTo,
        bool? useTime, string? timeFrom, string? timeTo,
        bool? useStation, int? stationNumber,
        bool? useItem, bool? matchItem, string? itemNumber,
        bool? useName, string? itemName,
        bool? useUser, string? userId,
        bool? useCustomer, string? customerNumber,
        bool? useCustomerName, string? customerName,
        bool? useSaleNumber, string? saleNumber,
        bool? useClass, string? classifications,
        bool? modifiedOnly,
        bool centralScope,
        string? selectedBranch,
        string? selectedCode,
        CancellationToken cancellationToken)
    {
        var shape = await LoadShapeAsync(connection, cancellationToken);
        var filter = BuildFilter(context, BusinessZone(), useDate, dateFrom, dateTo, useTime, timeFrom, timeTo, useStation, stationNumber, useItem, matchItem, itemNumber, useName, itemName, useUser, userId, useCustomer, customerNumber, useCustomerName, customerName, useSaleNumber, saleNumber, useClass, classifications, modifiedOnly, shape.PriceOverride, centralScope, selectedBranch, selectedCode);
        var (total, salesTotal, earnTotal, oldestNew) = await SummariesAsync(connection, filter, seeEarns, shape, cancellationToken);
        var pageSkip = Math.Max(0, skip ?? 0);
        var pageTake = Math.Clamp(take ?? PageSize, 1, PageSize);

        // مبيعات النظام القديم (أرشيف المركز) للفرع المحدد، وبلا تحديد لفرع الجهاز المرتبط بالمركز، بالفلاتر نفسها.
        // قاعدة الجهاز المستقل ليس فيها أرشيف، فلا يتغير عرضها.
        (string Where, List<SqlParameter> Parameters)? legacyFilter = null;
        var legacyTotal = 0;
        if (await LegacyArchiveExistsAsync(connection, cancellationToken))
        {
            var legacyWhere = LegacySalesInquiry.Build(LegacyCriteria(context, useDate, dateFrom, dateTo, useTime, timeFrom, timeTo, useStation, stationNumber, useItem, matchItem, itemNumber, useName, itemName, useUser, userId, useCustomer, customerNumber, useCustomerName, customerName, useSaleNumber, saleNumber, useClass, classifications, modifiedOnly, centralScope, selectedBranch, selectedCode));
            try
            {
                var (count, sales, earn, newestLegacy) = await LegacySummariesAsync(connection, legacyWhere, seeEarns, cancellationToken);
                if (LegacySalesInquiry.Overlaps(oldestNew, newestLegacy)) sort ??= SalesInquirySort.Newest;
                legacyFilter = legacyWhere;
                legacyTotal = count;
                salesTotal += sales;
                if (seeEarns && earn is decimal legacyEarn) earnTotal = (earnTotal ?? 0m) + legacyEarn;
            }
            catch (SqlException)
            {
                // الأرشيف القديم لا يوقف عرض مبيعات VellPOS.
            }
        }

        List<InquiryLine> lines;
        if (sumsOnly == true)
        {
            lines = [];
        }
        else if (sort is not null)
        {
            // الترتيب على كل النتائج معاً (VellPOS والأرشيف القديم)، لا على الصفحة الظاهرة وحدها.
            lines = await SortedLinesAsync(connection, filter, legacyTotal > 0 ? legacyFilter : null, sort, seeEarns, shape, pageSkip, pageTake, cancellationToken);
        }
        else
        {
            var (newSkip, newTake, legacySkip, legacyTake) = LegacySalesInquiry.SplitPage(total, pageSkip, pageTake);
            lines = newTake > 0 ? await LinesAsync(connection, filter, seeEarns, shape, newSkip, newTake, cancellationToken) : [];
            if (legacyFilter is { } legacyPage && legacyTake > 0 && legacyTotal > 0)
            {
                try
                {
                    lines.AddRange(await LegacyLinesAsync(connection, legacyPage, seeEarns, legacySkip, legacyTake, cancellationToken));
                }
                catch (SqlException)
                {
                    // كما في المجاميع: تبقى مبيعات VellPOS ظاهرة.
                }
            }
        }

        total += legacyTotal;
        return Results.Ok(new InquiryResponse
        {
            total = total,
            salesTotal = salesTotal,
            earnTotal = seeEarns ? earnTotal : null,
            seeEarns = seeEarns,
            origin = centralScope ? "central" : "local",
            lines = lines,
            options = optionPayload,
        });
    }

    private static async Task<IResult> ExportAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        SqlConnectionFactory connections,
        bool? useDate,
        string? dateFrom,
        string? dateTo,
        bool? useTime,
        string? timeFrom,
        string? timeTo,
        bool? useStation,
        int? stationNumber,
        bool? useItem,
        bool? matchItem,
        string? itemNumber,
        bool? useName,
        string? itemName,
        bool? useUser,
        string? userId,
        bool? useCustomer,
        string? customerNumber,
        bool? useCustomerName,
        string? customerName,
        bool? useSaleNumber,
        string? saleNumber,
        bool? useBranch,
        string? branchName,
        string? branchCode,
        bool? useClass,
        string? classifications,
        bool? modifiedOnly,
        string? sortBy,
        bool? sortDescending,
        CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(http, auth, permissions, cancellationToken);
        if (actor.Error is not null) return actor.Error;
        var connectionString = connections.TryCreateBranchConnectionString();
        if (connectionString is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (ReversedDates(useDate, dateFrom, dateTo))
        {
            return Results.Json(new { message = "تاريخ البداية أكبر من تاريخ النهاية." }, statusCode: StatusCodes.Status400BadRequest);
        }

        var seeEarns = CanSeeEarns(actor.User!);
        var sort = SalesInquirySort.Parse(sortBy, sortDescending, seeEarns);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var options = await SafeOptionsAsync(http, connection, actor.Context!.BusinessId, cancellationToken);
        var deviceBranchRow = await LocalBranchAsync(connection, actor.Context.BranchId, cancellationToken);
        var deviceBranch = deviceBranchRow.Name;
        var exportCode = useBranch == true ? await SelectedBranchCodeAsync(connection, actor.Context.BusinessId, options, branchName, branchCode, cancellationToken) : "";
        // فرع آخر يُصدَّر من المركز (كما في العرض)، ومنه يقرأ الجهاز التابع المرتبط بالمركز.
        SqlConnection? exportCentral = null;
        if (useBranch == true && !SalesInquiryLocal.IsDeviceBranch(deviceBranch, deviceBranchRow.Code, branchName, exportCode))
        {
            exportCentral = await OpenCentralAsync(http, cancellationToken);
            if (exportCentral is null)
            {
                return Results.Json(new { message = "بيانات الفرع المحدد غير متاحة من نقطة البيع الحالية." }, statusCode: StatusCodes.Status400BadRequest);
            }
        }

        Filter filter;
        int total;
        List<InquiryLine> lines;
        try
        {
            var source = exportCentral ?? connection;
            var centralScope = exportCentral is not null;
            var shape = await LoadShapeAsync(source, cancellationToken);
            filter = BuildFilter(actor.Context!, BusinessZone(), useDate, dateFrom, dateTo, useTime, timeFrom, timeTo, useStation, stationNumber, useItem, matchItem, itemNumber, useName, itemName, useUser, userId, useCustomer, customerNumber, useCustomerName, customerName, useSaleNumber, saleNumber, useClass, classifications, modifiedOnly, shape.PriceOverride, centralScope, centralScope ? branchName : null, centralScope ? exportCode : null);
            (total, _, _, _) = await SummariesAsync(source, filter, false, shape, cancellationToken);
            // الملف يطابق الشاشة: مبيعات النظام القديم معها إن كان المصدر هو المركز.
            (string Where, List<SqlParameter> Parameters)? legacyFilter = null;
            if (await LegacyArchiveExistsAsync(source, cancellationToken))
            {
                var legacyWhere = LegacySalesInquiry.Build(LegacyCriteria(actor.Context!, useDate, dateFrom, dateTo, useTime, timeFrom, timeTo, useStation, stationNumber, useItem, matchItem, itemNumber, useName, itemName, useUser, userId, useCustomer, customerNumber, useCustomerName, customerName, useSaleNumber, saleNumber, useClass, classifications, modifiedOnly, centralScope, centralScope ? branchName : null, centralScope ? exportCode : null));
                var (legacyCount, _, _, _) = await LegacySummariesAsync(source, legacyWhere, false, cancellationToken);
                if (legacyCount > 0)
                {
                    legacyFilter = legacyWhere;
                    total += legacyCount;
                    sort ??= SalesInquirySort.Newest;
                }
            }

            lines = sort is null
                ? await LinesAsync(source, filter, seeEarns, shape, 0, ExportCap, cancellationToken)
                : await SortedLinesAsync(source, filter, legacyFilter, sort, seeEarns, shape, 0, ExportCap, cancellationToken);
        }
        catch (SqlException exception)
        {
            return ReadFailure(http, exception);
        }
        finally
        {
            if (exportCentral is not null) await exportCentral.DisposeAsync();
        }
        var truncated = total > lines.Count;
        var branchLabel = exportCentral is not null ? (branchName ?? "") : deviceBranch ?? "";
        var when = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, BusinessZone()).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var range = useDate == true ? $"{dateFrom} → {dateTo}" : "بدون تاريخ";
        var headers = new List<string> { "رقم الطلبية", "رقم الصنف", "اسم الصنف", "الكمية", "السعر الأصلي", "سعر الزبون", "السعر المنفذ" };
        if (seeEarns) headers.Add("تكلفة الوحدة");
        if (seeEarns) headers.Add("ربح الوحدة");
        headers.Add("الإجمالي");
        if (seeEarns) headers.AddRange(["تكلفة الكمية", "ربح الكمية"]);
        headers.AddRange(["التاريخ", "الوقت", "رقم الزبون", "اسم الزبون", "النقطة", "الموظف", "تم التعديل"]);
        var rows = lines.Select(line =>
        {
            var cells = new List<string>
            {
                line.saleNumber.ToString(CultureInfo.InvariantCulture),
                line.itemNumber,
                line.itemName,
                line.quantity.ToString(CultureInfo.InvariantCulture),
                line.originalPrice.ToString(CultureInfo.InvariantCulture),
                line.customerPrice.ToString(CultureInfo.InvariantCulture),
                line.executedPrice.ToString(CultureInfo.InvariantCulture),
            };
            if (seeEarns) cells.Add(line.unitCost?.ToString(CultureInfo.InvariantCulture) ?? "");
            if (seeEarns) cells.Add(line.unitProfit?.ToString(CultureInfo.InvariantCulture) ?? "");
            cells.Add(line.total.ToString(CultureInfo.InvariantCulture));
            if (seeEarns)
            {
                cells.Add(line.cost?.ToString(CultureInfo.InvariantCulture) ?? "");
                cells.Add(line.earn?.ToString(CultureInfo.InvariantCulture) ?? "");
            }

            var local = line.completedAt is DateTime completed ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(completed, DateTimeKind.Utc), BusinessZone()) : (DateTime?)null;
            cells.Add(local?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "");
            cells.Add(local?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "");
            cells.Add(line.customerNumber ?? "");
            cells.Add(line.customerName ?? "");
            cells.Add(line.stationNumber.ToString(CultureInfo.InvariantCulture));
            cells.Add(line.cashier);
            cells.Add(line.modified ? "نعم" : "لا");
            return (IReadOnlyList<string>)cells;
        }).ToList();
        var meta = new List<string>
        {
            "مراجعة المبيعات",
            "نطاق التاريخ: " + range,
            "الفرع: " + branchLabel,
            "وقت الإنشاء: " + when,
            "عدد النتائج: " + total.ToString(CultureInfo.InvariantCulture),
            truncated ? "تم الاقتطاع بعد " + ExportCap.ToString(CultureInfo.InvariantCulture) + " سطراً." : "التصدير كامل.",
        };
        var bytes = Workbook(meta, headers, rows);
        var fileName = SalesInquiryLocal.ExportFileName(branchLabel, exportCentral is not null ? exportCode : deviceBranchRow.Code);
        http.Response.Headers["X-Export-Truncated"] = truncated ? "true" : "false";
        http.Response.Headers["X-Export-Total"] = total.ToString(CultureInfo.InvariantCulture);
        http.Response.Headers["X-Export-File-Name"] = Uri.EscapeDataString(fileName);
        return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
    }

    private static async Task<IResult> DocumentAsync(Guid saleId, bool? central, HttpContext http, AuthService auth, PermissionService permissions, SqlConnectionFactory connections, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(http, auth, permissions, cancellationToken);
        if (actor.Error is not null) return actor.Error;
        SqlConnection? opened = null;
        if (central == true)
        {
            opened = await OpenCentralAsync(http, cancellationToken);
            if (opened is null) return Results.Json(new { message = "تعذر قراءة الطلبية من المركز." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        else
        {
            var connectionString = connections.TryCreateBranchConnectionString();
            if (connectionString is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            opened = new SqlConnection(connectionString);
            await opened.OpenAsync(cancellationToken);
        }

        await using var connection = opened;
        if (LegacySalesInquiry.LegacyInvoiceId(saleId) is long legacyInvoice)
        {
            // بيعة من النظام القديم: تُفتح كأي طلبية.
            var legacyDocument = await LegacyArchiveExistsAsync(connection, cancellationToken)
                ? await XtraPOS.Api.Customers.CustomerPurchasesService.ReadLegacyInvoiceAsync(connection, actor.Context!.BusinessId, legacyInvoice, cancellationToken)
                : null;
            return legacyDocument is null ? Results.NotFound(new { message = "الطلبية غير موجودة." }) : Results.Ok(legacyDocument);
        }

        await using var header = new SqlCommand(
            """
            SELECT sale.SaleNumber, customer.CustomerNumber, customer.Name, branch.BranchName, station.StationNumber,
                   cashier.DisplayName, sale.CompletedAt, sale.Subtotal, sale.DiscountTotal, sale.Total
            FROM dbo.Sales AS sale
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = sale.BranchID
            INNER JOIN dbo.POSStations AS station ON station.StationID = sale.POSStationID
            INNER JOIN dbo.Users AS cashier ON cashier.UserID = sale.CashierUserID
            LEFT JOIN dbo.Customers AS customer ON customer.CustomerID = sale.CustomerID
            WHERE sale.SaleID = @sale AND sale.BusinessID = @business AND sale.Status = N'Completed'
              AND (@central = 1 OR sale.BranchID = @branch);
            """, connection);
        header.Parameters.Add("@sale", SqlDbType.UniqueIdentifier).Value = saleId;
        header.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.Context!.BranchId;
        header.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.Context.BusinessId;
        header.Parameters.Add("@central", SqlDbType.Bit).Value = central == true;
        await using var reader = await header.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound(new { message = "الطلبية غير موجودة." });
        var body = new
        {
            saleNumber = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
            customerNumber = reader.IsDBNull(1) ? null : reader.GetString(1),
            customerName = reader.IsDBNull(2) ? "زبون عادي" : reader.GetString(2),
            branchName = reader.GetString(3),
            posNumber = reader.GetInt32(4),
            cashier = reader.GetString(5),
            when = reader.IsDBNull(6) ? (DateTime?)null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc),
            subtotal = reader.GetDecimal(7),
            discount = reader.GetDecimal(8),
            total = reader.GetDecimal(9),
        };
        await reader.CloseAsync();
        var lines = new List<object>();
        await using var lineCommand = new SqlCommand(
            """
            SELECT LineNumber, ItemNameSnapshot, Quantity, UnitPrice, LineTotal, ItemNumberSnapshot
            FROM dbo.SaleItems WHERE SaleID = @sale ORDER BY LineNumber;
            """, connection);
        lineCommand.Parameters.Add("@sale", SqlDbType.UniqueIdentifier).Value = saleId;
        await using var lineReader = await lineCommand.ExecuteReaderAsync(cancellationToken);
        while (await lineReader.ReadAsync(cancellationToken))
        {
            lines.Add(new { number = lineReader.GetInt32(0), name = lineReader.GetString(1), quantity = lineReader.GetDecimal(2), unitPrice = lineReader.GetDecimal(3), total = lineReader.GetDecimal(4), itemNumber = lineReader.IsDBNull(5) ? null : lineReader.GetString(5) });
        }

        return Results.Ok(new { body.saleNumber, body.customerNumber, body.customerName, body.branchName, body.posNumber, body.cashier, body.when, body.subtotal, body.discount, body.total, lines });
    }

    /// <summary>
    /// «تقرير الربح والخسارة»: مبيعات وربح كل فرع في الفترة (أيام محلية) بنفس قاعدة الربح في «المبيعات».
    /// Earn وCostedSales للأسطر التي لها تكلفة فقط.
    /// </summary>
    internal static async Task<List<BranchSales>> BranchSalesAsync(SqlConnection connection, Guid businessId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var shape = await LoadShapeAsync(connection, cancellationToken);
        var cost = CostOf(shape);
        var earn = shape.LineProfit
            ? "COALESCE(line.LineProfitSnapshot, CASE WHEN " + cost + " IS NULL THEN NULL ELSE line.LineTotal - " + cost + " END)"
            : "CASE WHEN " + cost + " IS NULL THEN NULL ELSE line.LineTotal - " + cost + " END";
        var (start, end) = SalesInquiryLocal.LocalDayBounds(from, to, BusinessZone());
        var sql = "SELECT sale.BranchID, COUNT(DISTINCT sale.SaleID), COALESCE(SUM(line.LineTotal), 0), "
            + "COALESCE(SUM(CASE WHEN (" + earn + ") IS NULL THEN 0 ELSE line.LineTotal END), 0), COALESCE(SUM(" + earn + "), 0) "
            + Source(shape)
            + " sale.Status = N'Completed' AND sale.BusinessID = @business AND sale.CompletedAt >= @fromUtc AND sale.CompletedAt < @toUtc"
            + " GROUP BY sale.BranchID;";
        var totals = new Dictionary<Guid, (int Count, decimal Sales, decimal Costed, decimal Earn)>();
        await using (var command = new SqlCommand(sql, connection))
        {
            command.CommandTimeout = 120;
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@fromUtc", SqlDbType.DateTime2).Value = start;
            command.Parameters.Add("@toUtc", SqlDbType.DateTime2).Value = end;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                totals[reader.GetGuid(0)] = (reader.GetInt32(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4));
            }
        }

        // مبيعات النظام القديم (أرشيف المركز): تواريخها محلية، وتكلفتها وربحها محفوظان مع كل فاتورة.
        if (await LegacyArchiveExistsAsync(connection, cancellationToken))
        {
            await using var legacy = new SqlCommand(LegacySalesInquiry.BranchTotalsSql, connection) { CommandTimeout = 120 };
            legacy.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            legacy.Parameters.Add("@from", SqlDbType.Date).Value = from.ToDateTime(TimeOnly.MinValue);
            legacy.Parameters.Add("@to", SqlDbType.Date).Value = to.ToDateTime(TimeOnly.MinValue);
            await using var reader = await legacy.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                totals[id] = LegacySalesInquiry.AddTotals(
                    totals.TryGetValue(id, out var current) ? current : (0, 0m, 0m, 0m),
                    (reader.GetInt32(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4)));
            }
        }

        var branches = new List<BranchSales>();
        await using (var command = new SqlCommand(
            "SELECT BranchID, BranchName, ISNULL(BranchCode, N''), IsActive FROM dbo.Branches WHERE BusinessID = @business ORDER BY BranchCode, BranchName;", connection))
        {
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var names = new List<(Guid Id, string Name, string Code, bool Active)>();
            while (await reader.ReadAsync(cancellationToken))
            {
                names.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
            }

            foreach (var (id, name, code, active) in names)
            {
                var hasSales = totals.TryGetValue(id, out var total);
                if (!active && !hasSales) continue;
                // اسمان متشابهان (فرعان باسم واحد): يُضاف رقم الفرع.
                var label = names.Count(other => other.Name == name) > 1 && code.Length > 0 ? $"{name} ({code})" : name;
                branches.Add(new BranchSales(id, label, total.Count, total.Sales, total.Costed, total.Earn));
            }
        }

        return branches;
    }

    private static async Task<(int Total, decimal Sales, decimal? Earn, DateOnly? Oldest)> SummariesAsync(SqlConnection connection, Filter filter, bool seeEarns, SaleShape shape, CancellationToken cancellationToken)
    {
        var cost = CostOf(shape);
        var earn = shape.LineProfit
            ? "COALESCE(line.LineProfitSnapshot, CASE WHEN " + cost + " IS NULL THEN NULL ELSE line.LineTotal - " + cost + " END)"
            : "CASE WHEN " + cost + " IS NULL THEN NULL ELSE line.LineTotal - " + cost + " END";
        var sumSql = seeEarns
            ? "SELECT COUNT(*), COALESCE(SUM(line.LineTotal), 0), MIN(sale.CompletedAt), SUM(" + earn + ") "
            : "SELECT COUNT(*), COALESCE(SUM(line.LineTotal), 0), MIN(sale.CompletedAt) ";
        await using var sums = new SqlCommand(sumSql + Source(shape) + filter.Where, connection);
        foreach (var parameter in Clone(filter.Parameters)) sums.Parameters.Add(parameter);
        await using var reader = await sums.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (0, 0m, null, null);
        DateOnly? oldest = reader.IsDBNull(2)
            ? null
            : DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc), BusinessZone()));
        return (reader.GetInt32(0), reader.GetDecimal(1), seeEarns && !reader.IsDBNull(3) ? reader.GetDecimal(3) : null, oldest);
    }

    /// <summary>أعمدة سطر البيع بلا ترقيم ولا مصدر، مشتركة بين العرض العادي والعرض المرتَّب.</summary>
    private static string LineColumns(SaleShape shape)
    {
        var original = shape.ReferenceBase ? "COALESCE(line.ReferenceBasePrice, line.UnitPrice)" : "line.UnitPrice";
        var customer = shape.FinalPrice ? "COALESCE(line.FinalSellingPrice, line.UnitPrice)" : "line.UnitPrice";
        var cost = CostOf(shape);
        var unitCost = shape.UnitCost
            ? "COALESCE(line.UnitCostSnapshot, CASE WHEN line.Quantity = 0 OR " + cost + " IS NULL THEN NULL ELSE " + cost + " / line.Quantity END)"
            : "CASE WHEN line.Quantity = 0 OR " + cost + " IS NULL THEN NULL ELSE " + cost + " / line.Quantity END";
        var lineCost = cost;
        var earn = shape.LineProfit
            ? "COALESCE(line.LineProfitSnapshot, CASE WHEN " + cost + " IS NULL THEN NULL ELSE line.LineTotal - " + cost + " END)"
            : "CASE WHEN " + cost + " IS NULL THEN NULL ELSE line.LineTotal - " + cost + " END";
        var unitProfit = shape.UnitProfit
            ? "COALESCE(line.UnitProfitSnapshot, CASE WHEN " + unitCost + " IS NULL THEN NULL ELSE line.UnitPrice - (" + unitCost + ") END)"
            : "CASE WHEN " + unitCost + " IS NULL THEN NULL ELSE line.UnitPrice - (" + unitCost + ") END";
        var modified = shape.PriceOverride
            ? "CASE WHEN line.PriceOverrideMode <> N'None' THEN 1 ELSE 0 END"
            : "CAST(0 AS int)";
        return "SELECT sale.SaleID, sale.SaleNumber, line.ItemNumberSnapshot, line.ItemNameSnapshot, line.Quantity, "
            + original + " AS OriginalPrice, " + customer + " AS CustomerPrice, line.UnitPrice, "
            + unitCost + " AS UnitCost, line.LineTotal, " + lineCost + " AS LineCost, " + earn + " AS LineEarn, "
            + "sale.CompletedAt, customer.Name, customer.CustomerNumber, COALESCE(cashier.DisplayName, N'') AS CashierName, COALESCE(station.StationNumber, 0) AS StationNumber, "
            + modified + " AS PriceModified, " + unitProfit + " AS UnitProfit";
    }

    private static async Task<List<InquiryLine>> LinesAsync(SqlConnection connection, Filter filter, bool seeEarns, SaleShape shape, int skip, int take, CancellationToken cancellationToken)
    {
        await using var rows = new SqlCommand(SalesInquiryLocal.Page(
            LineColumns(shape) + ", ROW_NUMBER() OVER (ORDER BY sale.CompletedAt DESC, sale.SaleNumber DESC, line.LineNumber) AS RowNum "
            + Source(shape) + filter.Where), connection);
        rows.Parameters.Add(new SqlParameter("@skip", SqlDbType.Int) { Value = skip });
        rows.Parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = take });
        foreach (var parameter in Clone(filter.Parameters)) rows.Parameters.Add(parameter);
        return await ReadLinesAsync(rows, seeEarns, cancellationToken);
    }

    /// <summary>
    /// صفحة مرتَّبة بعمود اختاره المستخدم. مع الأرشيف القديم يُجمع المصدران ثم يُرتَّبان معاً.
    /// </summary>
    private static async Task<List<InquiryLine>> SortedLinesAsync(SqlConnection connection, Filter filter, (string Where, List<SqlParameter> Parameters)? legacy, SalesInquirySort sort, bool seeEarns, SaleShape shape, int skip, int take, CancellationToken cancellationToken)
    {
        var source = LineColumns(shape) + ", CAST(0 AS int) AS IsLegacy, CAST(line.LineNumber AS bigint) AS LineOrder " + Source(shape) + filter.Where;
        if (legacy is { } archive) source += "\nUNION ALL\n" + LegacySalesInquiry.SortableColumns + "\n" + LegacySalesInquiry.From + archive.Where;
        await using var rows = new SqlCommand(SalesInquiryLocal.Page(
            "SELECT merged.*, ROW_NUMBER() OVER (ORDER BY " + sort.OrderBy("merged") + ") AS RowNum FROM (" + source + ") AS merged"), connection)
        {
            CommandTimeout = 120,
        };
        rows.Parameters.Add(new SqlParameter("@skip", SqlDbType.Int) { Value = skip });
        rows.Parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = take });
        foreach (var parameter in Clone(filter.Parameters)) rows.Parameters.Add(parameter);
        if (legacy is { } used)
        {
            foreach (var parameter in Clone(used.Parameters)) rows.Parameters.Add(parameter);
        }

        var lines = await ReadLinesAsync(rows, seeEarns, cancellationToken, legacyFlag: 19);
        // أوقات الأرشيف محلية؛ تُحوَّل هنا كما في العرض العادي.
        var zone = BusinessZone();
        foreach (var line in lines.Where(line => line.legacy)) line.completedAt = LegacySalesInquiry.LocalToUtc(line.completedAt, zone);
        return lines;
    }

    private static async Task<List<InquiryLine>> ReadLinesAsync(SqlCommand rows, bool seeEarns, CancellationToken cancellationToken, int? legacyFlag = null)
    {
        var lines = new List<InquiryLine>();
        await using var reader = await rows.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new InquiryLine
            {
                legacy = legacyFlag is int flag && reader.GetInt32(flag) == 1,
                saleId = reader.GetGuid(0),
                saleNumber = reader.GetInt64(1),
                itemNumber = reader.GetString(2),
                itemName = reader.GetString(3),
                quantity = reader.GetDecimal(4),
                originalPrice = reader.GetDecimal(5),
                customerPrice = reader.GetDecimal(6),
                executedPrice = reader.GetDecimal(7),
                unitCost = seeEarns && !reader.IsDBNull(8) ? reader.GetDecimal(8) : null,
                total = reader.GetDecimal(9),
                cost = seeEarns && !reader.IsDBNull(10) ? reader.GetDecimal(10) : null,
                earn = seeEarns && !reader.IsDBNull(11) ? reader.GetDecimal(11) : null,
                unitProfit = seeEarns && !reader.IsDBNull(18) ? reader.GetDecimal(18) : null,
                completedAt = reader.IsDBNull(12) ? null : DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc),
                customerName = reader.IsDBNull(13) ? null : reader.GetString(13),
                customerNumber = reader.IsDBNull(14) ? null : reader.GetString(14),
                cashier = reader.GetString(15),
                stationNumber = reader.GetInt32(16),
                modified = reader.GetInt32(17) == 1,
            });
        }

        return lines;
    }

    private static async Task<bool> LegacyArchiveExistsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.LegacySalesLines', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.LegacySalesInvoices', N'U') IS NOT NULL THEN 1 ELSE 0 END;", connection);
            return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) == 1;
        }
        catch (SqlException)
        {
            return false;
        }
    }

    private static LegacySalesInquiry.Criteria LegacyCriteria(
        PosDeviceContext context,
        bool? useDate, string? dateFrom, string? dateTo,
        bool? useTime, string? timeFrom, string? timeTo,
        bool? useStation, int? stationNumber,
        bool? useItem, bool? matchItem, string? itemNumber,
        bool? useName, string? itemName,
        bool? useUser, string? userId,
        bool? useCustomer, string? customerNumber,
        bool? useCustomerName, string? customerName,
        bool? useSaleNumber, string? saleNumber,
        bool? useClass, string? classifications,
        bool? modifiedOnly,
        bool centralScope,
        string? selectedBranch,
        string? selectedCode)
    {
        DateOnly? from = null, to = null;
        if (useDate == true && TryDate(dateFrom, out var start) && TryDate(dateTo, out var end) && start <= end)
        {
            from = start;
            to = end;
        }

        TimeOnly? timeStart = null, timeEnd = null;
        if (useTime == true && TimeOnly.TryParse(timeFrom, CultureInfo.InvariantCulture, out var t1) && TimeOnly.TryParse(timeTo, CultureInfo.InvariantCulture, out var t2))
        {
            timeStart = t1;
            timeEnd = t2;
        }

        return new LegacySalesInquiry.Criteria(
            context.BusinessId,
            selectedBranch,
            selectedCode,
            from,
            to,
            timeStart,
            timeEnd,
            useStation == true ? stationNumber : null,
            useItem == true && !string.IsNullOrWhiteSpace(itemNumber) ? itemNumber : null,
            matchItem == true,
            useName == true && !string.IsNullOrWhiteSpace(itemName) ? itemName : null,
            useUser == true && Guid.TryParse(userId, out var cashier) ? cashier : null,
            useCustomer == true && !string.IsNullOrWhiteSpace(customerNumber) ? customerNumber : null,
            useCustomerName == true && !string.IsNullOrWhiteSpace(customerName) ? customerName : null,
            useSaleNumber == true && long.TryParse(saleNumber, out var saleNo) ? saleNo : null,
            useClass == true ? SalesInquiryLocal.SplitClasses(classifications) : [],
            modifiedOnly == true,
            centralScope ? null : context.BranchId);
    }

    private static async Task<(int Total, decimal Sales, decimal? Earn, DateOnly? Newest)> LegacySummariesAsync(SqlConnection connection, (string Where, List<SqlParameter> Parameters) filter, bool seeEarns, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT COUNT(*), COALESCE(SUM(legacyLine.LineTotal), 0), SUM(legacyLine.LineProfit), MAX(legacyLine.SaleDate) " + LegacySalesInquiry.From + filter.Where,
            connection)
        {
            CommandTimeout = 120,
        };
        foreach (var parameter in Clone(filter.Parameters)) command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (0, 0m, null, null);
        return (reader.GetInt32(0), reader.GetDecimal(1), seeEarns && !reader.IsDBNull(2) ? reader.GetDecimal(2) : null,
            reader.IsDBNull(3) ? null : DateOnly.FromDateTime(reader.GetDateTime(3)));
    }

    private static async Task<List<InquiryLine>> LegacyLinesAsync(SqlConnection connection, (string Where, List<SqlParameter> Parameters) filter, bool seeEarns, int skip, int take, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(SalesInquiryLocal.Page(
            """
            SELECT legacy.LegacyOrderID, COALESCE(legacyLine.ItemNumber, N'') AS ItemNumber, COALESCE(legacyLine.ItemName, N'') AS ItemName, legacyLine.Quantity,
                   COALESCE(legacyLine.OriginalPrice, legacyLine.UnitPrice, 0) AS OriginalPrice, COALESCE(legacyLine.CustomerPrice, legacyLine.UnitPrice, 0) AS CustomerPrice, COALESCE(legacyLine.UnitPrice, 0) AS UnitPrice,
                   legacyLine.UnitCost, legacyLine.LineTotal, legacyLine.LineCost, legacyLine.LineProfit,
                   COALESCE(legacy.SoldAtLocal, DATEADD(second, COALESCE(DATEDIFF(second, CAST('00:00:00' AS time(0)), legacyLine.SaleTime), 0), CAST(legacyLine.SaleDate AS datetime2(0)))) AS SoldAt,
                   COALESCE(customer.Name, legacy.CustomerName) AS CustomerName, COALESCE(customer.CustomerNumber, legacy.CustomerPhone) AS CustomerNumber,
                   COALESCE(cashier.DisplayName, legacy.CashierName, N'') AS CashierName, COALESCE(legacy.LegacyPOSNumber, 0) AS StationNumber, CAST(COALESCE(legacyLine.IsModified, 0) AS int) AS PriceModified, legacy.LegacyInvoiceID,
                   ROW_NUMBER() OVER (ORDER BY legacyLine.SaleDate DESC, legacyLine.SaleTime DESC, legacy.LegacyOrderID DESC, legacyLine.LegacySalesSerial) AS RowNum
            """ + "\n" + LegacySalesInquiry.From + filter.Where), connection)
        {
            CommandTimeout = 120,
        };
        command.Parameters.Add(new SqlParameter("@skip", SqlDbType.Int) { Value = skip });
        command.Parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = take });
        foreach (var parameter in Clone(filter.Parameters)) command.Parameters.Add(parameter);
        var zone = BusinessZone();
        var lines = new List<InquiryLine>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            decimal? unitCost = reader.IsDBNull(7) ? null : reader.GetDecimal(7);
            var executed = reader.GetDecimal(6);
            lines.Add(new InquiryLine
            {
                saleId = LegacySalesInquiry.SaleId(reader.GetInt64(17)),
                legacy = true,
                saleNumber = reader.GetInt32(0),
                itemNumber = reader.GetString(1),
                itemName = reader.GetString(2),
                quantity = reader.GetDecimal(3),
                originalPrice = reader.GetDecimal(4),
                customerPrice = reader.GetDecimal(5),
                executedPrice = executed,
                unitCost = seeEarns ? unitCost : null,
                total = reader.GetDecimal(8),
                cost = seeEarns ? reader.GetDecimal(9) : null,
                earn = seeEarns ? reader.GetDecimal(10) : null,
                unitProfit = seeEarns && unitCost is decimal cost ? executed - cost : null,
                completedAt = LegacySalesInquiry.LocalToUtc(reader.IsDBNull(11) ? null : reader.GetDateTime(11), zone),
                customerName = reader.IsDBNull(12) ? null : reader.GetString(12),
                customerNumber = reader.IsDBNull(13) ? null : reader.GetString(13),
                cashier = reader.GetString(14),
                stationNumber = reader.GetInt32(15),
                modified = reader.GetInt32(16) == 1,
            });
        }

        return lines;
    }

    private const string From =
        """
        FROM dbo.SaleItems AS line
        INNER JOIN dbo.Sales AS sale ON sale.SaleID = line.SaleID
        LEFT JOIN dbo.Users AS cashier ON cashier.UserID = sale.CashierUserID
        LEFT JOIN dbo.POSStations AS station ON station.StationID = sale.POSStationID
        LEFT JOIN dbo.Branches AS branch ON branch.BranchID = sale.BranchID
        LEFT JOIN dbo.Customers AS customer ON customer.CustomerID = sale.CustomerID
        WHERE 
        """;

    private static Filter BuildFilter(
        PosDeviceContext context,
        TimeZoneInfo zone,
        bool? useDate, string? dateFrom, string? dateTo,
        bool? useTime, string? timeFrom, string? timeTo,
        bool? useStation, int? stationNumber,
        bool? useItem, bool? matchItem, string? itemNumber,
        bool? useName, string? itemName,
        bool? useUser, string? userId,
        bool? useCustomer, string? customerNumber,
        bool? useCustomerName, string? customerName,
        bool? useSaleNumber, string? saleNumber,
        bool? useClass, string? classifications,
        bool? modifiedOnly,
        bool priceOverride,
        bool centralScope,
        string? selectedBranch,
        string? selectedCode)
    {
        var clauses = new List<string> { "sale.Status = N'Completed'", "sale.BusinessID = @business" };
        var parameters = new List<SqlParameter>
        {
            new("@business", SqlDbType.UniqueIdentifier) { Value = context.BusinessId },
        };
        if (centralScope)
        {
            if (!string.IsNullOrWhiteSpace(selectedCode))
            {
                clauses.Add("branch.BranchCode = @selectedCode");
                parameters.Add(new("@selectedCode", SqlDbType.NVarChar, 50) { Value = selectedCode.Trim() });
            }
            else
            {
                clauses.Add("branch.BranchName = @selectedBranch");
                parameters.Add(new("@selectedBranch", SqlDbType.NVarChar, 200) { Value = selectedBranch?.Trim() ?? "" });
            }
        }
        else
        {
            clauses.Add("sale.BranchID = @branch");
            parameters.Add(new("@branch", SqlDbType.UniqueIdentifier) { Value = context.BranchId });
        }
        if (useDate == true && TryDate(dateFrom, out var from) && TryDate(dateTo, out var to) && from <= to)
        {
            var (start, end) = SalesInquiryLocal.LocalDayBounds(from, to, zone);
            clauses.Add("sale.CompletedAt >= @dateFromUtc AND sale.CompletedAt < @dateToUtc");
            parameters.Add(new("@dateFromUtc", SqlDbType.DateTime2) { Value = start });
            parameters.Add(new("@dateToUtc", SqlDbType.DateTime2) { Value = end });
        }

        if (useTime == true && TimeOnly.TryParse(timeFrom, CultureInfo.InvariantCulture, out var startTime) && TimeOnly.TryParse(timeTo, CultureInfo.InvariantCulture, out var endTime))
        {
            var day = useDate == true && TryDate(dateFrom, out var selected) ? selected : DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
            clauses.Add(startTime <= endTime
                ? "CAST(DATEADD(minute, @localOffset, sale.CompletedAt) AS time) >= @timeStart AND CAST(DATEADD(minute, @localOffset, sale.CompletedAt) AS time) <= @timeEnd"
                : "(CAST(DATEADD(minute, @localOffset, sale.CompletedAt) AS time) >= @timeStart OR CAST(DATEADD(minute, @localOffset, sale.CompletedAt) AS time) <= @timeEnd)");
            parameters.Add(new("@localOffset", SqlDbType.Int) { Value = SalesInquiryLocal.LocalOffsetMinutes(day, zone) });
            parameters.Add(new("@timeStart", SqlDbType.Time) { Value = startTime.ToTimeSpan() });
            parameters.Add(new("@timeEnd", SqlDbType.Time) { Value = endTime.ToTimeSpan() });
        }

        if (useStation == true && stationNumber is int station)
        {
            clauses.Add("station.StationNumber = @station");
            parameters.Add(new("@station", SqlDbType.Int) { Value = station });
        }

        if (useItem == true && !string.IsNullOrWhiteSpace(itemNumber))
        {
            parameters.Add(new("@item", SqlDbType.NVarChar, 100) { Value = itemNumber.Trim() });
            if (matchItem == true)
            {
                clauses.Add("line.ItemNumberSnapshot = @item");
            }
            else
            {
                clauses.Add(
                    """
                    (
                      line.ItemNumberSnapshot = @item
                      OR line.ItemID IN (
                        SELECT root.ItemID FROM dbo.Items AS root WHERE root.ItemNumber = @item
                        UNION
                        SELECT child.ItemID FROM dbo.Items AS root INNER JOIN dbo.Items AS child ON child.ParentItemID = root.ItemID WHERE root.ItemNumber = @item
                        UNION
                        SELECT root.ParentItemID FROM dbo.Items AS root WHERE root.ItemNumber = @item AND root.ParentItemID IS NOT NULL
                        UNION
                        SELECT unit.InternalUnitItemID FROM dbo.Items AS root INNER JOIN dbo.ItemUnits AS unit ON unit.ItemID = root.ItemID WHERE root.ItemNumber = @item AND unit.InternalUnitItemID IS NOT NULL
                        UNION
                        SELECT unit.ItemID FROM dbo.Items AS root INNER JOIN dbo.ItemUnits AS unit ON unit.InternalUnitItemID = root.ItemID WHERE root.ItemNumber = @item
                      )
                      OR line.ItemNumberSnapshot IN (
                        SELECT unit.InternalUnitItemNumber
                        FROM dbo.Items AS root
                        INNER JOIN dbo.ItemUnits AS unit ON unit.ItemID = root.ItemID OR unit.InternalUnitItemID = root.ItemID
                        WHERE root.ItemNumber = @item AND unit.InternalUnitItemNumber IS NOT NULL
                      )
                    )
                    """);
            }
        }

        if (useName == true && !string.IsNullOrWhiteSpace(itemName))
        {
            clauses.Add("line.ItemNameSnapshot LIKE @name");
            parameters.Add(new("@name", SqlDbType.NVarChar, 500) { Value = "%" + EscapeLike(itemName.Trim()) + "%" });
        }

        if (useUser == true && Guid.TryParse(userId, out var cashierId))
        {
            clauses.Add("sale.CashierUserID = @cashierId");
            parameters.Add(new("@cashierId", SqlDbType.UniqueIdentifier) { Value = cashierId });
        }

        if (useCustomer == true && !string.IsNullOrWhiteSpace(customerNumber))
        {
            clauses.Add("customer.CustomerNumber = @customer");
            parameters.Add(new("@customer", SqlDbType.NVarChar, 50) { Value = customerNumber.Trim() });
        }

        if (useCustomerName == true && !string.IsNullOrWhiteSpace(customerName))
        {
            clauses.Add("customer.Name LIKE @customerName");
            parameters.Add(new("@customerName", SqlDbType.NVarChar, 300) { Value = "%" + EscapeLike(customerName.Trim()) + "%" });
        }

        if (useSaleNumber == true && long.TryParse(saleNumber, out var saleNo))
        {
            clauses.Add("sale.SaleNumber = @saleNo");
            parameters.Add(new("@saleNo", SqlDbType.BigInt) { Value = saleNo });
        }

        if (useClass == true && !string.IsNullOrWhiteSpace(classifications))
        {
            var names = SalesInquiryLocal.SplitClasses(classifications);
            var namesSql = new List<string>();
            for (var index = 0; index < names.Length; index++)
            {
                var name = "@class" + index;
                namesSql.Add(name);
                parameters.Add(new(name, SqlDbType.NVarChar, 200) { Value = names[index] });
            }

            if (namesSql.Count > 0) clauses.Add("EXISTS (SELECT 1 FROM dbo.Items AS item WHERE item.ItemID = line.ItemID AND item.Classification IN (" + string.Join(", ", namesSql) + "))");
        }

        if (modifiedOnly == true) clauses.Add(priceOverride ? "line.PriceOverrideMode <> N'None'" : "1 = 0");
        return new Filter(string.Join(" AND ", clauses), parameters);
    }

    private static bool TryDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, ["yyyy-MM-dd", "dd/MM/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static string EscapeLike(string value) => value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    private static bool ReversedDates(bool? useDate, string? dateFrom, string? dateTo) =>
        useDate == true && TryDate(dateFrom, out var from) && TryDate(dateTo, out var to) && from > to;

    private static async Task<InquiryOptions> SafeOptionsAsync(HttpContext http, SqlConnection local, Guid businessId, CancellationToken cancellationToken)
    {
        InquiryOptions localOptions;
        try
        {
            localOptions = await OptionsAsync(local, businessId, cancellationToken);
        }
        catch (SqlException)
        {
            localOptions = new InquiryOptions([], [], [], []);
        }

        var central = await TryCentralOptionsAsync(http, businessId, cancellationToken);
        if (central is null) return localOptions;
        return new InquiryOptions(
            MergeStations(central.Stations, localOptions.Stations),
            central.Users.Length > 0 ? central.Users : localOptions.Users,
            central.Classes.Length > 0 ? central.Classes : localOptions.Classes,
            central.Branches.Length > 0 ? central.Branches : localOptions.Branches);
    }

    /// <summary>
    /// قاعدة المركز للمراجعة. على الجهاز التابع المرتبط بالمركز (موبايل/حاسوب بلا قاعدة) هي المركز الذي يُوجَّه إليه
    /// طلبه (ReadSettingsAsync تُرجع null هناك عمداً كي لا يُكتب مرتين)، وإلا ظهر لكل فرع آخر «غير متاحة».
    /// </summary>
    private static async Task<SqlEndpointSettings?> CentralSettingsAsync(HttpContext http, CancellationToken cancellationToken) =>
        await http.RequestServices.GetRequiredService<SyncEndpointStore>().ReadCreditCentralAsync(cancellationToken);

    private static async Task<SqlConnection?> OpenCentralAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        try
        {
            var settings = await CentralSettingsAsync(http, cancellationToken);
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

    private static async Task<InquiryOptions?> TryCentralOptionsAsync(HttpContext http, Guid businessId, CancellationToken cancellationToken)
    {
        try
        {
            var settings = await CentralSettingsAsync(http, cancellationToken);
            if (settings is null) return null;
            await using var connection = new SqlConnection(settings.BuildConnectionString(settings.DatabaseName));
            await connection.OpenAsync(cancellationToken);
            return await OptionsAsync(connection, businessId, cancellationToken);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed record LocalBranch(string Name, string Code);

    private static async Task<string> SelectedBranchCodeAsync(SqlConnection local, Guid businessId, InquiryOptions options, string? branchName, string? branchCode, CancellationToken cancellationToken)
    {
        var candidates = options.Branches.Select(branch => (branch.Name, branch.Code)).ToList();
        try
        {
            candidates.AddRange((await BranchesAsync(local, null, cancellationToken)).Select(branch => (branch.Name, branch.Code)));
        }
        catch (SqlException)
        {
            // قائمة المركز تكفي.
        }

        return SalesInquiryLocal.ResolveBranchCode(branchName, branchCode, candidates);
    }

    private static async Task<LocalBranch> LocalBranchAsync(SqlConnection connection, Guid branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT BranchName, ISNULL(BranchCode, N'') FROM dbo.Branches WHERE BranchID = @branch;", connection);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new LocalBranch("", "");
        return new LocalBranch(reader.GetString(0), reader.GetString(1));
    }

    private static IResult ReadFailure(HttpContext http, SqlException exception)
    {
        DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "sales-inquiry", exception.Number + " " + exception.Message);
        return Results.Json(new { message = SalesInquiryLocal.FailureMessage(exception.Number, exception.Message) }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<HashSet<string>> ColumnsAsync(SqlConnection connection, string table, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand("SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@table);", connection);
        command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = "dbo." + table;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
        return names;
    }

    private sealed record SaleShape(bool ReferenceBase, bool FinalPrice, bool UnitCost, bool LineCost, bool Projected, bool PriceOverride, bool StockQuantity, string? CatalogCost, string Joins, bool UnitProfit, bool LineProfit);

    private static string CostOf(SaleShape shape) =>
        SalesInquiryLocal.CostSql(shape.LineCost, shape.UnitCost, shape.Projected, shape.StockQuantity, shape.CatalogCost);

    private static string Source(SaleShape shape) => SalesInquiryLocal.WithJoins(From, shape.Joins);

    private static async Task<SaleShape> LoadShapeAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var columns = await ColumnsAsync(connection, "SaleItems", cancellationToken);
        var inventory = await ColumnsAsync(connection, "ItemBranchInventory", cancellationToken);
        var balances = await ColumnsAsync(connection, "BranchStockBalances", cancellationToken);
        var stockOwner = columns.Contains("StockOwnerItemID");
        var stockQuantity = columns.Contains("StockOwnerQuantity");
        var quantity = stockQuantity ? "COALESCE(line.StockOwnerQuantity, line.Quantity)" : "line.Quantity";
        var ownerItem = stockOwner ? "COALESCE(line.StockOwnerItemID, line.ItemID)" : "line.ItemID";
        var joins = new StringBuilder();
        var catalog = new List<string>();
        if (inventory.Contains("UnitCost"))
        {
            joins.Append("        LEFT JOIN dbo.ItemBranchInventory AS itemInventory ON itemInventory.BranchID = sale.BranchID AND itemInventory.ItemID = line.ItemID\n");
            joins.Append("        LEFT JOIN dbo.ItemBranchInventory AS ownerInventory ON ownerInventory.BranchID = sale.BranchID AND ownerInventory.ItemID = ").Append(ownerItem).Append('\n');
            catalog.Add("(itemInventory.UnitCost * line.Quantity)");
            catalog.Add("(ownerInventory.UnitCost * " + quantity + ")");
        }

        if (balances.Contains("UnitCost"))
        {
            joins.Append("        LEFT JOIN dbo.BranchStockBalances AS ownerBalance ON ownerBalance.BranchID = sale.BranchID AND ownerBalance.ItemID = ").Append(ownerItem).Append('\n');
            catalog.Add("(ownerBalance.UnitCost * " + quantity + ")");
        }

        return new SaleShape(
            columns.Contains("ReferenceBasePrice"),
            columns.Contains("FinalSellingPrice"),
            columns.Contains("UnitCostSnapshot"),
            columns.Contains("LineCostSnapshot"),
            columns.Contains("ProjectedCostAtPricing"),
            columns.Contains("PriceOverrideMode"),
            stockQuantity,
            catalog.Count == 0 ? null : "COALESCE(" + string.Join(", ", catalog) + ")",
            joins.ToString(),
            columns.Contains("UnitProfitSnapshot"),
            columns.Contains("LineProfitSnapshot"));
    }

    private static async Task<InquiryOptions> OptionsAsync(SqlConnection connection, Guid businessId, CancellationToken cancellationToken)
    {
        var stations = await StationsAsync(connection, businessId, cancellationToken);
        if (stations.Count == 0) stations = await StationsAsync(connection, null, cancellationToken);
        stations.AddRange(await RegistryStationsAsync(connection, cancellationToken));
        var branches = await BranchesAsync(connection, businessId, cancellationToken);
        if (branches.Count == 0) branches = await BranchesAsync(connection, null, cancellationToken);
        var classes = SalesInquiryLocal.DistinctTexts(await Texts(connection, "SELECT DISTINCT LTRIM(RTRIM(Classification)) FROM dbo.Items WHERE Classification IS NOT NULL AND LTRIM(RTRIM(Classification)) <> N'' ORDER BY 1;", null, cancellationToken)).ToArray();
        var users = new List<UserOption>();
        await using (var command = new SqlCommand("SELECT UserID, DisplayName FROM dbo.Users ORDER BY DisplayName;", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) users.Add(new UserOption(reader.GetGuid(0), reader.GetString(1).Trim()));
        }

        return new InquiryOptions(
            stations.DistinctBy(station => station.BranchId.ToString("N") + ":" + station.Number.ToString(CultureInfo.InvariantCulture)).ToArray(),
            users.DistinctBy(user => user.UserId).ToArray(),
            classes,
            branches.DistinctBy(branch => branch.BranchId).ToArray());
    }

    private static async Task<List<StationOption>> StationsAsync(SqlConnection connection, Guid? businessId, CancellationToken cancellationToken)
    {
        var stations = new List<StationOption>();
        await using var command = new SqlCommand(
            """
            SELECT station.StationNumber, station.StationName, station.BranchID, branch.BranchName
            FROM dbo.POSStations AS station
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = station.BranchID
            WHERE @business IS NULL OR branch.BusinessID = @business
            ORDER BY branch.BranchName, station.StationNumber;
            """,
            connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = (object?)businessId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            stations.Add(new StationOption(reader.GetInt32(0), reader.GetString(1).Trim(), reader.GetGuid(2), reader.GetString(3).Trim()));
        }

        return stations;
    }

    private static StationOption[] MergeStations(IEnumerable<StationOption> first, IEnumerable<StationOption> second)
    {
        var merged = new List<StationOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var station in first.Concat(second))
        {
            var key = station.BranchId.ToString("N") + ":" + station.Number.ToString(CultureInfo.InvariantCulture);
            if (seen.Add(key)) merged.Add(station);
        }

        return merged.ToArray();
    }

    private static async Task<List<StationOption>> RegistryStationsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var stations = new List<StationOption>();
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.CentralPosRegistry', N'U') IS NULL
                SELECT TOP (0) CAST(0 AS int), CAST(N'' AS nvarchar(200)), CAST(NULL AS uniqueidentifier), CAST(N'' AS nvarchar(200));
            ELSE
                SELECT registry.PosNumber, registry.PosName, registry.BranchID, branch.BranchName
                FROM dbo.CentralPosRegistry AS registry
                INNER JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
                WHERE registry.Status = N'Active';
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(2)) continue;
            stations.Add(new StationOption(reader.GetInt32(0), reader.GetString(1).Trim(), reader.GetGuid(2), reader.GetString(3).Trim()));
        }

        return stations;
    }

    private static async Task<List<BranchOption>> BranchesAsync(SqlConnection connection, Guid? businessId, CancellationToken cancellationToken)
    {
        var branches = new List<BranchOption>();
        await using var command = new SqlCommand(
            """
            SELECT BranchID, BranchName, ISNULL(BranchCode, N'')
            FROM dbo.Branches
            WHERE @business IS NULL OR BusinessID = @business
            ORDER BY BranchName;
            """,
            connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = (object?)businessId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            branches.Add(new BranchOption(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2).Trim()));
        }

        return branches;
    }

    private static object OptionsPayload(InquiryOptions options) => new
    {
        stations = options.Stations.Select(station => new { stationNumber = station.Number, stationName = station.Name, branchId = station.BranchId, branchName = station.BranchName }),
        users = options.Users.Select(user => new { userId = user.UserId, displayName = user.DisplayName }),
        options.Classes,
        branches = options.Branches.Select(branch => new { branchId = branch.BranchId, branchName = branch.Name, branchCode = branch.Code }),
    };

    private static async Task<string[]> Texts(SqlConnection connection, string sql, Guid? branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection);
        if (branchId is Guid branch) command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branch;
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) values.Add(reader.GetString(0));
        return values.ToArray();
    }

    internal static TimeZoneInfo BusinessZone()
    {
        foreach (var id in new[] { "Asia/Hebron", "Israel Standard Time", "Jordan Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        return TimeZoneInfo.Utc;
    }

    // «مشاهدة الأرباح» (Sales.ViewProfit): افتراضياً للمدير والمشرف، ويُفعَّل أو يُلغى لكل موظف من «صلاحيات».
    internal static bool CanSeeEarns(CurrentUserResponse user) =>
        EffectivePermissions.CanSeeProfit(user.Permissions);

    private static SqlParameter[] Clone(IEnumerable<SqlParameter> parameters) =>
        parameters.Select(parameter => new SqlParameter(parameter.ParameterName, parameter.SqlDbType) { Value = parameter.Value, Size = parameter.Size }).ToArray();

    private static async Task<(PosDeviceContext? Context, CurrentUserResponse? User, IResult? Error)> ActorAsync(HttpContext http, AuthService auth, PermissionService permissions, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (null, null, Results.Unauthorized());
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.PosSell, cancellationToken)) return (null, null, Results.Forbid());
        var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return actor is null ? (null, null, Results.Unauthorized()) : (actor, current, null);
    }

    internal static byte[] Workbook(IReadOnlyList<string> meta, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            Write(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);
            Write(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Write(zip, "xl/workbook.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets>
                    <sheet name="البيانات" sheetId="1" r:id="rId1"/>
                    <sheet name="المبيعات" sheetId="2" r:id="rId2"/>
                  </sheets>
                </workbook>
                """);
            Write(zip, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/>
                </Relationships>
                """);
            Write(zip, "xl/worksheets/sheet1.xml", Sheet(meta.Select(line => (IReadOnlyList<string>)[line]).ToList(), []));
            Write(zip, "xl/worksheets/sheet2.xml", Sheet(rows, headers));
        }

        return stream.ToArray();
    }

    private static string Sheet(IReadOnlyList<IReadOnlyList<string>> rows, IReadOnlyList<string> headers)
    {
        var body = new StringBuilder();
        body.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");
        var rowIndex = 1;
        if (headers.Count > 0)
        {
            body.Append(Row(rowIndex++, headers));
        }

        foreach (var row in rows) body.Append(Row(rowIndex++, row));
        body.Append("</sheetData></worksheet>");
        return body.ToString();
    }

    private static string Row(int index, IReadOnlyList<string> cells)
    {
        var builder = new StringBuilder();
        builder.Append("<row r=\"").Append(index).Append("\">");
        for (var column = 0; column < cells.Count; column++)
        {
            var cell = cells[column] ?? "";
            var reference = ColumnName(column) + index.ToString(CultureInfo.InvariantCulture);
            builder.Append("<c r=\"").Append(reference).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">")
                .Append(SafeText(cell)).Append("</t></is></c>");
        }

        builder.Append("</row>");
        return builder.ToString();
    }

    private static string SafeText(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@') value = "'" + value;
        return new XText(value).ToString();
    }

    private static string ColumnName(int index)
    {
        var name = "";
        var current = index + 1;
        while (current > 0)
        {
            current--;
            name = (char)('A' + (current % 26)) + name;
            current /= 26;
        }

        return name;
    }

    private static void Write(ZipArchive zip, string name, string contents)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(contents);
    }

    private sealed record Filter(string Where, List<SqlParameter> Parameters);

    private sealed record UserOption(Guid UserId, string DisplayName);
    private sealed record BranchOption(Guid BranchId, string Name, string Code);
    private sealed record StationOption(int Number, string Name, Guid BranchId, string BranchName);

    private sealed record InquiryOptions(StationOption[] Stations, UserOption[] Users, string[] Classes, BranchOption[] Branches);

    private sealed class InquiryResponse
    {
        public int total { get; init; }
        public decimal salesTotal { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public decimal? earnTotal { get; init; }
        public bool seeEarns { get; init; }
        public string origin { get; init; } = "local";
        public bool unavailable { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? message { get; init; }
        public List<InquiryLine> lines { get; init; } = [];
        public object? options { get; init; }
    }

    private sealed class InquiryLine
    {
        public Guid saleId { get; init; }
        public long saleNumber { get; init; }
        public string itemNumber { get; init; } = "";
        public string itemName { get; init; } = "";
        public decimal quantity { get; init; }
        public decimal originalPrice { get; init; }
        public decimal customerPrice { get; init; }
        public decimal executedPrice { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public decimal? unitCost { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public decimal? unitProfit { get; init; }
        public decimal total { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public decimal? cost { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public decimal? earn { get; init; }
        public DateTime? completedAt { get; set; }
        public string? customerName { get; init; }
        public string? customerNumber { get; init; }
        public string cashier { get; init; } = "";
        public int stationNumber { get; init; }
        public bool modified { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool legacy { get; init; }
    }
}
