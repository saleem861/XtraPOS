using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Subscriptions;

public sealed record VendorUserState(Guid Id, string Username, string? DisplayName, string Role, bool Mfa, int Passkeys, IReadOnlyList<string> Permissions)
{
    public bool IsOwner => Role == VendorAccess.Owner;
}

public sealed record VendorPasskeyInfo(string Id, string Name, DateTime CreatedAt, DateTime? LastUsedAt);

/// <summary>
/// من داخل صفحة البائع: دوره وحالته من القاعدة في كل طلب (إيقاف موظف أو تغيير كلمته يسري فوراً)،
/// والحماية الإضافية بمفتاح Passkey. من سجّل مفتاحاً لا يدخل بكلمة المرور وحدها.
/// </summary>
public sealed class VendorAccess(PlatformDatabase platform, PasskeyChallenges challenges, PasswordService passwords)
{
    public const string Owner = "Owner";
    public const string Sales = "Sales";
    private const string MfaClaim = "xtrapos:vendor-mfa";
    private const string VersionClaim = "xtrapos:vendor-version";
    private const string LoginPurpose = "vendor-login";
    private const string RegisterPurpose = "vendor-register";

    private sealed record Row(string Username, string? DisplayName, string Role, int Version, int Passkeys, string Permissions, string Hash);

    private static Task<Row?> RowAsync(SqlConnection connection, Guid id, CancellationToken cancellationToken) =>
        PortalSql.FirstAsync(connection, null,
            """
            SELECT Username, DisplayName, Role, SessionVersion, (SELECT COUNT(*) FROM dbo.VendorPasskeys WHERE VendorUserID = @id), SalesPermissions, PasswordHash
            FROM dbo.VendorUsers WHERE VendorUserID = @id AND IsActive = 1;
            """,
            row => new Row(row.GetString(0), row.Text(1), row.GetString(2), row.GetInt32(3), row.GetInt32(4), row.GetString(5), row.GetString(6)), cancellationToken, ("id", id));

