using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Setup;
using XtraPOS.Api.Sync;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>حفظ زبون وتعديله بعد وصول رسالته على واتساب، على قاعدة حقيقية (يُتخطى دون SQL Server).</summary>
public class WhatsAppVerifiedCustomerTests
{
    [Fact]
    public async Task Verified_message_saves_a_new_customer_and_verifies_a_changed_phone_once()
    {
        await using var central = await FollowerCentralDatabase.CreateAsync("WhatsAppVerify");
        if (central is null) return;
        var endpoints = FollowerCentralFlowTests.Endpoints(central);
        var host = new FollowerCentralFlowTests.TestHost();
        var directory = Directory.CreateTempSubdirectory().FullName;
        var service = new CustomerMasterService(
            central.Connections,
            endpoints,
            new CustomerPasskeyService(central.Connections),
            new MembershipService(central.Connections, endpoints, new LocalAppHostState(null, null), new MembershipRelay(directory), Options.Create(new MembershipOptions())),
            new BranchCardOutboxSync(central.Connections, endpoints, NullLogger<BranchCardOutboxSync>.Instance),
            host,
            NullLogger<CustomerMasterService>.Instance);
        await central.ExecuteAsync("IF NOT EXISTS (SELECT 1 FROM dbo.PriceTypes) INSERT INTO dbo.PriceTypes (PriceTypeID, PriceCode, PriceName, IsActive) VALUES (NEWID(), N'Price0', N'عادي', 1);");
        var price = (Guid)(await central.ScalarAsync("SELECT TOP (1) PriceTypeID FROM dbo.PriceTypes;"))!;

        async Task<Guid> VerifiedAsync(string phone)
        {
            var id = Guid.NewGuid();
            await using var connection = await central.OpenAsync();
            await WhatsAppCustomerVerification.SaveAsync(connection, id, FollowerCentralDatabase.Business, phone, CancellationToken.None);
            await WhatsAppCustomerVerification.SaveAsync(connection, id, FollowerCentralDatabase.Business, phone, CancellationToken.None);
            Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.CustomerPhoneVerificationChallenges WHERE VerificationID = '{id}';"));
            return id;
        }

        CustomerWriteRequest Request(string local, string country, Guid? verification, string? version = null) => new()
        {
            CustomerNumber = "7001", Name = "زبون واتساب", Phone = local, WhatsAppCountryCode = country, PriceTypeId = price, VerificationId = verification, RowVersion = version,
        };

        var first = await VerifiedAsync("+970591111111");
        await Assert.ThrowsAsync<CustomerMasterException>(() => central.AsFollowerAsync(() => service.CreateAsync(FollowerCentralDatabase.User, Request("592222222", "970", first), CancellationToken.None)));
        var created = (await central.AsFollowerAsync(() => service.CreateAsync(FollowerCentralDatabase.User, Request("591111111", "970", first), CancellationToken.None))).Customer;
        Assert.Equal("Verified", created.PhoneVerificationStatus);

        async Task<string> StateAsync() => (string)(await central.ScalarAsync($"SELECT PhoneVerificationStatus + N'|' + ISNULL(PhoneVerifiedE164, N'-') FROM dbo.Customers WHERE CustomerID = '{created.CustomerId}';"))!;
        Assert.Equal("Verified|+970591111111", await StateAsync());

        // رقم جديد بلا تحقق، أو بتحقق مستعمل: يُحفظ «غير محقق» كما كان.
        var changed = (await central.AsFollowerAsync(() => service.UpdateAsync(FollowerCentralDatabase.User, created.CustomerId, Request("593333333", "972", first, created.RowVersion), CancellationToken.None))).Customer;
        Assert.Equal("Unverified|-", await StateAsync());

        var second = await VerifiedAsync("+972593333333");
        var verified = (await central.AsFollowerAsync(() => service.UpdateAsync(FollowerCentralDatabase.User, created.CustomerId, Request("593333333", "972", second, changed.RowVersion), CancellationToken.None))).Customer;
        Assert.Equal("Verified|+972593333333", await StateAsync());

        // حفظ ثانٍ من الشاشة نفسها بالطلب نفسه لا يفشل ولا يلغي التحقق.
        await central.AsFollowerAsync(() => service.UpdateAsync(FollowerCentralDatabase.User, created.CustomerId, Request("593333333", "972", second, verified.RowVersion), CancellationToken.None));
        Assert.Equal("Verified|+972593333333", await StateAsync());
    }
}
