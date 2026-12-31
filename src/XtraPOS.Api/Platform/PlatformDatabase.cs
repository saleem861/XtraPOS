using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Platform;

/// <summary>
/// قاعدة المنصّة (البائع): التراخيص والشركات وأجهزتها وسجل الأحداث. لا بيانات تشغيل لأي شركة.
/// مكانها إعداد يُغيَّر لاحقاً: Platform__Server و Platform__Database و Platform__User و Platform__Password.
/// </summary>
public sealed class PlatformOptions
{
    public const string Section = "Platform";
    public const string DefaultDatabase = "XtraPOS_Platform";

    public string? Server { get; set; }
    public string Database { get; set; } = DefaultDatabase;
    public string? User { get; set; }
    public string? Password { get; set; }
    public bool Encrypt { get; set; } = true;
    public bool TrustServerCertificate { get; set; } = true;

    /// <summary>مفتاح توقيع حالة الترخيص (ECDSA P-256 بصيغة PEM) على خادم الموقع، خارج المستودع.</summary>
    public string? LicenseSigningKeyPath { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Server)
        && !string.IsNullOrWhiteSpace(User)
        && !string.IsNullOrEmpty(Password)
        && PlatformRules.IsSafeDatabaseName(Database);

    public string ConnectionString(string database) => new SqlConnectionStringBuilder
    {
        DataSource = Server,
        InitialCatalog = database,
        UserID = User,
        Password = Password,
        Encrypt = Encrypt,
        TrustServerCertificate = TrustServerCertificate,
        ConnectTimeout = 15,
        ApplicationName = "XtraPOS Platform",
    }.ConnectionString;
}

public sealed class PlatformException(string message, int status = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class PlatformDatabase(Microsoft.Extensions.Options.IOptions<PlatformOptions> options, ILogger<PlatformDatabase> logger)
{
    public const string NotConfigured = "قاعدة المنصّة غير مُعدّة على هذا الموقع.";
    public const string Unavailable = "تعذر الاتصال بقاعدة المنصّة. حاول بعد قليل.";

    private static readonly SemaphoreSlim MigrationGate = new(1, 1);
    private volatile bool migrated;

    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsConfigured) throw new PlatformException(NotConfigured, StatusCodes.Status503ServiceUnavailable);
        if (!migrated) await MigrateAsync(cancellationToken);
        var connection = new SqlConnection(settings.ConnectionString(settings.Database));
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException exception)
        {
            await connection.DisposeAsync();
            logger.LogWarning(exception, "Platform database could not be opened.");
            throw new PlatformException(Unavailable, StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>ينشئ قاعدة المنصّة إن لم تكن موجودة، ثم يطبّق ترحيلاتها بالترتيب، مرة واحدة لكل ترحيل.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsConfigured) throw new PlatformException(NotConfigured, StatusCodes.Status503ServiceUnavailable);
        await MigrationGate.WaitAsync(cancellationToken);
        try
        {
            if (migrated) return;
            try
            {
                await using (var master = new SqlConnection(settings.ConnectionString("master")))
                {
                    await master.OpenAsync(cancellationToken);
                    await using var create = new SqlCommand(
                        $"IF DB_ID(@name) IS NULL CREATE DATABASE [{settings.Database}];",
                        master);
                    create.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = settings.Database;
                    await create.ExecuteNonQueryAsync(cancellationToken);
                }

                await using var connection = new SqlConnection(settings.ConnectionString(settings.Database));
                await connection.OpenAsync(cancellationToken);
                await using (var history = new SqlCommand(
                    """
                    IF OBJECT_ID(N'dbo.PlatformSchemaHistory', N'U') IS NULL
                        CREATE TABLE dbo.PlatformSchemaHistory
                        (
                            MigrationID nvarchar(100) NOT NULL CONSTRAINT PK_PlatformSchemaHistory PRIMARY KEY,
                            AppliedAt datetime2(0) NOT NULL CONSTRAINT DF_PlatformSchemaHistory_AppliedAt DEFAULT (SYSUTCDATETIME())
                        );
                    """,
                    connection))
                {
                    await history.ExecuteNonQueryAsync(cancellationToken);
                }

                foreach (var (id, resource) in Migrations)
                {
                    await using var check = new SqlCommand("SELECT COUNT(*) FROM dbo.PlatformSchemaHistory WHERE MigrationID = @id;", connection);
                    check.Parameters.Add("@id", SqlDbType.NVarChar, 100).Value = id;
                    if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) > 0) continue;

                    var script = await ReadResourceAsync(resource);
                    await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
                    foreach (var batch in SplitBatches(script))
                    {
                        await using var command = new SqlCommand(batch, connection, transaction);
                        await command.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await using (var record = new SqlCommand("INSERT INTO dbo.PlatformSchemaHistory (MigrationID) VALUES (@id);", connection, transaction))
                    {
                        record.Parameters.Add("@id", SqlDbType.NVarChar, 100).Value = id;
                        await record.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await transaction.CommitAsync(cancellationToken);
                    logger.LogInformation("Platform migration {Migration} applied.", id);
                }

                migrated = true;
            }
            catch (SqlException exception)
            {
                logger.LogWarning(exception, "Platform database migration failed.");
                throw new PlatformException(Unavailable, StatusCodes.Status503ServiceUnavailable);
            }
        }
        finally
        {
            MigrationGate.Release();
        }
    }

    private static readonly (string Id, string Resource)[] Migrations =
    [
        ("001_PlatformFoundation", "XtraPOS.Api.Platform.Migrations.001_PlatformFoundation.sql"),
        ("002_CompanyActivation", "XtraPOS.Api.Platform.Migrations.002_CompanyActivation.sql"),
        ("003_DevicePasskeys", "XtraPOS.Api.Platform.Migrations.003_DevicePasskeys.sql"),
        ("004_DeviceSlots", "XtraPOS.Api.Platform.Migrations.004_DeviceSlots.sql"),
        ("005_WhatsAppInbox", "XtraPOS.Api.Platform.Migrations.005_WhatsAppInbox.sql"),
        ("006_WhatsAppInboxReplies", "XtraPOS.Api.Platform.Migrations.006_WhatsAppInboxReplies.sql"),
        ("007_CloudAccounts", "XtraPOS.Api.Platform.Migrations.007_CloudAccounts.sql"),
        ("008_CloudAccountPlan", "XtraPOS.Api.Platform.Migrations.008_CloudAccountPlan.sql"),
        ("009_CompanyOwners", "XtraPOS.Api.Platform.Migrations.009_CompanyOwners.sql"),
    ];

    private static async Task<string> ReadResourceAsync(string name)
    {
        await using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded platform migration {name}.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static IEnumerable<string> SplitBatches(string script) =>
        System.Text.RegularExpressions.Regex
            .Split(script, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Where(batch => !string.IsNullOrWhiteSpace(batch));
}
