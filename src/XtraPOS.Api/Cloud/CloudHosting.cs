using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Cloud;

/// <summary>
/// قاعدة مركز خاصة لكل محل سحابي، بحساب SQL خاص بها وحدها، على خادم المنصّة نفسه.
/// CloudSignup__Server و CloudSignup__User و CloudSignup__Password اختيارية لحساب أو خادم آخر.
/// الحساب يحتاج إنشاء القواعد والحسابات (dbcreator وALTER ANY LOGIN)؛ بدونهما يبقى التسجيل مغلقاً ولا يُستعمل حساب مشترك.
/// </summary>
public sealed partial class CloudHosting(
    IOptions<PlatformOptions> platform,
    IConfiguration configuration,
    CentralDatabaseService centrals,
    ILogger<CloudHosting> logger)
{
    private static readonly object CheckGate = new();
    private static (bool Allowed, DateTime Until)? _checked;

    public static string DatabaseFor(Guid accountId) => CentralDatabase.CustomerNamePrefix + accountId.ToString("N")[..12].ToUpperInvariant();

    public static string NewPassword() => "Vp1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    [GeneratedRegex("^Vp1![0-9A-F]{48}$")]
    private static partial Regex SafePassword();

    public bool Enabled =>
        platform.Value.IsConfigured
        && !string.Equals(configuration["CloudSignup:Enabled"], "false", StringComparison.OrdinalIgnoreCase)
        && WhatsAppInboundOptions.Read(configuration).Available;

    /// <summary>هل يستطيع الموقع إنشاء محل جديد الآن؟ الجواب يُحفظ دقائق، فلا يُسأل الخادم مع كل زائر.</summary>
    public async Task<bool> AvailableAsync(CancellationToken cancellationToken)
    {
        if (!Enabled) return false;
        lock (CheckGate)
        {
            if (_checked is { } known && known.Until > DateTime.UtcNow) return known.Allowed;
        }

        var allowed = false;
        try
        {
            await using var master = new SqlConnection(Admin("master").BuildConnectionString("master"));
            await master.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                "SELECT CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE') = 1 AND HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY LOGIN') = 1 THEN 1 ELSE 0 END;",
                master);
            allowed = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
            if (!allowed) logger.LogWarning("Cloud signup is closed: the SQL login may not create databases and logins.");
        }
        catch (SqlException exception)
        {
            logger.LogWarning("Cloud signup is closed: SQL Server error {Number}.", exception.Number);
        }

        lock (CheckGate)
        {
            _checked = (allowed, DateTime.UtcNow + (allowed ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1)));
        }

        return allowed;
    }

    public (string Server, int? Port) Address
    {
        get
        {
            var text = (Setting("Server") ?? platform.Value.Server!).Trim();
            var comma = text.LastIndexOf(',');
            return comma > 0 && int.TryParse(text[(comma + 1)..].Trim(), out var port) ? (text[..comma].Trim(), port) : (text, null);
        }
    }

    /// <summary>آمن للإعادة: القاعدة وجداولها وحسابها. الحساب المولّد يصل إلى قاعدته فقط.</summary>
    public async Task EnsureAsync(string database, string password, CancellationToken cancellationToken)
    {
        // الاسمان يدخلان نص الأمر (لا تُقبل معاملات في CREATE LOGIN)، فلا يُقبل إلا الشكل المولّد هنا.
        if (!CentralDatabase.IsCustomerName(database) || !SafePassword().IsMatch(password)) throw new InvalidOperationException("Unexpected cloud central name.");
        var admin = Admin(database);
        await centrals.CreateIfMissingAsync(admin, cancellationToken);
        await ExecuteAsync(admin, "master",
            $"""
            IF SUSER_ID(N'{database}') IS NULL
                CREATE LOGIN [{database}] WITH PASSWORD = N'{password}', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [{database}];
            ELSE
                ALTER LOGIN [{database}] WITH PASSWORD = N'{password}';
            """,
            cancellationToken);
        await ExecuteAsync(admin, database,
            $"""
            IF USER_ID(N'{database}') IS NULL CREATE USER [{database}] FOR LOGIN [{database}];
            ALTER ROLE db_owner ADD MEMBER [{database}];
            """,
            cancellationToken);
        await SeedAsync(admin.BuildConnectionString(database), cancellationToken);
    }

    /// <summary>
    /// بعد كل نشر: ترحيلات المركز والأدوار الجديدة. الشركات الأخرى يحدّث مركزها حاسوب الفرع، والمحل السحابي بلا حاسوب فرع.
    /// </summary>
    public async Task UpgradeAsync(string database, CancellationToken cancellationToken)
    {
        if (!CentralDatabase.IsCustomerName(database)) throw new InvalidOperationException("Unexpected cloud central name.");
        var admin = Admin(database);
        await centrals.CreateIfMissingAsync(admin, cancellationToken);
        await SeedAsync(admin.BuildConnectionString(database), cancellationToken);
    }

    public async Task<SqlConnection> OpenAsync(string database, CancellationToken cancellationToken)
    {
        if (!CentralDatabase.IsCustomerName(database)) throw new InvalidOperationException("Unexpected cloud central name.");
        var connection = new SqlConnection(Admin(database).BuildConnectionString(database));
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>الأدوار والصلاحيات وأنواع حركات المخزون التي تصل المركز عادةً من قاعدة الفرع.</summary>
    public static async Task SeedAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("XtraPOS.Api.Cloud.CloudSeed.sql")
            ?? throw new InvalidOperationException("Missing embedded cloud seed.");
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(cancellationToken);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new SqlCommand(script, connection, transaction)) await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private SqlEndpointSettings Admin(string database)
    {
        var (server, port) = Address;
        return new SqlEndpointSettings(
            DatabaseRole.Central, SqlEndpointSettings.Remote, server, null, port, database, SqlEndpointSettings.SqlLogin,
            Setting("User") ?? platform.Value.User, Setting("Password") ?? platform.Value.Password, true, true);
    }

    private string? Setting(string name) => configuration["CloudSignup:" + name] is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static async Task ExecuteAsync(SqlEndpointSettings admin, string database, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(admin.BuildConnectionString(database));
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
