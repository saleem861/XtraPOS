using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

/// <summary>من قام بعملية يدوية: اسمه وعنوانه، للسجل.</summary>
public sealed record Actor(string Name, string? Address);

/// <summary>الباقات والعروض ومواعيد التذكير. يديرها المالك وحده، وكل تعديل يُسجَّل قبل وبعد.</summary>
public sealed class PortalCatalog(PlatformDatabase platform)
{
    private const string PlanColumns =
        "PlanID, NameAr, NameEn, Kind, Months, Currency, PriceMinor, IncludedBranches, IncludedDevices, MaxBranches, MaxDevices, ExtraBranchMinor, ExtraDeviceMinor, SetupMinor, FeaturesAr, FeaturesEn, IsActive, SortOrder";

    private static Plan ReadPlan(SqlDataReader row) => new(
        row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt32(4), row.GetString(5), row.GetInt64(6),
        row.GetInt32(7), row.GetInt32(8), row.GetInt32(9), row.GetInt32(10), row.GetInt64(11), row.GetInt64(12), row.GetInt64(13),
        row.Text(14), row.Text(15), row.GetBoolean(16), row.GetInt32(17));

    public async Task<IReadOnlyList<Plan>> PlansAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null, $"SELECT {PlanColumns} FROM dbo.SubscriptionPlans ORDER BY SortOrder, PriceMinor;", ReadPlan, cancellationToken);
    }

    internal static Task<Plan?> PlanAsync(SqlConnection connection, SqlTransaction? transaction, Guid planId, CancellationToken cancellationToken) =>
        PortalSql.FirstAsync(connection, transaction, $"SELECT {PlanColumns} FROM dbo.SubscriptionPlans WHERE PlanID = @id;", ReadPlan, cancellationToken, ("id", planId));

    public async Task<Guid> SavePlanAsync(Plan input, string? reason, Actor actor, CancellationToken cancellationToken)
    {
        var plan = input with
        {
            PlanId = input.PlanId == Guid.Empty ? Guid.NewGuid() : input.PlanId,
            NameAr = (input.NameAr ?? "").Trim(),
            NameEn = (input.NameEn ?? "").Trim(),
            Kind = PlatformRules.NormalizeKind(input.Kind) ?? "",
            Currency = (input.Currency ?? "").Trim().ToUpperInvariant(),
            FeaturesAr = PortalSql.Clip(input.FeaturesAr, 1000),
            FeaturesEn = PortalSql.Clip(input.FeaturesEn, 1000),
        };
        if (plan.NameAr.Length is 0 or > 100 || plan.NameEn.Length is 0 or > 100) throw new PlatformException("اكتب اسم الباقة بالعربية والإنجليزية.");
        if (plan.Kind.Length == 0) throw new PlatformException("اختر نوع الباقة: فرع مستقل أو مركزي.");
        if (plan.Months is < 1 or > 60) throw new PlatformException("مدة الباقة من شهر إلى 60 شهراً.");
        if (plan.Currency is not ("ILS" or "USD" or "JOD")) throw new PlatformException("العملة: شيكل أو دولار أو دينار.");
        if (plan.PriceMinor is <= 0 or > 100_000_000 || plan.ExtraBranchMinor is < 0 or > 100_000_000 || plan.ExtraDeviceMinor is < 0 or > 100_000_000 || plan.SetupMinor is < 0 or > 100_000_000)
        {
            throw new PlatformException("السعر غير صالح.");
        }

        if (plan.IncludedBranches < 1 || plan.IncludedDevices < 1 || plan.MaxBranches < plan.IncludedBranches || plan.MaxDevices < plan.IncludedDevices
            || !PlatformRules.IsValidLimit(plan.MaxBranches) || !PlatformRules.IsValidLimit(plan.MaxDevices)
            || (plan.Kind == PlatformRules.KindStandalone && plan.MaxBranches != 1))
        {
            throw new PlatformException("حدود الفروع والأجهزة غير صالحة. الباقة المستقلة لفرع واحد فقط.");
        }

        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var before = await PlanAsync(connection, transaction, plan.PlanId, cancellationToken);
        if (before is null && input.PlanId != Guid.Empty) throw new PlatformException("الباقة غير موجودة.", StatusCodes.Status404NotFound);
        await PortalSql.ExecuteAsync(connection, transaction,
            before is null
                ? $"""
                  INSERT INTO dbo.SubscriptionPlans ({PlanColumns})
                  VALUES (@id, @ar, @en, @kind, @months, @currency, @price, @includedBranches, @includedDevices, @maxBranches, @maxDevices, @extraBranch, @extraDevice, @setup, @featuresAr, @featuresEn, @active, @sort);
                  """
                : """
                  UPDATE dbo.SubscriptionPlans SET NameAr = @ar, NameEn = @en, Kind = @kind, Months = @months, Currency = @currency, PriceMinor = @price,
                      IncludedBranches = @includedBranches, IncludedDevices = @includedDevices, MaxBranches = @maxBranches, MaxDevices = @maxDevices,
                      ExtraBranchMinor = @extraBranch, ExtraDeviceMinor = @extraDevice, SetupMinor = @setup, FeaturesAr = @featuresAr, FeaturesEn = @featuresEn,
                      IsActive = @active, SortOrder = @sort, UpdatedAt = SYSUTCDATETIME()
                  WHERE PlanID = @id;
                  """,
            cancellationToken,
            ("id", plan.PlanId), ("ar", plan.NameAr), ("en", plan.NameEn), ("kind", plan.Kind), ("months", plan.Months), ("currency", plan.Currency), ("price", plan.PriceMinor),
            ("includedBranches", plan.IncludedBranches), ("includedDevices", plan.IncludedDevices), ("maxBranches", plan.MaxBranches), ("maxDevices", plan.MaxDevices),
            ("extraBranch", plan.ExtraBranchMinor), ("extraDevice", plan.ExtraDeviceMinor), ("setup", plan.SetupMinor),
            ("featuresAr", plan.FeaturesAr), ("featuresEn", plan.FeaturesEn), ("active", plan.IsActive), ("sort", plan.SortOrder));
        await AdminLog.WriteAsync(connection, transaction, actor, "PlanSaved", plan.PlanId.ToString(), reason, before, plan, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return plan.PlanId;
    }

    public async Task<IReadOnlyList<Offer>> OffersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await OffersAsync(connection, null, cancellationToken);
    }

    internal static async Task<List<Offer>> OffersAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken) =>
        await PortalSql.QueryAsync(connection, transaction,
            "SELECT OfferID, Name, Code, PlanID, AppliesTo, DiscountBasisPoints, StartsAt, EndsAt, IsActive FROM dbo.SubscriptionOffers ORDER BY EndsAt DESC;",
            row => new Offer(row.GetGuid(0), row.GetString(1), row.Text(2), row.Id(3), row.GetString(4), row.GetInt32(5), row.Time(6), row.Time(7), row.GetBoolean(8)),
            cancellationToken);

    public async Task<Guid> SaveOfferAsync(Offer input, string? reason, Actor actor, CancellationToken cancellationToken)
    {
        var offer = input with
        {
            OfferId = input.OfferId == Guid.Empty ? Guid.NewGuid() : input.OfferId,
            Name = (input.Name ?? "").Trim(),
            Code = PortalSql.Clip(input.Code, 40)?.ToUpperInvariant(),
            StartsAt = input.StartsAt.ToUniversalTime(),
            EndsAt = input.EndsAt.ToUniversalTime(),
        };
        if (offer.Name.Length is 0 or > 100) throw new PlatformException("اكتب اسم العرض.");
        if (offer.AppliesTo is not ("Any" or "New" or "Renewal")) throw new PlatformException("اختر لمن العرض: جديد أو تجديد أو الكل.");
        if (offer.DiscountBasisPoints is < 1 or > 9000) throw new PlatformException("الخصم من 0.01% إلى 90%.");
        if (offer.EndsAt <= offer.StartsAt) throw new PlatformException("نهاية العرض قبل بدايته.");
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var before = (await OffersAsync(connection, transaction, cancellationToken)).FirstOrDefault(item => item.OfferId == offer.OfferId);
        if (before is null && input.OfferId != Guid.Empty) throw new PlatformException("العرض غير موجود.", StatusCodes.Status404NotFound);
        try
        {
            await PortalSql.ExecuteAsync(connection, transaction,
                before is null
                    ? """
                      INSERT INTO dbo.SubscriptionOffers (OfferID, Name, Code, PlanID, AppliesTo, DiscountBasisPoints, StartsAt, EndsAt, IsActive)
                      VALUES (@id, @name, @code, @plan, @applies, @discount, @starts, @ends, @active);
                      """
                    : """
                      UPDATE dbo.SubscriptionOffers SET Name = @name, Code = @code, PlanID = @plan, AppliesTo = @applies, DiscountBasisPoints = @discount,
                          StartsAt = @starts, EndsAt = @ends, IsActive = @active WHERE OfferID = @id;
                      """,
                cancellationToken,
                ("id", offer.OfferId), ("name", offer.Name), ("code", offer.Code), ("plan", offer.PlanId), ("applies", offer.AppliesTo),
                ("discount", offer.DiscountBasisPoints), ("starts", offer.StartsAt), ("ends", offer.EndsAt), ("active", offer.IsActive));
        }
        catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
        {
            throw new PlatformException("رمز العرض مستعمل في عرض آخر.", StatusCodes.Status409Conflict);
        }
        catch (SqlException exception) when (exception.Number == 547)
        {
            throw new PlatformException("الباقة غير موجودة.");
        }

        await AdminLog.WriteAsync(connection, transaction, actor, "OfferSaved", offer.OfferId.ToString(), reason, before, offer, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return offer.OfferId;
    }

    public async Task<IReadOnlyList<int>> NoticeDaysAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return ParseDays(await PortalSql.ScalarAsync<string>(connection, null, "SELECT SettingValue FROM dbo.PlatformSettings WHERE SettingKey = N'RenewalNoticeDays';", cancellationToken));
    }

    public async Task SaveNoticeDaysAsync(IReadOnlyList<int> days, Actor actor, CancellationToken cancellationToken)
    {
        var clean = days.Distinct().OrderDescending().ToList();
        if (clean.Count is 0 or > 10 || clean.Any(day => day is < 0 or > 180)) throw new PlatformException("مواعيد التذكير من 0 إلى 180 يوماً، وبحد أقصى 10 مواعيد.");
        await using var connection = await platform.OpenAsync(cancellationToken);
        var before = await NoticeDaysAsync(cancellationToken);
        await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.PlatformSettings SET SettingValue = @value WHERE SettingKey = N'RenewalNoticeDays';",
            cancellationToken, ("value", string.Join(',', clean)));
        await AdminLog.WriteAsync(connection, null, actor, "NoticeDaysSaved", null, null, before, clean, cancellationToken);
    }

    private static List<int> ParseDays(string? value) =>
        (value ?? "30,7,1").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(item => int.Parse(item, CultureInfo.InvariantCulture)).ToList();
}

