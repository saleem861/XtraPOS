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

        // التسجيل: تحقق بمقدمة 972 والكاشير حفظ الرقم بمقدمة 970، فيبقى محققاً.
        var other = await VerifiedAsync("+972596666666");
        var swapped = (await central.AsFollowerAsync(() => service.CreateAsync(FollowerCentralDatabase.User, new CustomerWriteRequest { CustomerNumber = "777", Name = "مقدمة أخرى", Phone = "596666666", WhatsAppCountryCode = "970", PriceTypeId = price, VerificationId = other }, CancellationToken.None))).Customer;
        Assert.Equal("Verified", (string)(await central.ScalarAsync($"SELECT PhoneVerificationStatus FROM dbo.Customers WHERE CustomerID = '{swapped.CustomerId}';"))!);

        // شاشة البيع: الرقم يُعرف بمقدمتيه، وبهاتف الزبون أو رقمه إن لم يُحفظ له واتساب.
        Task<Guid?> FindAsync(string phone) => central.AsFollowerAsync(() => service.FindByWhatsAppAsync(phone, CancellationToken.None));
        Assert.Equal(created.CustomerId, await FindAsync("+970593333333"));
        Assert.Null(await FindAsync("+970594444444"));
        var plain = (await central.AsFollowerAsync(() => service.CreateAsync(FollowerCentralDatabase.User, new CustomerWriteRequest { CustomerNumber = "0594444444", Name = "زبون قديم", PriceTypeId = price, WithoutElectronicId = true }, CancellationToken.None))).Customer;
        Assert.Equal(plain.CustomerId, await FindAsync("+972594444444"));

        // زبون قديم عُرف برقمه ولم يُحفظ له واتساب: يحتاج الاعتماد التلقائي، ومن حُفظ له محققاً لا يحتاجه.
        Assert.True(await central.AsFollowerAsync(() => service.NeedsWhatsAppConfirmAsync(plain.CustomerId, "+972594444444", CancellationToken.None)));
        Assert.False(await central.AsFollowerAsync(() => service.NeedsWhatsAppConfirmAsync(created.CustomerId, "+970593333333", CancellationToken.None)));

        // «ربط بزبون موجود»: رقم الرسالة يُحفظ للزبون محققاً، مرة واحدة.
        var third = await VerifiedAsync("+970595555555");
        await central.AsFollowerAsync(() => service.LinkVerifiedPhoneAsync(FollowerCentralDatabase.User, plain.CustomerId, third, CancellationToken.None));
        Assert.Equal("+970595555555|0595555555|Verified", (string)(await central.ScalarAsync($"SELECT WhatsAppPhoneE164 + N'|' + Phone + N'|' + PhoneVerificationStatus FROM dbo.Customers WHERE CustomerID = '{plain.CustomerId}';"))!);
        Assert.Equal(plain.CustomerId, await FindAsync("+972595555555"));
        Assert.False(await central.AsFollowerAsync(() => service.NeedsWhatsAppConfirmAsync(plain.CustomerId, "+972595555555", CancellationToken.None)));
        await Assert.ThrowsAsync<CustomerMasterException>(() => central.AsFollowerAsync(() => service.LinkVerifiedPhoneAsync(FollowerCentralDatabase.User, created.CustomerId, third, CancellationToken.None)));

        // رقم محفوظ كواتساب لزبون يتقدم على زبون آخر رقمه مطابق.
        await central.AsFollowerAsync(() => service.CreateAsync(FollowerCentralDatabase.User, new CustomerWriteRequest { CustomerNumber = "0595555555", Name = "رقم مكرر", PriceTypeId = price, WithoutElectronicId = true }, CancellationToken.None));
        Assert.Equal(plain.CustomerId, await FindAsync("+970595555555"));

        // «أرقام واتساب المربوطة»: الرقم المربوط برسالة يظهر، ويُضاف غيره يدوياً بلا حد، ويُحذف.
        Task<IReadOnlyList<CustomerWhatsAppNumber>> NumbersAsync() => central.AsFollowerAsync(() => service.ListWhatsAppNumbersAsync(plain.CustomerId, CancellationToken.None));
        Assert.Equal(["+970595555555"], (await NumbersAsync()).Select(row => row.PhoneE164));
        var added = await central.AsFollowerAsync(() => service.AddWhatsAppNumberAsync(FollowerCentralDatabase.User, plain.CustomerId, "0597777777", null, CancellationToken.None));
        Assert.Equal(["+970595555555", "+970597777777"], added.Select(row => row.PhoneE164));
        Assert.Equal("Manual", added[1].Source);
        Assert.Equal(plain.CustomerId, await FindAsync("+972597777777"));
        // الرقم نفسه بالمقدمة الأخرى مرفوض للزبون نفسه، ورقم زبون آخر مرفوض.
        await Assert.ThrowsAsync<CustomerMasterException>(() => central.AsFollowerAsync(() => service.AddWhatsAppNumberAsync(FollowerCentralDatabase.User, plain.CustomerId, "+972597777777", null, CancellationToken.None)));
        await Assert.ThrowsAsync<CustomerMasterException>(() => central.AsFollowerAsync(() => service.AddWhatsAppNumberAsync(FollowerCentralDatabase.User, plain.CustomerId, "+970593333333", null, CancellationToken.None)));
        // رمز OTP من تطبيق الزبون: الأرقام كلها بصورة واحدة (هاتف، واتساب، رقم زبون، ورقم مضاف).
        var phones = await central.AsFollowerAsync(() => service.MemberPhonesAsync(CancellationToken.None));
        foreach (var expected in new[] { "0593333333", "0596666666", "0594444444", "0595555555", "0597777777" }) Assert.Contains(expected, phones);
        // حذف الرقم المحقق في البطاقة: يحل مكانه الرقم الباقي، ثم حذف الأخير يترك البطاقة بلا واتساب.
        var left = await central.AsFollowerAsync(() => service.RemoveWhatsAppNumberAsync(FollowerCentralDatabase.User, plain.CustomerId, added[0].NumberId, CancellationToken.None));
        Assert.Equal(["+970597777777"], left.Select(row => row.PhoneE164));
        Assert.Equal("+970597777777|Verified", (string)(await central.ScalarAsync($"SELECT WhatsAppPhoneE164 + N'|' + PhoneVerificationStatus FROM dbo.Customers WHERE CustomerID = '{plain.CustomerId}';"))!);
        Assert.Empty(await central.AsFollowerAsync(() => service.RemoveWhatsAppNumberAsync(FollowerCentralDatabase.User, plain.CustomerId, left[0].NumberId, CancellationToken.None)));
        Assert.Equal("Unverified", (string)(await central.ScalarAsync($"SELECT PhoneVerificationStatus FROM dbo.Customers WHERE CustomerID = '{plain.CustomerId}' AND WhatsAppPhoneE164 IS NULL;"))!);
        Assert.Null(await FindAsync("+970597777777"));
    }
}
