using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data;
using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Customers;

/// <param name="Status">Pending أو Verified أو NoNumber أو Expired أو Offline.</param>
/// <param name="VerificationId">عند Verified: يُرسل مع حفظ الزبون كما في رمز الهاتف.</param>
public sealed record WhatsAppVerificationState(string Status, string? PhoneE164 = null, Guid? VerificationId = null);

/// <summary>
/// جهة الفرع (أو المركز للنقطة التابعة) من التحقق برسالة الزبون: يطلب الكود من الموقع العام، ويسأله حتى تصل الرسالة،
/// ثم يحفظ التحقق في القاعدة التي يُحفظ فيها الزبون، فيقبله حفظ الزبون كأي تحقق هاتف.
/// </summary>
public sealed class WhatsAppCustomerVerification(SqlConnectionFactory connections, BranchAgentWorker agent)
{
    public Task<bool> AvailableAsync(CancellationToken cancellationToken) => agent.WhatsAppAvailableAsync(cancellationToken);

    public async Task<WhatsAppCodeStarted> StartAsync(CancellationToken cancellationToken)
    {
        Guid business;
        await using (var connection = await OpenAsync(cancellationToken))
        {
            business = await BusinessIdAsync(connection, cancellationToken);
        }

        return await agent.StartWhatsAppCodeAsync(business, cancellationToken)
            ?? throw new CustomerMasterException("تعذر إنشاء رمز واتساب. تأكد من الإنترنت وحاول مرة أخرى.", StatusCodes.Status503ServiceUnavailable);
    }

    /// <param name="save">false: لا يُحفظ التحقق (دخول زبون مسجل في البيع لا يحتاج سجلاً).</param>
    /// <param name="waitSeconds">انتظار وصول الرسالة على الموقع قبل الجواب (تسريع المسح). لا اتصال بالقاعدة مفتوح أثناءه.</param>
    public async Task<WhatsAppVerificationState> ReadAsync(Guid id, CancellationToken cancellationToken, bool save = true, int waitSeconds = 0)
    {
        Guid business;
        await using (var lookup = await OpenAsync(cancellationToken))
        {
            business = await BusinessIdAsync(lookup, cancellationToken);
        }

        var (reached, view) = await agent.ReadWhatsAppCodeAsync(id, business, cancellationToken, waitSeconds);
        if (!reached) return new WhatsAppVerificationState("Offline");
        if (view is null) return new WhatsAppVerificationState("Expired");
        if (view.Status != "Verified" || view.PhoneE164 is not string phone) return new WhatsAppVerificationState(view.Status);
        if (save)
        {
            await using var connection = await OpenAsync(cancellationToken);
            await SaveAsync(connection, id, business, phone, cancellationToken);
        }

        return new WhatsAppVerificationState("Verified", phone, id);
    }

    /// <summary>مرة واحدة لكل كود، ولو سُئل عنه مرات.</summary>
    public static async Task SaveAsync(SqlConnection connection, Guid id, Guid business, string phone, CancellationToken cancellationToken)
    {
        await using var insert = new SqlCommand(
            """
            INSERT INTO dbo.CustomerPhoneVerificationChallenges (
                VerificationID, BusinessID, CustomerID, CustomerNumber, DestinationE164, Channel, Provider, OtpHash, Status,
                CreatedAt, ExpiresAt, LastSentAt, ResendAvailableAt, AttemptCount, MaxAttempts, VerifiedAt)
            SELECT @id, @business, NULL, NULL, @phone, N'WhatsApp', N'MetaWhatsApp', NULL, N'Verified',
                SYSUTCDATETIME(), DATEADD(MINUTE, 30, SYSUTCDATETIME()), SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1, SYSUTCDATETIME()
            WHERE NOT EXISTS (SELECT 1 FROM dbo.CustomerPhoneVerificationChallenges WITH (UPDLOCK, HOLDLOCK) WHERE VerificationID = @id);
            """,
            connection);
        insert.Parameters.AddWithValue("@id", id);
        insert.Parameters.AddWithValue("@business", business);
        insert.Parameters.AddWithValue("@phone", phone);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid> BusinessAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await BusinessIdAsync(connection, cancellationToken);
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task<Guid> BusinessIdAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        if (CentralFollowerRoute.Setting("BusinessID") is Guid follower) return follower;
        await using var command = new SqlCommand(
            """
            SELECT COALESCE(
                (SELECT TOP (1) TRY_CONVERT(uniqueidentifier, SettingValue) FROM dbo.SystemSettings WHERE SettingKey = N'BusinessID'),
                (SELECT TOP (1) BusinessID FROM dbo.Businesses WHERE IsActive = 1 ORDER BY CreatedAt, BusinessID));
            """,
            connection);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid business
            ? business
            : throw new CustomerMasterException("هوية المنشأة غير متاحة.", StatusCodes.Status503ServiceUnavailable);
    }
}
