using Xunit;
using XtraPOS.Api.Data;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Tests;

/// <summary>الفرع بلا إنترنت (18 ديسمبر 2026): لا انتظار للمركز بعد أن يعرف الفحص أنه منقطع.</summary>
[Collection(nameof(CentralReachabilityTests))]
public sealed class CentralReachabilityTests
{
    private static SqlEndpointSettings Settings(string role) =>
        new(role, SqlEndpointSettings.Remote, "central.example", null, 1433, "XtraPOS_Central", SqlEndpointSettings.SqlLogin, "user", "secret", true, true);

    [Fact]
    public void Offline_central_gets_a_one_second_connect_timeout_and_online_keeps_eight()
    {
        try
        {
            CentralReachability.MarkOnline();
            Assert.Contains("Connect Timeout=8", Settings(DatabaseRole.Central).BuildConnectionString("XtraPOS_Central"));

            CentralReachability.MarkOffline();
            Assert.True(CentralReachability.IsOffline);
            Assert.NotNull(CentralReachability.OfflineSince);
            Assert.Contains("Connect Timeout=1", Settings(DatabaseRole.Central).BuildConnectionString("XtraPOS_Central"));
            Assert.Equal(1, CentralReachability.ConnectTimeout(6));

            // قاعدة فرع بعيدة ليست المركز: مهلتها لا تتغير.
            Assert.Contains("Connect Timeout=8", Settings(DatabaseRole.BranchRemote).BuildConnectionString("XtraPOS_Branch_02"));

            CentralReachability.MarkOnline();
            Assert.False(CentralReachability.IsOffline);
            Assert.Null(CentralReachability.OfflineSince);
            Assert.Equal(6, CentralReachability.ConnectTimeout(6));
        }
        finally
        {
            CentralReachability.ResetForTests();
        }
    }

    [Fact]
    public void Offline_answer_only_covers_network_failures()
    {
        try
        {
            CentralReachability.MarkOnline();
            Assert.False(CentralOfflineAnswer.Matches(new InvalidOperationException("other")));
            Assert.False(CentralOfflineAnswer.Matches(new ArgumentException("x")));
            Assert.Contains("البيع", CentralOfflineAnswer.Message);
        }
        finally
        {
            CentralReachability.ResetForTests();
        }
    }
}
