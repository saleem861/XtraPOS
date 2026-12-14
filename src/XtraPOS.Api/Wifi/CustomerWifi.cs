using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;

namespace XtraPOS.Api.Wifi;

/// <summary>شبكة الإنترنت للزبائن (م4، 8 ديسمبر 2026): لكل الفرع، في SystemSettings بالمفتاح CustomerWifi.</summary>
public sealed record CustomerWifiSettings(string Ssid, string Password, string Security, bool Visible);

public sealed record CustomerWifiRequest(string? Ssid, string? Password, string? Security, bool Visible);

public sealed class CustomerWifiException(string message) : Exception(message);

public static class CustomerWifiRules
{
    public const string SettingKey = "CustomerWifi";
    private static readonly string[] Securities = ["WPA", "WEP", "nopass"];

    /// <summary>ينظّف الطلب ويتحقق منه.</summary>
    public static CustomerWifiSettings Clean(CustomerWifiRequest request)
    {
        var ssid = (request.Ssid ?? "").Trim();
        if (ssid.Length is 0 or > 32) throw new CustomerWifiException("اكتب اسم الشبكة (حتى 32 حرفاً).");
        var security = Securities.FirstOrDefault(item => string.Equals(item, request.Security?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "WPA";
        var password = request.Password ?? "";
        if (security == "nopass") password = "";
        else if (password.Length is < 8 or > 63 && security == "WPA") throw new CustomerWifiException("كلمة مرور الشبكة من 8 إلى 63 حرفاً.");
        else if (password.Length == 0) throw new CustomerWifiException("اكتب كلمة مرور الشبكة.");
        return new CustomerWifiSettings(ssid, password, security, request.Visible);
    }

    /// <summary>أسماء الشبكات من ناتج «netsh wlan show networks»، بلا تكرار وبترتيبها.</summary>
    public static IReadOnlyList<string> ParseNetworks(string output)
    {
        var names = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase)) continue;
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var name = line[(colon + 1)..].Trim();
            if (name.Length == 0 || names.Contains(name, StringComparer.Ordinal)) continue;
            names.Add(name);
        }
        return names;
    }
}

public sealed class CustomerWifiStore(SqlConnectionFactory connections)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// الجهاز التابع بلا قاعدة: إعدادات المركز مشتركة بين كل الفروع، فشبكة الزبائن تُحفظ هناك لكل فرع بمفتاح خاص به.
    /// </summary>
    private static string Key =>
        XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is { } follower
            ? $"{CustomerWifiRules.SettingKey}:{follower.BranchId:N}"
            : CustomerWifiRules.SettingKey;

    public async Task<CustomerWifiSettings?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = @key;", connection);
        command.Parameters.AddWithValue("@key", Key);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string json || string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<CustomerWifiSettings>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task SaveAsync(CustomerWifiSettings settings, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            MERGE dbo.SystemSettings AS target
            USING (SELECT @key AS SettingKey) AS source ON target.SettingKey = source.SettingKey
            WHEN MATCHED THEN UPDATE SET SettingValue = @value, UpdatedAt = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (SettingKey, SettingValue, UpdatedAt) VALUES (@key, @value, SYSUTCDATETIME());
            """, connection);
        command.Parameters.AddWithValue("@key", Key);
        command.Parameters.AddWithValue("@value", JsonSerializer.Serialize(settings, Json));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>الشبكات القريبة: على ويندوز فقط (برنامج الفرع)، وإلا قائمة فارغة فيُكتب الاسم يدوياً.</summary>
    public static async Task<IReadOnlyList<string>> ScanAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            using var process = Process.Start(new ProcessStartInfo("netsh", "wlan show networks")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            });
            if (process is null) return [];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return CustomerWifiRules.ParseNetworks(output);
        }
        catch (Exception exception) when (exception is OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return [];
        }
    }
}
