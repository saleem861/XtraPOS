using System.Collections.Concurrent;
using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Customers;

namespace XtraPOS.Api.Platform;

/// <summary>
/// الدخول بالبصمة على الموبايل (الجهاز التابع)، كما في تطبيق الجرد القديم: بعد دخول بكلمة المرور يفعّل الموظف
/// البصمة على هذا الموبايل (WebAuthn، مُصادِق الجهاز مع تأكيد المستخدم)، ثم يدخل بها بلا كلمة مرور.
/// المفتاح العام وحده يُحفظ على المنصّة، مربوطاً بالجهاز والمستخدم والشركة. التحدي لمرة واحدة ولدقيقتين.
/// </summary>
public sealed class FollowerPasskeyService(PlatformDatabase platform)
{
    private static readonly TimeSpan ChallengeLife = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<string, Pending> Challenges = new(StringComparer.Ordinal);

    private sealed record Pending(string Purpose, Guid DeviceId, Guid? UserId, DateTime ExpiresAt);

    public bool Enabled => platform.IsConfigured;

    public string RegistrationChallenge(Guid deviceId, Guid userId) => Issue("register", deviceId, userId);

    public async Task RegisterAsync(
        Guid deviceId,
        Guid companyId,
        Guid userId,
        string userName,
        string challenge,
        string clientDataJson,
        string attestationObject,
        string rpId,
        IReadOnlySet<string> origins,
        CancellationToken cancellationToken)
    {
        Take(challenge, "register", deviceId, userId);
        var key = PasskeyCeremony.ReadRegistration(clientDataJson, attestationObject, challenge, rpId, origins);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            DELETE FROM dbo.DevicePasskeys WHERE DeviceID = @device AND UserID = @user;
            INSERT INTO dbo.DevicePasskeys (CredentialID, DeviceID, CompanyID, UserID, UserName, PublicKeyX, PublicKeyY)
            VALUES (@credential, @device, @company, @user, @name, @x, @y);
            """,
            connection);
        command.Parameters.Add("@credential", SqlDbType.VarBinary, 255).Value = key.CredentialId;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = userName.Length > 100 ? userName[..100] : userName;
        command.Parameters.Add("@x", SqlDbType.VarBinary, 32).Value = key.X;
        command.Parameters.Add("@y", SqlDbType.VarBinary, 32).Value = key.Y;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await VendorService.LogAsync(connection, null, companyId, "FingerprintEnabled", userName, null, cancellationToken);
    }

    /// <summary>مفاتيح هذا الجهاز (ليختار المتصفح منها). لا مفاتيح ← null.</summary>
    public async Task<(string Challenge, IReadOnlyList<string> Credentials)?> LoginOptionsAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT CredentialID FROM dbo.DevicePasskeys WHERE DeviceID = @device;", connection);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        var credentials = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) credentials.Add(PasskeyCeremony.Encode((byte[])reader[0]));
        }

        if (credentials.Count == 0) return null;
        return (Issue("login", deviceId, null), credentials);
    }

    /// <summary>«دوامي» وأوامر المال في «جعفر» (purpose): تحدٍّ لتأكيد حركة هذا الموظف ببصمته على هذا الجهاز. لا بصمة له عليه ← null.</summary>
    public async Task<(string Challenge, IReadOnlyList<string> Credentials)?> PunchOptionsAsync(Guid deviceId, Guid userId, CancellationToken cancellationToken, string purpose = "attendance")
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT CredentialID FROM dbo.DevicePasskeys WHERE DeviceID = @device AND UserID = @user;", connection);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        var credentials = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) credentials.Add(PasskeyCeremony.Encode((byte[])reader[0]));
        return credentials.Count == 0 ? null : (Issue(purpose, deviceId, userId), credentials);
    }

    /// <summary>
    /// «مستحقاتي»: بصمات هذا الموظف على هذا الجهاز مع مفاتيحها العامة. تحدي التوقيع نفسه عند الرواتب، مربوط بالسند ومبلغه.
    /// </summary>
    public async Task<IReadOnlyList<(byte[] Credential, byte[] X, byte[] Y)>> KeysAsync(Guid deviceId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT CredentialID, PublicKeyX, PublicKeyY FROM dbo.DevicePasskeys WHERE DeviceID = @device AND UserID = @user;", connection);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        var keys = new List<(byte[], byte[], byte[])>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) keys.Add(((byte[])reader[0], (byte[])reader[1], (byte[])reader[2]));
        return keys;
    }

    /// <summary>هل للموظف بصمة على هذا الجهاز؟ Fresh: فعّلها للتو، وتفعيلها نفسه تأكيد بالبصمة.</summary>
    public async Task<(bool Exists, bool Fresh)> FindAsync(Guid deviceId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT COUNT(*), SUM(CASE WHEN CreatedAt > DATEADD(SECOND, -90, SYSUTCDATETIME()) THEN 1 ELSE 0 END) FROM dbo.DevicePasskeys WHERE DeviceID = @device AND UserID = @user;", connection);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt32(0) > 0, !reader.IsDBNull(1) && reader.GetInt32(1) > 0);
    }

    /// <summary>يتحقق من التوقيع ويعيد المستخدم صاحب المفتاح على هذا الجهاز.</summary>
    public Task<Guid> LoginAsync(
        Guid deviceId,
        string challenge,
        string credentialId,
        string clientDataJson,
        string authenticatorData,
        string signature,
        string rpId,
        IReadOnlySet<string> origins,
        CancellationToken cancellationToken) =>
        VerifyAsync("login", null, deviceId, challenge, credentialId, clientDataJson, authenticatorData, signature, rpId, origins, cancellationToken);

    /// <param name="expectedUser">«دوامي»: التحدي لهذا الموظف وحده، فلا تنفع بصمة زميل على الجهاز نفسه.</param>
    public async Task<Guid> VerifyAsync(
        string purpose,
        Guid? expectedUser,
        Guid deviceId,
        string challenge,
        string credentialId,
        string clientDataJson,
        string authenticatorData,
        string signature,
        string rpId,
        IReadOnlySet<string> origins,
        CancellationToken cancellationToken)
    {
        Take(challenge, purpose, deviceId, expectedUser);
        byte[] credential, auth, sig;
        try
        {
            credential = PasskeyCeremony.Decode(credentialId);
            auth = PasskeyCeremony.Decode(authenticatorData);
            sig = PasskeyCeremony.Decode(signature);
        }
        catch (FormatException)
        {
            throw new PasskeyRejectedException("BAD_CLIENT", "بيانات البصمة غير صالحة.");
        }

        await using var connection = await platform.OpenAsync(cancellationToken);
        Guid userId;
        byte[] x, y;
        await using (var read = new SqlCommand(
            "SELECT UserID, PublicKeyX, PublicKeyY FROM dbo.DevicePasskeys WHERE CredentialID = @credential AND DeviceID = @device;",
            connection))
        {
            read.Parameters.Add("@credential", SqlDbType.VarBinary, 255).Value = credential;
            read.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new PasskeyRejectedException("UNKNOWN_KEY", "البصمة غير مفعّلة على هذا الجهاز. ادخل بكلمة المرور ثم فعّلها من جديد.");
            }

            userId = reader.GetGuid(0);
            if (expectedUser is { } expected && expected != userId) throw new PasskeyRejectedException("UNKNOWN_KEY", "هذه ليست بصمتك على هذا الهاتف.");
            x = (byte[])reader[1];
            y = (byte[])reader[2];
        }

        PasskeyCeremony.VerifyAssertion(clientDataJson, auth, sig, x, y, challenge, rpId, origins);
        await using (var touch = new SqlCommand("UPDATE dbo.DevicePasskeys SET LastUsedAt = SYSUTCDATETIME() WHERE CredentialID = @credential;", connection))
        {
            touch.Parameters.Add("@credential", SqlDbType.VarBinary, 255).Value = credential;
            await touch.ExecuteNonQueryAsync(cancellationToken);
        }

        return userId;
    }

    private static string Issue(string purpose, Guid deviceId, Guid? userId)
    {
        var now = DateTime.UtcNow;
        foreach (var stale in Challenges.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToList())
        {
            Challenges.TryRemove(stale, out _);
        }

        var challenge = PasskeyCeremony.Encode(PasskeyCeremony.CreateChallenge());
        Challenges[challenge] = new Pending(purpose, deviceId, userId, now + ChallengeLife);
        return challenge;
    }

    private static void Take(string challenge, string purpose, Guid deviceId, Guid? userId)
    {
        if (string.IsNullOrEmpty(challenge)
            || !Challenges.TryRemove(challenge, out var pending)
            || pending.ExpiresAt <= DateTime.UtcNow
            || pending.Purpose != purpose
            || pending.DeviceId != deviceId
            || pending.UserId != userId)
        {
            throw new CentralHostException("انتهت مهلة البصمة. أعد المحاولة.", StatusCodes.Status401Unauthorized);
        }
    }
}
