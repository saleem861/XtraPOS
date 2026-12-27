using System.Collections.Concurrent;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Ai;

/// <summary>إثبات أن صاحب الجلسة هو من يوافق على أمر مال: بصمته على هاتف مربوط، أو كلمة مروره على جهاز بلا بصمة.</summary>
public static class JaafarProof
{
    private const string Purpose = "jaafar";
    private const int MaxFailures = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<Guid, List<DateTime>> Failures = new();

    public static async Task<object> OptionsAsync(HttpContext http, PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var options = CentralHostEndpoints.Passkeys(http) is { } passkeys ? await passkeys.PunchOptionsAsync(actor.DeviceId, actor.UserId, cancellationToken, Purpose) : null;
        return options is null
            ? new { available = false, enabled = false }
            : new { available = true, enabled = true, challenge = options.Value.Challenge, rpId = CentralHostEndpoints.RelyingParty(http), credentials = options.Value.Credentials };
    }

    /// <summary>null = مقبول، وإلا نص الخطأ.</summary>
    public static async Task<string?> CheckAsync(HttpContext http, SqlConnection central, PosDeviceContext actor, AttendanceService.PunchPasskey? passkey, string? password, CancellationToken cancellationToken)
    {
        if (passkey is not null)
        {
            if (CentralHostEndpoints.Passkeys(http) is not { } passkeys) return "البصمة غير متاحة على هذا الجهاز.";
            try
            {
                await passkeys.VerifyAsync(Purpose, actor.UserId, actor.DeviceId, passkey.Challenge ?? "", passkey.CredentialId ?? "", CentralHostEndpoints.ClientText(passkey.ClientDataJSON),
                    passkey.AuthenticatorData ?? "", passkey.Signature ?? "", CentralHostEndpoints.RelyingParty(http), CentralHostEndpoints.PasskeyOrigins(http), cancellationToken);
                return null;
            }
            catch (Exception error) when (error is PasskeyRejectedException or CentralHostException)
            {
                return error.Message;
            }
        }

        if (string.IsNullOrEmpty(password)) return "هذا أمر مال: أكّده ببصمتك أو كلمة مرورك.";
        if (Blocked(actor.UserId)) return "محاولات كثيرة بكلمة مرور خطأ. انتظر ربع ساعة.";
        await using var command = new SqlCommand("SELECT Username, PasswordHash FROM dbo.Users WHERE UserID = @user AND IsActive = 1;", central);
        command.Parameters.AddWithValue("@user", actor.UserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var passwords = http.RequestServices.GetRequiredService<PasswordService>();
        if (await reader.ReadAsync(cancellationToken)
            && passwords.Verify(new AppUser { UserId = actor.UserId, Username = reader.GetString(0) }, reader.GetString(1), password) != PasswordVerificationResult.Failed)
        {
            Failures.TryRemove(actor.UserId, out _);
            return null;
        }

        Failed(actor.UserId);
        return "كلمة المرور غير صحيحة.";
    }

    public static bool Blocked(Guid user)
    {
        if (!Failures.TryGetValue(user, out var times)) return false;
        lock (times) return times.Count(time => DateTime.UtcNow - time < FailureWindow) >= MaxFailures;
    }

    public static void Failed(Guid user)
    {
        var times = Failures.GetOrAdd(user, _ => []);
        lock (times)
        {
            times.RemoveAll(time => DateTime.UtcNow - time >= FailureWindow);
            times.Add(DateTime.UtcNow);
        }
    }
}
