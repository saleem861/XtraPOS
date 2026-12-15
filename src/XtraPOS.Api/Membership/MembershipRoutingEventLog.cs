using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Membership;

/// <summary>حدث واحد من شاشة البيع: ظهور طلب التحقق، أو كيف انتهى.</summary>
public sealed record MembershipRoutingEventInput(
    Guid CustomerId,
    Guid? SaleContextId,
    string? RuleName,
    string? Action,
    bool Required,
    string? Outcome);

/// <summary>سطر في تقرير «التدقيق والمراجعة ← التحقق»: زبون في فاتورة، ونتيجة طلب التحقق.</summary>
public sealed record MembershipRoutingReportRow(
    DateTime At,
    string? BranchName,
    string? CustomerNumber,
    string? CustomerName,
    string? CashierName,
    string? RuleName,
    string Action,
    bool Required,
    string Outcome);

/// <summary>
/// سجل «توجيه التحقق» (طلب المالك 15 ديسمبر 2026): يُكتب على الفرع (أو على المركز مباشرة للجهاز التابع)،
/// ويُرحَّل إلى المركز مع عامل الترحيل، ويُقرأ التقرير من المركز.
/// </summary>
public sealed class MembershipRoutingEventLog(CustomerPurchasesService purchases, ILogger<MembershipRoutingEventLog> logger)
{
    public static readonly IReadOnlyList<string> Outcomes = ["Shown", "Verified", "Enrolled", "Refused", "Mismatch", "Skipped"];
    private const string Table = "dbo.MembershipRoutingEvents";