/// <summary>سجلا الإدارة والمال. إضافة فقط (تمنع قاعدة البيانات التعديل والحذف).</summary>
public static class AdminLog
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string? Serialize(object? value) => value is null ? null : System.Text.Json.JsonSerializer.Serialize(value, Json);

    public static Task WriteAsync(SqlConnection connection, SqlTransaction? transaction, Actor actor, string action, string? target, string? reason, object? before, object? after, CancellationToken cancellationToken) =>
        PortalSql.ExecuteAsync(connection, transaction,
            "INSERT INTO dbo.AdminAudit (Actor, Action, TargetID, Reason, BeforeJson, AfterJson, Address) VALUES (@actor, @action, @target, @reason, @before, @after, @address);",
            cancellationToken, ("actor", PortalSql.Clip(actor.Name, 120)), ("action", action), ("target", target), ("reason", PortalSql.Clip(reason, 500)),
            ("before", Serialize(before)), ("after", Serialize(after)), ("address", PortalSql.Clip(actor.Address, 64)));

    public static Task LedgerAsync(SqlConnection connection, SqlTransaction? transaction, string type, Guid? orderId, Guid? paymentId, long? amountMinor, string? currency, string actor, string? detail, CancellationToken cancellationToken) =>
        PortalSql.ExecuteAsync(connection, transaction,
            "INSERT INTO dbo.FinancialLedger (EntryType, OrderID, PaymentID, AmountMinor, Currency, Actor, Detail) VALUES (@type, @order, @payment, @amount, @currency, @actor, @detail);",
            cancellationToken, ("type", type), ("order", orderId), ("payment", paymentId), ("amount", amountMinor), ("currency", currency),
            ("actor", PortalSql.Clip(actor, 120)), ("detail", PortalSql.Clip(detail, 1000)));
}
