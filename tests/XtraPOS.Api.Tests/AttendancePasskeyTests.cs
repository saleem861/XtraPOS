using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Tests;

/// <summary>بصمة «دوامي» على قاعدة منصّة حقيقية. تحتاج MSSQL_SA_PASSWORD وإلا تُتخطى.</summary>
[Collection("MigrationGate")]
public sealed class AttendancePasskeyTests
{
    [Fact]
    public async Task Only_the_employees_own_fresh_fingerprint_confirms_a_punch()
    {
        if (Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD") is not { Length: > 0 } password) return;
        var options = new PlatformOptions { Server = Environment.GetEnvironmentVariable("SqlServer__Server") ?? "localhost", User = "sa", Password = password, Database = "XtraPOS_Platform_Test_Attendance" };
        await RunAsync(options, $"DROP DATABASE IF EXISTS [{options.Database}];");
        try
        {
            var passkeys = new FollowerPasskeyService(new PlatformDatabase(Options.Create(options), NullLogger<PlatformDatabase>.Instance));
            Guid device = Guid.NewGuid(), employee = Guid.NewGuid(), colleague = Guid.NewGuid();
            Assert.Null(await passkeys.PunchOptionsAsync(device, employee, default));
            using var mine = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var theirs = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] myKey = RandomNumberGenerator.GetBytes(16), theirKey = RandomNumberGenerator.GetBytes(16);
            await AddAsync(options, device, employee, myKey, mine);
            await AddAsync(options, device, colleague, theirKey, theirs);

            Assert.Equal((true, true), await passkeys.FindAsync(device, employee, default));
            Assert.Equal((false, false), await passkeys.FindAsync(Guid.NewGuid(), employee, default));

            async Task<Guid> ConfirmAsync(string challenge, byte[] credential, ECDsa key)
            {
                var auth = PasskeyCeremonyTests.Authenticator(0x05);
                var client = PasskeyCeremonyTests.Client("webauthn.get", PasskeyCeremony.Decode(challenge));
                return await passkeys.VerifyAsync("attendance", employee, device, challenge, PasskeyCeremony.Encode(credential), client,
                    PasskeyCeremony.Encode(auth), PasskeyCeremony.Encode(PasskeyCeremonyTests.Sign(key, auth, client)), PasskeyCeremonyTests.RpId, PasskeyCeremonyTests.Origins, default);
            }

            var issued = (await passkeys.PunchOptionsAsync(device, employee, default))!.Value;
            Assert.Equal([PasskeyCeremony.Encode(myKey)], issued.Credentials);
            Assert.Equal(employee, await ConfirmAsync(issued.Challenge, myKey, mine));
            // التحدي لمرة واحدة.
            await Assert.ThrowsAnyAsync<Exception>(() => ConfirmAsync(issued.Challenge, myKey, mine));

            // بصمة زميل على الهاتف نفسه لا تؤكد حركتي.
            var second = (await passkeys.PunchOptionsAsync(device, employee, default))!.Value;
            Assert.Equal("UNKNOWN_KEY", (await Assert.ThrowsAsync<PasskeyRejectedException>(() => ConfirmAsync(second.Challenge, theirKey, theirs))).Code);
            // ولا تحدي زميل.
            var other = (await passkeys.PunchOptionsAsync(device, colleague, default))!.Value;
            await Assert.ThrowsAnyAsync<Exception>(() => ConfirmAsync(other.Challenge, myKey, mine));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await RunAsync(options, $"IF DB_ID(N'{options.Database}') IS NOT NULL BEGIN ALTER DATABASE [{options.Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{options.Database}]; END");
        }
    }

    private static async Task AddAsync(PlatformOptions options, Guid device, Guid user, byte[] credential, ECDsa key)
    {
        var point = key.ExportParameters(false).Q;
        await RunAsync(options,
            $"""
             INSERT INTO [{options.Database}].dbo.DevicePasskeys (CredentialID, DeviceID, CompanyID, UserID, UserName, PublicKeyX, PublicKeyY)
             VALUES (0x{Convert.ToHexString(credential)}, '{device}', NEWID(), '{user}', N'موظف', 0x{Convert.ToHexString(point.X!)}, 0x{Convert.ToHexString(point.Y!)});
             """);
    }

    private static async Task RunAsync(PlatformOptions options, string sql)
    {
        await using var connection = new SqlConnection(options.ConnectionString("master"));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
