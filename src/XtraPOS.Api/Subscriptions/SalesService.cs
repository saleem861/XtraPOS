using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Data;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Subscriptions;

public sealed record SalesLead(Guid LeadId, Guid SalespersonId, string Salesperson, string CompanyName, string? Phone, string? Note, Guid? PlanId, int? Branches, int? Devices, DateTime? LinkExpiresAt, string Stage, DateTime CreatedAt);
public sealed record LeadInput(Guid? LeadId, string? CompanyName, string? Phone, string? Note, Guid? PlanId, int? Branches, int? Devices);
public sealed record SalesCustomer(string CompanyName, long OrderNumber, string OrderType, string Status, string? PaymentStatus, long AmountMinor, string Currency, DateTime CreatedAt, DateOnly? ExpiresAt, bool Activated, string Salesperson);
public sealed record SalesCommission(Guid OrderId, long OrderNumber, string CompanyName, Guid SalespersonId, string Salesperson, long AmountMinor, string Currency, string Status, DateTime CreatedAt, DateTime? PaidAt);
public sealed record SalesUser(Guid Id, string Username, string? DisplayName, string Role, bool IsActive, int CommissionBasisPoints, IReadOnlyList<string> Permissions, DateTime? LastLoginAt, int Passkeys);
public sealed record SalesUserInput(Guid? Id, string? Username, string? DisplayName, string? Password, bool IsActive, int CommissionBasisPoints, IReadOnlyList<string>? Permissions, string? Reason);
public sealed record SalesLinkView(string CompanyName, Guid? PlanId, int? Branches, int? Devices);

/// <summary>
/// عمل موظف المبيعات. salesperson = null يعني المالك (يرى الجميع)؛ وغيره لا يصل إلا إلى سطوره، والشرط داخل كل استعلام.
/// لا سعر ولا خصم ولا مدة ولا إصدار هنا: الرابط يحمل اختياراً مقترحاً فقط والسعر من الخادم.
/// </summary>
public sealed class SalesService(PlatformDatabase platform, PasswordService passwords, IOptions<SubscriptionOptions> options)
{
    public const int LinkDays = 14;
    public static readonly IReadOnlyList<string> AllPermissions = ["Leads", "Customers", "Commissions"];

