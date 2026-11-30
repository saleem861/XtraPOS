using System.Text.Json;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// وضع «خادم المركز»: نسخة XtraPOS على خادم عام (مثل pos.sharbelfashion.com) تعمل مباشرة على قاعدة المركز،
/// بلا قاعدة فرع، ويتصل بها الموبايل الجهاز التابع. يُفعَّل بـ --central-host أو XtraPOS__Mode=CentralHost.
/// عنوان خادم SQL واسم القاعدة وعنوان المركز العام متغيرات يُدخلها المستخدم في الإعداد الأول، وتُحفظ في DataDirectory.
/// </summary>
public sealed class CentralHostMode(string dataDirectory)
{
    public const string Argument = "--central-host";
    public const string ConfigurationKey = "XtraPOS:Mode";
    public const string ModeName = "CentralHost";
    public const string DataDirectoryKey = "CentralHost:DataDirectory";

    public string DataDirectory { get; } = dataDirectory;

    public static bool IsRequested(string[] args, IConfiguration configuration) =>
        args.Any(arg => string.Equals(arg, Argument, StringComparison.Ordinal))
        || string.Equals(configuration[ConfigurationKey], ModeName, StringComparison.OrdinalIgnoreCase);

    public static string ResolveDataDirectory(IConfiguration configuration, string contentRoot)
    {
        var configured = configuration[DataDirectoryKey];
        var path = string.IsNullOrWhiteSpace(configured) ? Path.Combine(contentRoot, "App_Data") : configured.Trim();
        Directory.CreateDirectory(path);
        return path;
    }
}

/// <summary>إعداد خادم المركز غير السري: العنوان العام. ورمز الإعداد الأول (يكتبه سكربت التفعيل، ويُمحى بعد الاستعمال).</summary>
public sealed class CentralHostSettingsStore(CentralHostMode mode)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private string SettingsPath => Path.Combine(mode.DataDirectory, "central-host.json");
    private string TokenPath => Path.Combine(mode.DataDirectory, "setup-token");

    public async Task<string?> ReadPublicOriginAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(SettingsPath)) return null;
        try
        {
            var document = JsonSerializer.Deserialize<Stored>(await File.ReadAllTextAsync(SettingsPath, cancellationToken), Json);
            return CentralHostRules.NormalizeOrigin(document?.PublicOrigin);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task SavePublicOriginAsync(string origin, CancellationToken cancellationToken)
    {
        var temporary = SettingsPath + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new Stored { PublicOrigin = origin, SavedAt = DateTime.UtcNow }, Json), cancellationToken);
        File.Move(temporary, SettingsPath, overwrite: true);
    }

    public bool TokenMatches(string? supplied)
    {
        if (!File.Exists(TokenPath)) return false;
        return CentralHostRules.TokenMatches(File.ReadAllText(TokenPath), supplied);
    }

    public bool HasToken => File.Exists(TokenPath);

    public void ConsumeToken()
    {
        if (File.Exists(TokenPath)) File.Delete(TokenPath);
    }

    private sealed class Stored
    {
        public string? PublicOrigin { get; set; }
        public DateTime? SavedAt { get; set; }
    }
}