    public async Task RecordAsync(PosDeviceContext actor, MembershipRoutingEventInput input, CancellationToken cancellationToken)
    {
        var outcome = Outcomes.FirstOrDefault(value => string.Equals(value, input.Outcome, StringComparison.OrdinalIgnoreCase))
            ?? throw new MembershipRoutingException("نتيجة غير معروفة.");
        var action = string.Equals(input.Action, MembershipRoutingRules.ActionEnroll, StringComparison.OrdinalIgnoreCase)
            ? MembershipRoutingRules.ActionEnroll
            : MembershipRoutingRules.ActionVerify;
        if (input.CustomerId == Guid.Empty) throw new MembershipRoutingException("الزبون مطلوب.");
        var ruleName = (input.RuleName ?? "").Trim();
        if (ruleName.Length > 80) ruleName = ruleName[..80];

        await using var local = await purchases.OpenLocalAsync(cancellationToken);
        if (!await CustomerPurchasesService.TableExistsAsync(local, Table, cancellationToken)) return;
        var follower = XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null;
        var id = Guid.NewGuid();
        await using (var insert = new SqlCommand(
            """
            INSERT dbo.MembershipRoutingEvents
                (EventID, BusinessID, BranchID, StationID, SaleContextID, CustomerID, CustomerNumber, CustomerName,
                 CashierUserID, CashierName, RuleName, RoutingAction, IsRequired, Outcome, CreatedAt, RelayedAt)
            SELECT @id, @business, @branch, @station, @sale, @customer, customer.CustomerNumber, customer.Name,
                   @user, @userName, NULLIF(@rule, N''), @action, @required, @outcome, SYSUTCDATETIME(),
                   CASE WHEN @follower = 1 THEN SYSUTCDATETIME() END
            FROM (SELECT 1 AS One) AS one
            LEFT JOIN dbo.Customers AS customer ON customer.CustomerID = @customer;
            """,
            local))
        {
            insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            insert.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            insert.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = actor.BranchId;
            insert.Parameters.Add("@station", SqlDbType.UniqueIdentifier).Value = actor.StationId;
            insert.Parameters.Add("@sale", SqlDbType.UniqueIdentifier).Value = (object?)input.SaleContextId ?? DBNull.Value;
            insert.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = input.CustomerId;
            insert.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = actor.UserId;
            insert.Parameters.Add("@userName", SqlDbType.NVarChar, 200).Value = actor.DisplayName ?? "";
            insert.Parameters.Add("@rule", SqlDbType.NVarChar, 80).Value = ruleName;
            insert.Parameters.Add("@action", SqlDbType.NVarChar, 10).Value = action;
            insert.Parameters.Add("@required", SqlDbType.Bit).Value = input.Required;
            insert.Parameters.Add("@outcome", SqlDbType.NVarChar, 20).Value = outcome;
            insert.Parameters.Add("@follower", SqlDbType.Bit).Value = follower;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (follower) return;
        var central = await purchases.OpenCentralAsync(cancellationToken);
        if (central is null) return;
        await using (central)
        {
            try
            {
                await RelayPendingAsync(central, local, cancellationToken);
            }
            catch (SqlException exception)
            {
                logger.LogInformation(exception, "Membership routing events stay queued for relay.");
            }
        }
    }

    /// <summary>يرحّل الأحداث التي لم تصل إلى المركز بعد (حتى 200 في المرة). يُستدعى بعد كل حدث ومن عامل الترحيل.</summary>
    public static async Task<int> RelayPendingAsync(SqlConnection central, SqlConnection branch, CancellationToken cancellationToken)
    {
        if (!await CustomerPurchasesService.TableExistsAsync(branch, Table, cancellationToken)
            || !await CustomerPurchasesService.TableExistsAsync(central, Table, cancellationToken))
        {
            return 0;
        }

        var rows = new List<object?[]>();
        await using (var read = new SqlCommand(
            """
            SELECT TOP (200) EventID, BusinessID, BranchID, StationID, SaleContextID, CustomerID, CustomerNumber, CustomerName,
                   CashierUserID, CashierName, RuleName, RoutingAction, IsRequired, Outcome, CreatedAt
            FROM dbo.MembershipRoutingEvents
            WHERE RelayedAt IS NULL
            ORDER BY CreatedAt;
            """,
            branch))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new object?[15];
                for (var index = 0; index < values.Length; index++) values[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                rows.Add(values);
            }
        }

        foreach (var row in rows)
        {
            await using (var insert = new SqlCommand(
                """
                IF NOT EXISTS (SELECT 1 FROM dbo.MembershipRoutingEvents WHERE EventID = @p0)
                    INSERT dbo.MembershipRoutingEvents
                        (EventID, BusinessID, BranchID, StationID, SaleContextID, CustomerID, CustomerNumber, CustomerName,
                         CashierUserID, CashierName, RuleName, RoutingAction, IsRequired, Outcome, CreatedAt, RelayedAt)
                    VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14, SYSUTCDATETIME());
                """,
                central))
            {
                for (var index = 0; index < row.Length; index++)
                {
                    insert.Parameters.AddWithValue($"@p{index}", row[index] ?? DBNull.Value);
                }

                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var mark = new SqlCommand("UPDATE dbo.MembershipRoutingEvents SET RelayedAt = SYSUTCDATETIME() WHERE EventID = @id;", branch);
            mark.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = (Guid)row[0]!;
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        return rows.Count;
    }

    /// <summary>
    /// التقرير: زبون واحد في فاتورة واحدة = سطر واحد بنتيجته الأخيرة (ظهر ولم يُحسم = «Shown»).
    /// من المركز إن أمكن (كل الفروع)، وإلا من هذا الجهاز. الأوقات بتوقيت الخليل.
    /// </summary>
    public async Task<IReadOnlyList<MembershipRoutingReportRow>> ReportAsync(
        Guid businessId,
        DateOnly from,
        DateOnly to,
        Guid? branchId,
        CancellationToken cancellationToken)
    {
        var (connection, _, _) = await purchases.OpenReadAsync(cancellationToken);
        await using var lease = connection;
        if (!await CustomerPurchasesService.TableExistsAsync(connection, Table, cancellationToken)) return [];
        var zone = MembershipCalendar.Zone;
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), zone);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        await using var command = new SqlCommand(
            """
            WITH ranked AS
            (
                SELECT event.*,
                       ROW_NUMBER() OVER (
                           PARTITION BY COALESCE(event.SaleContextID, event.EventID), event.CustomerID
                           ORDER BY CASE WHEN event.Outcome = N'Shown' THEN 1 ELSE 0 END, event.CreatedAt DESC) AS Pick,
                       MIN(event.CreatedAt) OVER (PARTITION BY COALESCE(event.SaleContextID, event.EventID), event.CustomerID) AS FirstAt
                FROM dbo.MembershipRoutingEvents AS event
                WHERE event.BusinessID = @business
                  AND event.CreatedAt >= @from AND event.CreatedAt < @to
                  AND (@branch IS NULL OR event.BranchID = @branch)
            )
            SELECT TOP (2000) ranked.FirstAt, branch.BranchName, ranked.CustomerNumber, ranked.CustomerName, ranked.CashierName,
                   ranked.RuleName, ranked.RoutingAction, ranked.IsRequired, ranked.Outcome
            FROM ranked
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = ranked.BranchID
            WHERE ranked.Pick = 1
            ORDER BY ranked.FirstAt DESC;
            """,
            connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = fromUtc;
        command.Parameters.Add("@to", SqlDbType.DateTime2).Value = toUtc;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = (object?)branchId ?? DBNull.Value;
        var rows = new List<MembershipRoutingReportRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new MembershipRoutingReportRow(
                TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc), zone),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.GetBoolean(7),
                reader.GetString(8)));
        }

        return rows;
    }
}