    public async Task<IReadOnlyList<SalesLead>> LeadsAsync(Guid? salesperson, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null,
            """
            SELECT TOP (500) lead.LeadID, lead.SalespersonID, ISNULL(seller.DisplayName, seller.Username), lead.CompanyName, lead.Phone, lead.Note, lead.PlanID, lead.Branches, lead.Devices, lead.LinkExpiresAt,
                CASE WHEN EXISTS (SELECT 1 FROM dbo.SubscriptionOrders AS item JOIN dbo.Subscriptions AS sub ON sub.SubscriptionID = item.SubscriptionID JOIN dbo.Licenses AS license ON license.LicenseID = sub.LicenseID
                                  WHERE item.LeadID = lead.LeadID AND license.ActivatedAt IS NOT NULL) THEN N'Activated'
                     WHEN EXISTS (SELECT 1 FROM dbo.SubscriptionOrders WHERE LeadID = lead.LeadID AND Status IN (N'Paid', N'Fulfilled')) THEN N'Paid'
                     WHEN EXISTS (SELECT 1 FROM dbo.SubscriptionOrders WHERE LeadID = lead.LeadID) THEN N'Ordered'
                     WHEN lead.LinkHash IS NOT NULL THEN N'LinkSent' ELSE N'New' END,
                lead.CreatedAt
            FROM dbo.SalesLeads AS lead JOIN dbo.VendorUsers AS seller ON seller.VendorUserID = lead.SalespersonID
            WHERE @seller IS NULL OR lead.SalespersonID = @seller ORDER BY lead.CreatedAt DESC;
            """,
            row => new SalesLead(row.GetGuid(0), row.GetGuid(1), row.GetString(2), row.GetString(3), row.Text(4), row.Text(5), row.Id(6), row.IsDBNull(7) ? null : row.GetInt32(7), row.IsDBNull(8) ? null : row.GetInt32(8), row.TimeOrNull(9), row.GetString(10), row.Time(11)),
            cancellationToken, ("seller", salesperson));
    }

    public async Task<Guid> SaveLeadAsync(Guid userId, Guid? salesperson, LeadInput input, CancellationToken cancellationToken)
    {
        var company = (input.CompanyName ?? "").Trim();
        if (company.Length is < 2 or > 200) throw new PlatformException("اكتب اسم الشركة أو المحل.");
        if (input.Branches is < 1 or > PlatformRules.MaxLimit || input.Devices is < 1 or > PlatformRules.MaxLimit) throw new PlatformException("عدد الفروع أو الأجهزة غير صالح.");
        await using var connection = await platform.OpenAsync(cancellationToken);
        var id = input.LeadId ?? Guid.NewGuid();
        var values = new (string, object?)[]
        {
            ("id", id), ("user", userId), ("seller", salesperson), ("company", company), ("phone", PortalSql.Clip(input.Phone, 30)), ("note", PortalSql.Clip(input.Note, 500)),
            ("plan", input.PlanId), ("branches", input.Branches), ("devices", input.Devices),
        };
        var saved = await PortalSql.ExecuteAsync(connection, null,
            input.LeadId is null
                ? "INSERT INTO dbo.SalesLeads (LeadID, SalespersonID, CompanyName, Phone, Note, PlanID, Branches, Devices) VALUES (@id, @user, @company, @phone, @note, @plan, @branches, @devices);"
                : """
                  UPDATE dbo.SalesLeads SET CompanyName = @company, Phone = @phone, Note = @note, PlanID = @plan, Branches = @branches, Devices = @devices
                  WHERE LeadID = @id AND (@seller IS NULL OR SalespersonID = @seller);
                  """,
            cancellationToken, values);
        return saved > 0 ? id : throw new PlatformException("العميل المحتمل غير موجود.", StatusCodes.Status404NotFound);
    }

    /// <summary>رابط الاشتراك والدفع لعميل محتمل. رابط جديد يبطل السابق، ومدته 14 يوماً.</summary>
    public async Task<(string Url, DateTime ExpiresAt)> CreateLinkAsync(Guid leadId, Guid? salesperson, CancellationToken cancellationToken)
    {
        var token = PortalTokens.New();
        var until = DateTime.UtcNow.AddDays(LinkDays);
        await using var connection = await platform.OpenAsync(cancellationToken);
        var updated = await PortalSql.ExecuteAsync(connection, null,
            "UPDATE dbo.SalesLeads SET LinkHash = @hash, LinkExpiresAt = @until WHERE LeadID = @id AND (@seller IS NULL OR SalespersonID = @seller);",
            cancellationToken, ("hash", PortalTokens.Hash(token)), ("until", until), ("id", leadId), ("seller", salesperson));
        if (updated == 0) throw new PlatformException("العميل المحتمل غير موجود.", StatusCodes.Status404NotFound);
        return ($"{options.Value.PublicOrigin.TrimEnd('/')}/account?offer={token}", until);
    }

    public async Task<SalesLinkView?> OpenLinkAsync(string token, CancellationToken cancellationToken)
    {
        if (token.Length > 100) return null;
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.FirstAsync(connection, null, "SELECT CompanyName, PlanID, Branches, Devices FROM dbo.SalesLeads WHERE LinkHash = @hash AND LinkExpiresAt > SYSUTCDATETIME();",
            row => new SalesLinkView(row.GetString(0), row.Id(1), row.IsDBNull(2) ? null : row.GetInt32(2), row.IsDBNull(3) ? null : row.GetInt32(3)), cancellationToken, ("hash", PortalTokens.Hash(token)));
    }

    public async Task<IReadOnlyList<SalesCustomer>> CustomersAsync(Guid salesperson, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null,
            """
            SELECT TOP (500) item.CompanyName, item.OrderNumber, item.OrderType, item.Status, payment.Status, item.AmountMinor, item.Currency, item.CreatedAt, license.ExpiresAt, license.ActivatedAt, ISNULL(seller.DisplayName, seller.Username)
            FROM dbo.SubscriptionOrders AS item
            JOIN dbo.PortalAccounts AS account ON account.AccountID = item.AccountID
            JOIN dbo.VendorUsers AS seller ON seller.VendorUserID = @seller
            LEFT JOIN dbo.Subscriptions AS sub ON sub.SubscriptionID = item.SubscriptionID
            LEFT JOIN dbo.Licenses AS license ON license.LicenseID = sub.LicenseID
            OUTER APPLY (SELECT TOP (1) Status FROM dbo.SubscriptionPayments WHERE OrderID = item.OrderID ORDER BY CreatedAt DESC) AS payment
            WHERE item.SalespersonID = @seller OR (item.SalespersonID IS NULL AND account.SalespersonID = @seller)
            ORDER BY item.OrderNumber DESC;
            """,
            row => new SalesCustomer(row.GetString(0), row.GetInt64(1), row.GetString(2), row.GetString(3), row.Text(4), row.GetInt64(5), row.GetString(6), row.Time(7), row.Day(8), !row.IsDBNull(9), row.GetString(10)),
            cancellationToken, ("seller", salesperson));
    }

    public async Task<IReadOnlyList<SalesCommission>> CommissionsAsync(Guid? salesperson, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null,
            """
            SELECT TOP (500) due.OrderID, item.OrderNumber, item.CompanyName, due.SalespersonID, ISNULL(seller.DisplayName, seller.Username), due.AmountMinor, due.Currency, due.Status, due.CreatedAt, due.PaidAt
            FROM dbo.SalesCommissions AS due JOIN dbo.SubscriptionOrders AS item ON item.OrderID = due.OrderID JOIN dbo.VendorUsers AS seller ON seller.VendorUserID = due.SalespersonID
            WHERE @seller IS NULL OR due.SalespersonID = @seller ORDER BY due.CreatedAt DESC;
            """,
            row => new SalesCommission(row.GetGuid(0), row.GetInt64(1), row.GetString(2), row.GetGuid(3), row.GetString(4), row.GetInt64(5), row.GetString(6), row.GetString(7), row.Time(8), row.TimeOrNull(9)),
            cancellationToken, ("seller", salesperson));
    }

    public async Task PayCommissionAsync(Guid orderId, Actor actor, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        if (await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SalesCommissions SET Status = N'Paid', PaidAt = SYSUTCDATETIME() WHERE OrderID = @id AND Status = N'Due';", cancellationToken, ("id", orderId)) == 0)
        {
            throw new PlatformException("العمولة مدفوعة أو ملغاة.", StatusCodes.Status409Conflict);
        }

        await AdminLog.WriteAsync(connection, transaction, actor, "CommissionPaid", orderId.ToString(), null, new { Status = "Due" }, new { Status = "Paid" }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- الموظفون (المالك)

    public async Task<IReadOnlyList<SalesUser>> UsersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await UsersAsync(connection, null, cancellationToken);
    }

    private static async Task<List<SalesUser>> UsersAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken) =>
        await PortalSql.QueryAsync(connection, transaction,
            """
            SELECT VendorUserID, Username, DisplayName, Role, IsActive, CommissionBasisPoints, SalesPermissions, LastLoginAt, (SELECT COUNT(*) FROM dbo.VendorPasskeys AS item WHERE item.VendorUserID = users.VendorUserID)
            FROM dbo.VendorUsers AS users ORDER BY Role, Username;
            """,
            row => new SalesUser(row.GetGuid(0), row.GetString(1), row.Text(2), row.GetString(3), row.GetBoolean(4), row.GetInt32(5), row.GetString(6).Split(',', StringSplitOptions.RemoveEmptyEntries), row.TimeOrNull(7), row.GetInt32(8)),
            cancellationToken);

    /// <summary>ينشئ موظف مبيعات أو يعدّله. لا يُنشأ مالك من هنا ولا يُعدَّل: ذلك أمر على الخادم.</summary>
    public async Task<Guid> SaveUserAsync(SalesUserInput input, Actor actor, CancellationToken cancellationToken)
    {
        if (input.CommissionBasisPoints is < 0 or > 5000) throw new PlatformException("العمولة من 0% إلى 50%.");
        var permissions = string.Join(',', (input.Permissions ?? []).Where(AllPermissions.Contains).Distinct());
        if (input.Password is { Length: > 0 and < 12 }) throw new PlatformException("كلمة المرور يجب أن تكون 12 خانة على الأقل.");
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var before = input.Id is Guid known ? (await UsersAsync(connection, transaction, cancellationToken)).FirstOrDefault(item => item.Id == known) : null;
        if (input.Id is not null && before is not { Role: VendorAccess.Sales }) throw new PlatformException("الموظف غير موجود.", StatusCodes.Status404NotFound);
        var id = input.Id ?? Guid.NewGuid();
        var username = before?.Username ?? (input.Username ?? "").Trim();
        if (username.Length is < 3 or > 100) throw new PlatformException("اسم المستخدم 3 أحرف على الأقل.");
        if (before is null && string.IsNullOrEmpty(input.Password)) throw new PlatformException("اكتب كلمة مرور للموظف.");
        var hash = string.IsNullOrEmpty(input.Password) ? null : passwords.Hash(new AppUser { UserId = id, Username = username }, input.Password);
        try
        {
            await PortalSql.ExecuteAsync(connection, transaction,
                before is null
                    ? """
                      INSERT INTO dbo.VendorUsers (VendorUserID, Username, NormalizedUsername, PasswordHash, Role, DisplayName, CommissionBasisPoints, IsActive, SalesPermissions)
                      VALUES (@id, @username, @normalized, @hash, N'Sales', @display, @commission, @active, @permissions);
                      """
                    : """
                      UPDATE dbo.VendorUsers SET DisplayName = @display, CommissionBasisPoints = @commission, IsActive = @active, SalesPermissions = @permissions,
                          PasswordHash = ISNULL(@hash, PasswordHash), SessionVersion = SessionVersion + CASE WHEN @hash IS NULL AND @active = 1 THEN 0 ELSE 1 END
                      WHERE VendorUserID = @id AND Role = N'Sales';
                      """,
                cancellationToken, ("id", id), ("username", username), ("normalized", username.ToUpperInvariant()), ("hash", hash), ("display", PortalSql.Clip(input.DisplayName, 150)),
                ("commission", input.CommissionBasisPoints), ("active", input.IsActive), ("permissions", permissions));
        }
        catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
        {
            throw new PlatformException("اسم المستخدم مستعمل.", StatusCodes.Status409Conflict);
        }

        await AdminLog.WriteAsync(connection, transaction, actor, "SalesUserSaved", id.ToString(), input.Reason, before,
            new { username, input.DisplayName, input.IsActive, input.CommissionBasisPoints, permissions, passwordChanged = hash is not null }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return id;
    }
}
