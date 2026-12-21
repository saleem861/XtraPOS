using System.Collections.Concurrent;
using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data;
using XtraPOS.Api.Operations;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Membership;

public sealed record MembershipRoutingRuleSet(
    IReadOnlyList<MembershipRoutingRule> Rules,
    bool IsDefault,
    DateTime? UpdatedAt,
    string? UpdatedByName,
    IReadOnlyList<Guid>? Excluded = null,
    bool AllMembers = true,
    bool ContinueWithDiscount = true);

/// <summary>زبون في «استعراض الزبائن»: من تشمله القواعد، ولماذا، وهل استُثني.</summary>
public sealed record MembershipRoutingPreviewRow(
    Guid CustomerId,
    string? CustomerNumber,
    string Name,
    string? PriceName,
    bool HasMembership,
    string Action,
    bool Required,
    string? RuleName,
    int Invoices,
    decimal Total,
    bool Excluded);

/// <summary>
/// «توجيه التحقق»: حفظ القواعد (صف جديد لكل حفظ، يُرحَّل إلى المركز ويُنسخ أحدث صف من المركز إلى الفرع)،
/// والقرار لزبون في البيع: هل يُطلب التحقق من عضويته أو إضافتها، إجبارياً أو اختيارياً.
/// </summary>
public sealed class MembershipRoutingService(
    CustomerPurchasesService purchases,
    MembershipService membership,
    SyncEndpointStore endpoints,
    ILogger<MembershipRoutingService> logger)
{
    public const string OperationType = "MembershipRoutingRules";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<Guid, (DateTime At, MembershipRoutingRuleSet Set)> Cache = new();

    /// <summary>«التقيد بالتحقق»: هل يتابع البيع بخصم الزبون دون تحقق؟ (الافتراضي نعم)</summary>
    public async Task<bool> ContinueWithDiscountAsync(Guid businessId, CancellationToken cancellationToken) =>
        (await CachedRulesAsync(businessId, cancellationToken)).ContinueWithDiscount;

    /// <summary>
    /// هل قد يُطلب التحقق من زبون اليوم (قاعدة فعالة، أو «كل الأعضاء»)؟ للحاسوب التابع دون اتصال:
    /// زبون لم يُعرف قراره يُسعَّر بالمستوى الأدنى إن كان التحقق ممكناً (قرار المالك 21 ديسمبر 2026).
    /// </summary>
    public async Task<bool> MayRequireVerificationAsync(Guid businessId, CancellationToken cancellationToken)
    {
        var set = await CachedRulesAsync(businessId, cancellationToken);
        var today = MembershipCalendar.Today();
        return set.AllMembers || set.Rules.Any(rule => MembershipRoutingRules.IsActiveOn(rule, today));
    }

    public async Task<MembershipRoutingDecision> DecideAsync(Guid businessId, Guid customerId, CancellationToken cancellationToken)
    {
        var set = await CachedRulesAsync(businessId, cancellationToken);
        // حالة العضوية تُذكر دائماً (حتى للمستثنى وبلا قواعد): زر «ربط الحساب» في البيع يعتمد عليها.
        var hasMembership = await membership.HasActiveIdentityAsync(customerId, cancellationToken);
        var none = MembershipRoutingDecision.None with { HasMembership = hasMembership };
        if (set.Excluded?.Contains(customerId) == true) return none;
        var today = MembershipCalendar.Today();
        var active = set.Rules.Where(rule => MembershipRoutingRules.IsActiveOn(rule, today)).ToArray();
        if (active.Length == 0 && !set.AllMembers) return none;
        if (active.Length == 0) return MembershipRoutingRules.WithAllMembers(none, hasMembership, set.AllMembers);
        IReadOnlyDictionary<int, CustomerRoutingFacts> facts;
        try
        {
            facts = await purchases.RoutingFactsAsync(businessId, customerId, active.Select(rule => rule.WindowDays), cancellationToken);
        }
        catch (SqlException exception)
        {
            logger.LogInformation(exception, "Membership routing facts were not readable for {Customer}.", customerId);
            facts = new Dictionary<int, CustomerRoutingFacts>();
        }

        string? priceCode = null;
        if (active.Any(rule => (rule.Conditions ?? []).Any(condition => condition.Kind == MembershipRoutingRules.CustomerType)))
        {
            try
            {
                priceCode = await CustomerPriceCodeAsync(customerId, cancellationToken);
            }
            catch (SqlException exception)
            {
                logger.LogInformation(exception, "Customer type was not readable for {Customer}.", customerId);
            }
        }

        return MembershipRoutingRules.WithAllMembers(
            MembershipRoutingRules.Decide(
                active,
                hasMembership,
                window => facts.TryGetValue(window, out var found) ? found : CustomerRoutingFacts.Empty,
                priceCode),
            hasMembership,
            set.AllMembers);
    }

    /// <summary>رمز تسعيرة الزبون (نوعه) من قاعدة هذا الجهاز، أو من المركز للجهاز التابع.</summary>
    private async Task<string?> CustomerPriceCodeAsync(Guid customerId, CancellationToken cancellationToken)
    {
        await using var connection = await purchases.OpenLocalAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT price.PriceCode
            FROM dbo.Customers AS customer
            INNER JOIN dbo.PriceTypes AS price ON price.PriceTypeID = customer.PriceTypeID
            WHERE customer.CustomerID = @id;
            """,
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = customerId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public const int PreviewLimit = 3000;

    /// <summary>
    /// «استعراض الزبائن»: كل الزبائن الذين تشملهم القواعد المفعّلة (كما هي في الشاشة قبل الحفظ)،
    /// محسوبة دفعة واحدة على المركز (فواتير VellPOS + أرشيف النظام القديم). فترة التفعيل لا تُطبَّق هنا
    /// حتى يرى المدير من ستشملهم القاعدة قبل بدايتها. المستثنون يظهرون معلَّمين.
    /// </summary>
    public async Task<(IReadOnlyList<MembershipRoutingPreviewRow> Rows, int Total)> PreviewAsync(
        Guid businessId,
        IReadOnlyList<MembershipRoutingRule> wanted,
        IReadOnlyList<Guid>? wantedExcluded,
        bool allMembers,
        CancellationToken cancellationToken)
    {
        var rules = MembershipRoutingRules.Validate(wanted)
            .Where(rule => rule.Enabled)
            .Select(rule => rule with { ActiveFrom = null, ActiveTo = null })
            .ToArray();
        var excluded = MembershipRoutingRules.ValidateExcluded(wantedExcluded).ToHashSet();
        if (rules.Length == 0 && !allMembers) return ([], 0);

        var (connection, _, _) = await purchases.OpenReadAsync(cancellationToken);
        await using var lease = connection;
        var customers = new Dictionary<Guid, (string? Number, string Name, string? PriceCode, string? PriceName)>();
        var anyCustomer = rules.Any(MembershipRoutingRules.CanMatchWithoutInvoices);
        var windows = rules.Select(rule => rule.WindowDays).Append(MembershipRoutingRules.DefaultWindowDays).Distinct().ToArray();
        var facts = new Dictionary<int, Dictionary<Guid, CustomerRoutingFacts>>();
        var profit = await CustomerPurchasesService.ProfitExpressionAsync(connection, cancellationToken);
        var legacy = await CustomerPurchasesService.TableExistsAsync(connection, "dbo.LegacySalesInvoices", cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var window in windows)
        {
            var byCustomer = new Dictionary<Guid, CustomerRoutingFacts>();
            await using (var command = new SqlCommand(
                $"""
                 SELECT sale.CustomerID, COUNT(*), COALESCE(SUM(sale.Total), 0), MIN(sale.CompletedAt), MAX(sale.CompletedAt),
                        {(profit is null ? "CAST(NULL AS decimal(19, 4))" : "SUM(lineProfit.Profit)")}
                 FROM dbo.Sales AS sale
                 {(profit is null ? "" : $"OUTER APPLY (SELECT SUM({profit}) AS Profit FROM dbo.SaleItems AS line WHERE line.SaleID = sale.SaleID) AS lineProfit")}
                 WHERE sale.Status = N'Completed' AND sale.BusinessID = @business AND sale.CompletedAt >= @since AND sale.CustomerID IS NOT NULL
                 GROUP BY sale.CustomerID;
                 """,
                connection))
            {
                command.CommandTimeout = 120;
                command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
                command.Parameters.Add("@since", SqlDbType.DateTime2).Value = now.AddDays(-window);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    byCustomer[reader.GetGuid(0)] = new CustomerRoutingFacts(
                        reader.GetInt32(1),
                        reader.GetDecimal(2),
                        reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                        reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                        reader.IsDBNull(4) ? null : reader.GetDateTime(4));
                }
            }

            if (legacy)
            {
                await using var archive = new SqlCommand(
                    """
                    SELECT invoice.CustomerID, COUNT(*), COALESCE(SUM(invoice.ItemsTotal), 0), COALESCE(SUM(invoice.ProfitTotal), 0),
                           MIN(COALESCE(invoice.SoldAtLocal, CAST(invoice.SaleDate AS datetime2(0)))),
                           MAX(COALESCE(invoice.SoldAtLocal, CAST(invoice.SaleDate AS datetime2(0))))
                    FROM dbo.LegacySalesInvoices AS invoice
                    WHERE invoice.BusinessID = @business AND invoice.SaleDate >= @sinceDate AND invoice.CustomerID IS NOT NULL
                    GROUP BY invoice.CustomerID;
                    """,
                    connection);
                archive.CommandTimeout = 120;
                archive.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
                archive.Parameters.Add("@sinceDate", SqlDbType.Date).Value = now.AddDays(-window).Date;
                await using var reader = await archive.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var id = reader.GetGuid(0);
                    var old = new CustomerRoutingFacts(
                        reader.GetInt32(1),
                        reader.GetDecimal(2),
                        reader.GetDecimal(3),
                        reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                        reader.IsDBNull(5) ? null : reader.GetDateTime(5));
                    byCustomer[id] = byCustomer.TryGetValue(id, out var found) ? found.Plus(old) : old;
                }
            }

            facts[window] = byCustomer;
        }

        var hasIdentityTable = await CustomerPurchasesService.TableExistsAsync(connection, "dbo.CustomerMembershipIdentities", cancellationToken);
        await using (var command = new SqlCommand(
            $"""
             SELECT customer.CustomerID, customer.CustomerNumber, customer.Name, price.PriceCode, price.PriceName,
                    {(hasIdentityTable ? "CASE WHEN EXISTS (SELECT 1 FROM dbo.CustomerMembershipIdentities AS identityRow WHERE identityRow.CustomerID = customer.CustomerID AND identityRow.Status = N'Active' AND identityRow.Provider = N'Wallet') THEN 1 ELSE 0 END" : "0")}
             FROM dbo.Customers AS customer
             LEFT JOIN dbo.PriceTypes AS price ON price.PriceTypeID = customer.PriceTypeID
             WHERE customer.BusinessID = @business AND customer.IsActive = 1;
             """,
            connection))
        {
            command.CommandTimeout = 120;
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var members = new HashSet<Guid>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                customers[id] = (
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4));
                if (reader.GetInt32(5) == 1) members.Add(id);
            }

            // زبون واحد بأكثر من بطاقة بنفس الرقم: تُجمع فواتيرها كما في البيع.
            var sameNumber = customers
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Number))
                .GroupBy(pair => pair.Value.Number!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .ToDictionary(group => group.Key, group => group.Select(pair => pair.Key).ToArray(), StringComparer.OrdinalIgnoreCase);

            CustomerRoutingFacts FactsFor(Guid id, int window)
            {
                var table = facts[window];
                var number = customers[id].Number?.Trim();
                if (number is not null && sameNumber.TryGetValue(number, out var ids))
                {
                    return ids.Aggregate(CustomerRoutingFacts.Empty, (sum, other) => table.TryGetValue(other, out var found) ? sum.Plus(found) : sum);
                }

                return table.TryGetValue(id, out var own) ? own : CustomerRoutingFacts.Empty;
            }

            var withInvoices = facts.Values.SelectMany(table => table.Keys).ToHashSet();
            var widest = windows.Max();
            var rows = new List<MembershipRoutingPreviewRow>();
            foreach (var (id, customer) in customers)
            {
                if (!anyCustomer && !(allMembers && members.Contains(id)) && !withInvoices.Contains(id)
                    && !(customer.Number is string number && sameNumber.TryGetValue(number.Trim(), out var ids) && ids.Any(withInvoices.Contains)))
                {
                    continue;
                }

                var decision = MembershipRoutingRules.WithAllMembers(
                    MembershipRoutingRules.Decide(rules, members.Contains(id), window => FactsFor(id, window), customer.PriceCode),
                    members.Contains(id),
                    allMembers);
                if (decision.Action == MembershipRoutingRules.ActionNone) continue;
                var shown = FactsFor(id, widest);
                rows.Add(new MembershipRoutingPreviewRow(
                    id, customer.Number, customer.Name, customer.PriceName, members.Contains(id),
                    decision.Action, decision.Required, decision.RuleName, shown.Count, decimal.Round(shown.Total, 2), excluded.Contains(id)));
            }

            var ordered = rows
                .OrderBy(row => row.Excluded)
                .ThenByDescending(row => row.Total)
                .ThenBy(row => row.Name, StringComparer.CurrentCulture)
                .ToList();
            // المستثنون يظهرون دائماً حتى يمكن إلغاء استثنائهم.
            var shownRows = ordered.Where(row => !row.Excluded).Take(PreviewLimit).Concat(ordered.Where(row => row.Excluded)).ToArray();
            return (shownRows, ordered.Count);
        }
    }

    private async Task<MembershipRoutingRuleSet> CachedRulesAsync(Guid businessId, CancellationToken cancellationToken)
    {
        if (Cache.TryGetValue(businessId, out var cached) && DateTime.UtcNow - cached.At < CacheLifetime) return cached.Set;
        var set = await RulesAsync(businessId, cancellationToken);
        Cache[businessId] = (DateTime.UtcNow, set);
        return set;
    }

    // ------------------------------------------------------------------
    // القواعد
    // ------------------------------------------------------------------

    public async Task<MembershipRoutingRuleSet> RulesAsync(Guid businessId, CancellationToken cancellationToken)
    {
        await using var local = await purchases.OpenLocalAsync(cancellationToken);
        var central = await purchases.OpenCentralAsync(cancellationToken);
        if (central is not null)
        {
            await using (central)
            {
                try
                {
                    await CopyNewestFromCentralAsync(central, local, businessId, cancellationToken);
                }
                catch (SqlException exception)
                {
                    logger.LogInformation(exception, "Central membership routing rules were not readable; using the branch copy.");
                }
            }
        }

        return await ReadNewestAsync(local, businessId, cancellationToken)
            ?? new MembershipRoutingRuleSet([], true, null, null, [], true);
    }

    public async Task<object> SaveAsync(PosDeviceContext actor, IReadOnlyList<MembershipRoutingRule> wanted, IReadOnlyList<Guid>? wantedExcluded, bool allMembers, CancellationToken cancellationToken, bool continueWithDiscount = true)
    {
        var rules = MembershipRoutingRules.Validate(wanted);
        var excluded = MembershipRoutingRules.ValidateExcluded(wantedExcluded);
        var json = MembershipRoutingRules.SerializeDocument(rules, excluded, allMembers, continueWithDiscount);
        await using var branch = await purchases.OpenLocalAsync(cancellationToken);
        if (!await CustomerPurchasesService.TableExistsAsync(branch, "dbo.MembershipRoutingRules", cancellationToken))
        {
            throw new MembershipRoutingException("قاعدة هذا الفرع لم تُحدَّث بعد لتوجيه التحقق (الترحيل 075).");
        }

        var id = Guid.NewGuid();
        Cache.TryRemove(actor.BusinessId, out _);
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null)
        {
            // الجهاز التابع بلا قاعدة: تُكتب القواعد على المركز مباشرة.
            await using var direct = (SqlTransaction)await branch.BeginTransactionAsync(cancellationToken);
            await InsertAsync(branch, direct, id, actor.BusinessId, json, actor.UserId, actor.DisplayName, "Branch", relayed: true, DateTime.UtcNow, cancellationToken);
            await direct.CommitAsync(cancellationToken);
            return new { ruleSetId = id, relayed = true, message = "تم حفظ قواعد توجيه التحقق على الإدارة المركزية." };
        }

        await using (var transaction = (SqlTransaction)await branch.BeginTransactionAsync(cancellationToken))
        {
            await InsertAsync(branch, transaction, id, actor.BusinessId, json, actor.UserId, actor.DisplayName, "Branch", relayed: false, DateTime.UtcNow, cancellationToken);
            await BranchOperationLog.EnqueueAsync(branch, transaction, new BranchOperationDraft(
                id,
                OperationType,
                id.ToString("N"),
                $"قواعد توجيه التحقق — {rules.Length} قاعدة",
                "MembershipRoutingRules",
                id,
                actor.BranchId,
                actor.UserId,
                actor.StationId), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var relayed = false;
        var central = await purchases.OpenCentralAsync(cancellationToken);
        if (central is not null)
        {
            await using (central)
            {
                try
                {
                    relayed = await RelayAsync(central, branch, id, cancellationToken);
                }
                catch (SqlException exception)
                {
                    logger.LogInformation(exception, "Membership routing rules {Id} stay queued for relay.", id);
                }
            }
        }
        else if (await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken) is null)
        {
            await BranchOperationLog.MarkAsync(branch, null, id, "Completed", "جهاز منفرد: حُفظت القواعد على هذا الجهاز فقط.", cancellationToken);
        }

        return new
        {
            ruleSetId = id,
            relayed,
            message = relayed ? "تم حفظ قواعد توجيه التحقق ووصلت إلى الإدارة المركزية." : "تم حفظ قواعد توجيه التحقق على هذا الجهاز.",
        };
    }

    public static async Task<string?> RelayLoggedAsync(SqlConnection central, SqlConnection branch, CancellationToken cancellationToken)
    {
        Guid id;
        await using (var read = new SqlCommand(
            """
            SELECT TOP (1) OperationID FROM dbo.BranchOperationLog
            WHERE Status NOT IN (N'Completed', N'Cancelled') AND OperationType = @type
            ORDER BY Serial;
            """,
            branch))
        {
            read.Parameters.Add("@type", SqlDbType.NVarChar, 40).Value = OperationType;
            if (await read.ExecuteScalarAsync(cancellationToken) is not Guid found) return null;
            id = found;
        }

        try
        {
            return await RelayAsync(central, branch, id, cancellationToken) ? "Completed" : "Blocked";
        }
        catch (SqlException exception) when (exception.Number == 208)
        {
            await BranchOperationLog.MarkAsync(branch, null, id, "Blocked", "جدول توجيه التحقق غير موجود على المركز بعد (الترحيل 068).", cancellationToken);
            return "Blocked";
        }
    }

    private static async Task<bool> RelayAsync(SqlConnection central, SqlConnection branch, Guid id, CancellationToken cancellationToken)
    {
        var row = await ReadRowAsync(branch, id, cancellationToken);
        if (row is null)
        {
            await BranchOperationLog.MarkAsync(branch, null, id, "Blocked", "قواعد توجيه التحقق غير موجودة على هذا الفرع.", cancellationToken);
            return false;
        }

        await using (var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken))
        {
            await InsertAsync(central, transaction, id, row.BusinessId, row.Json, row.UserId, row.UserName, "Branch", relayed: true, row.CreatedAt, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await using (var mark = new SqlCommand("UPDATE dbo.MembershipRoutingRules SET RelayedAt = SYSUTCDATETIME() WHERE RuleSetID = @id AND RelayedAt IS NULL;", branch))
        {
            mark.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        await BranchOperationLog.MarkAsync(branch, null, id, "Completed", "تم ترحيل قواعد توجيه التحقق إلى المركز.", cancellationToken);
        return true;
    }

    private static async Task CopyNewestFromCentralAsync(SqlConnection central, SqlConnection local, Guid businessId, CancellationToken cancellationToken)
    {
        if (!await CustomerPurchasesService.TableExistsAsync(central, "dbo.MembershipRoutingRules", cancellationToken)
            || !await CustomerPurchasesService.TableExistsAsync(local, "dbo.MembershipRoutingRules", cancellationToken))
        {
            return;
        }

        Guid? newest;
        await using (var read = new SqlCommand(
            "SELECT TOP (1) RuleSetID FROM dbo.MembershipRoutingRules WHERE BusinessID = @business ORDER BY CreatedAt DESC, RuleSetID DESC;",
            central))
        {
            read.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            newest = await read.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        if (newest is null) return;
        var row = await ReadRowAsync(central, newest.Value, cancellationToken);
        if (row is null) return;
        await using var transaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken);
        await InsertAsync(local, transaction, newest.Value, businessId, row.Json, row.UserId, row.UserName, "Central", relayed: true, row.CreatedAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private sealed record Row(Guid BusinessId, string Json, Guid? UserId, string? UserName, DateTime CreatedAt);

    private static async Task<Row?> ReadRowAsync(SqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT BusinessID, RulesJson, CreatedByUserID, CreatedByName, CreatedAt FROM dbo.MembershipRoutingRules WHERE RuleSetID = @id;",
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new Row(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetDateTime(4));
    }

    private static async Task<MembershipRoutingRuleSet?> ReadNewestAsync(SqlConnection connection, Guid businessId, CancellationToken cancellationToken)
    {
        if (!await CustomerPurchasesService.TableExistsAsync(connection, "dbo.MembershipRoutingRules", cancellationToken)) return null;
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) RulesJson, CreatedAt, CreatedByName
            FROM dbo.MembershipRoutingRules
            WHERE BusinessID = @business
            ORDER BY CreatedAt DESC, RuleSetID DESC;
            """,
            connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var document = MembershipRoutingRules.DeserializeDocument(reader.GetString(0));
        return new MembershipRoutingRuleSet(
            document.Rules ?? [],
            false,
            DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            document.Excluded ?? [],
            document.AllMembers ?? true,
            document.ContinueWithDiscount ?? true);
    }

    private static async Task InsertAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid id,
        Guid businessId,
        string json,
        Guid? userId,
        string? userName,
        string source,
        bool relayed,
        DateTime createdAt,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.MembershipRoutingRules WITH (UPDLOCK, HOLDLOCK) WHERE RuleSetID = @id)
                INSERT INTO dbo.MembershipRoutingRules
                    (RuleSetID, BusinessID, RulesJson, CreatedAt, CreatedByUserID, CreatedByName, Source, RelayedAt)
                VALUES
                    (@id, @business, @json, @created, @user, @userName, @source,
                     CASE WHEN @relayed = 1 THEN SYSUTCDATETIME() ELSE NULL END);
            """,
            connection,
            transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = json;
        command.Parameters.Add("@created", SqlDbType.DateTime2).Value = createdAt;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = (object?)userId ?? DBNull.Value;
        command.Parameters.Add("@userName", SqlDbType.NVarChar, 200).Value = (object?)userName ?? DBNull.Value;
        command.Parameters.Add("@source", SqlDbType.NVarChar, 20).Value = source;
        command.Parameters.Add("@relayed", SqlDbType.Bit).Value = relayed;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
