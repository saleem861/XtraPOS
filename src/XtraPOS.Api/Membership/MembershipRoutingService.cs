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
    string? UpdatedByName);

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

    public async Task<MembershipRoutingDecision> DecideAsync(Guid businessId, Guid customerId, CancellationToken cancellationToken)
    {
        var set = await CachedRulesAsync(businessId, cancellationToken);
        var active = set.Rules.Where(rule => rule.Enabled).ToArray();
        if (active.Length == 0) return MembershipRoutingDecision.None;
        var hasMembership = await membership.HasActiveIdentityAsync(customerId, cancellationToken);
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

        return MembershipRoutingRules.Decide(active, hasMembership, window => facts.TryGetValue(window, out var found) ? found : CustomerRoutingFacts.Empty);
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
            ?? new MembershipRoutingRuleSet([], true, null, null);
    }

    public async Task<object> SaveAsync(PosDeviceContext actor, IReadOnlyList<MembershipRoutingRule> wanted, CancellationToken cancellationToken)
    {
        var rules = MembershipRoutingRules.Validate(wanted);
        var json = MembershipRoutingRules.Serialize(rules);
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
        return new MembershipRoutingRuleSet(
            MembershipRoutingRules.Deserialize(reader.GetString(0)),
            false,
            DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
            reader.IsDBNull(2) ? null : reader.GetString(2));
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