    public async Task<VendorUserState?> CurrentAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var result = await http.AuthenticateAsync(VendorService.Scheme);
        if (!result.Succeeded || !Guid.TryParse(result.Principal?.FindFirstValue(VendorService.VendorClaim), out var id)) return null;
        await using var connection = await platform.OpenAsync(cancellationToken);
        var row = await RowAsync(connection, id, cancellationToken);
        // جلسة من قبل هذا التحديث بلا رقم نسخة = 1.
        var version = int.TryParse(result.Principal.FindFirstValue(VersionClaim), out var value) ? value : 1;
        var mfa = result.Principal.HasClaim(MfaClaim, "1");
        if (row is null || row.Version != version || (row.Passkeys > 0 && !mfa)) return null;
        return new VendorUserState(id, row.Username, row.DisplayName, row.Role, mfa, row.Passkeys, row.Permissions.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>بعد كلمة مرور صحيحة: خيارات المفتاح إن كان مسجلاً، أو null فيُكمل الدخول.</summary>
    public async Task<object?> PasskeyStepAsync(Guid vendorId, string rpId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var credentials = await PortalSql.QueryAsync(connection, null, "SELECT CredentialID FROM dbo.VendorPasskeys WHERE VendorUserID = @id;",
            row => Customers.PasskeyCeremony.Encode((byte[])row[0]), cancellationToken, ("id", vendorId));
        return credentials.Count == 0 ? null : new { passkey = new { challenge = challenges.Issue(LoginPurpose, vendorId), rpId, credentials } };
    }

    public async Task<Guid> VerifyPasskeyAsync(PasskeyAnswer answer, string rpId, IReadOnlySet<string> origins, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var credential = PortalAccountService.Ceremony(() => Customers.PasskeyCeremony.Decode(answer.Id ?? ""));
        var key = await PortalSql.FirstAsync(connection, null, "SELECT VendorUserID, PublicKeyX, PublicKeyY FROM dbo.VendorPasskeys WHERE CredentialID = @credential;",
            row => new { Id = row.GetGuid(0), X = (byte[])row[1], Y = (byte[])row[2] }, cancellationToken, ("credential", credential));
        // التحدي صدر بعد كلمة المرور ولصاحبها فقط، فالمفتاح وحده لا يكفي.
        if (key is null || !challenges.Take(answer.Challenge, LoginPurpose, key.Id)) throw Failed();
        PortalAccountService.VerifyPasskey(answer, key.X, key.Y, rpId, origins);
        await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.VendorPasskeys SET LastUsedAt = SYSUTCDATETIME() WHERE CredentialID = @credential;", cancellationToken, ("credential", credential));
        return key.Id;
    }

    public async Task SignInAsync(HttpContext http, Guid vendorId, bool mfa, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var row = await RowAsync(connection, vendorId, cancellationToken) ?? throw Failed();
        await http.SignInAsync(VendorService.Scheme, new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(VendorService.VendorClaim, vendorId.ToString()), new Claim(ClaimTypes.Name, row.Username),
                new Claim(MfaClaim, mfa ? "1" : "0"), new Claim(VersionClaim, row.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ],
            VendorService.Scheme)));
    }

    // ---------------------------------------------------------------- المفاتيح

    /// <summary>المفتاح الأول يحتاج كلمة المرور من جديد، فلا يسجله من وجد الجلسة مفتوحة. والتالي يحتاج جلسة بمفتاح.</summary>
    public async Task<object> RegisterOptionsAsync(VendorUserState user, string? password, string rpId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var row = await RowAsync(connection, user.Id, cancellationToken) ?? throw Failed();
        if (string.IsNullOrEmpty(password) || passwords.Verify(new AppUser { UserId = user.Id, Username = row.Username }, row.Hash, password) == PasswordVerificationResult.Failed)
        {
            throw new PlatformException("كلمة المرور غير صحيحة.", StatusCodes.Status401Unauthorized);
        }

        return new { challenge = challenges.Issue(RegisterPurpose, user.Id), rpId, userId = Customers.PasskeyCeremony.Encode(user.Id.ToByteArray()), userName = row.Username };
    }

    public async Task RegisterAsync(VendorUserState user, string? name, PasskeyAnswer answer, string rpId, IReadOnlySet<string> origins, Actor actor, CancellationToken cancellationToken)
    {
        if (!challenges.Take(answer.Challenge, RegisterPurpose, user.Id)) throw Failed();
        var key = PortalAccountService.Ceremony(() => Customers.PasskeyCeremony.ReadRegistration(PortalAccountService.Client(answer), answer.AttestationObject ?? "", answer.Challenge!, rpId, origins));
        await using var connection = await platform.OpenAsync(cancellationToken);
        try
        {
            await PortalSql.ExecuteAsync(connection, null, "INSERT INTO dbo.VendorPasskeys (CredentialID, VendorUserID, Name, PublicKeyX, PublicKeyY) VALUES (@credential, @id, @name, @x, @y);",
                cancellationToken, ("credential", key.CredentialId), ("id", user.Id), ("name", PortalSql.Clip(name, 100) ?? "مفتاح"), ("x", key.X), ("y", key.Y));
        }
        catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
        {
            throw new PlatformException("هذا المفتاح مسجل أصلاً.", StatusCodes.Status409Conflict);
        }

        await AdminLog.WriteAsync(connection, null, actor, "VendorPasskeyAdded", user.Id.ToString(), null, null, new { name }, cancellationToken);
    }

    public async Task<IReadOnlyList<VendorPasskeyInfo>> PasskeysAsync(Guid vendorId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null, "SELECT CredentialID, Name, CreatedAt, LastUsedAt FROM dbo.VendorPasskeys WHERE VendorUserID = @id ORDER BY CreatedAt;",
            row => new VendorPasskeyInfo(Customers.PasskeyCeremony.Encode((byte[])row[0]), row.GetString(1), row.Time(2), row.TimeOrNull(3)), cancellationToken, ("id", vendorId));
    }

    public async Task RemoveAsync(VendorUserState user, string credentialId, Actor actor, CancellationToken cancellationToken)
    {
        var credential = PortalAccountService.Ceremony(() => Customers.PasskeyCeremony.Decode(credentialId));
        await using var connection = await platform.OpenAsync(cancellationToken);
        // المفتاح الأخير لا يُحذف من الصفحة: يفتح الدخول بكلمة المرور وحدها. له أمر على الخادم.
        var removed = await PortalSql.ExecuteAsync(connection, null,
            "DELETE FROM dbo.VendorPasskeys WHERE CredentialID = @credential AND VendorUserID = @id AND (SELECT COUNT(*) FROM dbo.VendorPasskeys WITH (UPDLOCK, HOLDLOCK) WHERE VendorUserID = @id) > 1;",
            cancellationToken, ("credential", credential), ("id", user.Id));
        if (removed == 0) throw new PlatformException("لا يُحذف المفتاح الوحيد. أضف مفتاحاً آخر أولاً.", StatusCodes.Status409Conflict);
        await AdminLog.WriteAsync(connection, null, actor, "VendorPasskeyRemoved", user.Id.ToString(), null, new { credentialId }, null, cancellationToken);
    }

    /// <summary>أمر على الخادم فقط، لمن أضاع مفاتيحه.</summary>
    public async Task<bool> ResetAsync(string username, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var id = await PortalSql.ScalarAsync<Guid?>(connection, null, "SELECT VendorUserID FROM dbo.VendorUsers WHERE NormalizedUsername = @name;", cancellationToken, ("name", username.Trim().ToUpperInvariant()));
        if (id is null) return false;
        await PortalSql.ExecuteAsync(connection, null, "DELETE FROM dbo.VendorPasskeys WHERE VendorUserID = @id; UPDATE dbo.VendorUsers SET SessionVersion = SessionVersion + 1 WHERE VendorUserID = @id;", cancellationToken, ("id", id));
        await AdminLog.WriteAsync(connection, null, new Actor("server-command", null), "VendorPasskeysReset", id.ToString(), null, null, null, cancellationToken);
        return true;
    }

    private static PlatformException Failed() => new("تعذر التحقق من المفتاح. ابدأ الدخول من جديد.", StatusCodes.Status401Unauthorized);
}
