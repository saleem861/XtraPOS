using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Membership;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«بطاقة العضوية في المحفظة» (18 ديسمبر 2026): رقم الباركود، بطاقة Google، ملف Apple، والوسيط.</summary>
public class MembershipWalletCardTests
{
    private static readonly MembershipWalletCardFace Face = MembershipWalletCardFace.From(
        "9944000000000000", "أحمد خليل", "0599123456", "محل التجربة",
        new MembershipCardDesign { Title = "عالم المدخن", Address = "الخليل - شارع السلام", Background = "#0a7d4f", ColorByTier = false }, "ذهبي");

    [Fact]
    public void CardNumberIsSixteenDigitsWithTheCustomerPrefixAndACheckDigit()
    {
        for (var index = 0; index < 200; index++)
        {
            var number = MembershipWalletCard.NewNumber();
            Assert.Equal(16, number.Length);
            Assert.StartsWith("9944", number);
            Assert.All(number, item => Assert.InRange(item, '0', '9'));
            Assert.True(MembershipWalletCard.IsNumber(number));
            // رقم واحد خاطئ يُرفض.
            var wrong = number[..15] + (char)('0' + (number[15] - '0' + 1) % 10);
            Assert.False(MembershipWalletCard.IsNumber(wrong));
        }
    }

    [Theory]
    [InlineData("6281000123456")] // باركود صنف EAN-13
    [InlineData("9944")]
    [InlineData("1234000000000000")]
    [InlineData("99440000000000001")]
    [InlineData("")]
    public void ItemBarcodesAreNotCards(string value)
    {
        Assert.False(MembershipWalletCard.IsNumber(value));
        Assert.Null(MembershipWalletCard.Normalize(value));
    }

    [Fact]
    public void ScannerOutputWithSpacesOrArabicDigitsIsRead()
    {
        Assert.Equal("9944000000000000", MembershipWalletCard.Normalize(" 9944 0000 0000 0000\r\n"));
        Assert.Equal("9944000000000000", MembershipWalletCard.Normalize("٩٩٤٤٠٠٠٠٠٠٠٠٠٠٠٠"));
        Assert.Null(MembershipWalletCard.Normalize("9944000000000000x"));
        Assert.Equal("9944 0000 0000 0000", MembershipWalletCard.Spaced("9944000000000000"));
    }

    [Fact]
    public void DesignFromSettingsDrivesTheCardFace()
    {
        Assert.Equal("عالم المدخن", Face.Title);
        Assert.Equal("بطاقة عضوية", Face.Subtitle);
        Assert.Equal("#0A7D4F", Face.Background);
        Assert.Equal("ذهبي", Face.Tier);

        // بلا تصميم محفوظ: اسم المحل عنواناً، واللون الافتراضي، و«عضو» لمن لا يُعرف تصنيفه.
        var plain = MembershipWalletCardFace.From("9944000000000000", "سعاد", null, "محل التجربة", null, null);
        Assert.Equal("محل التجربة", plain.Title);
        Assert.Equal(MembershipCardDesign.DefaultBackground, plain.Background);
        Assert.Equal("عضو", plain.Tier);

        var hidden = MembershipWalletCardFace.From("9944000000000000", "سعاد", null, "محل", new MembershipCardDesign { ShowTier = false, Background = "red", ColorByTier = false }, "ذهبي");
        Assert.Null(hidden.Tier);
        Assert.Equal(MembershipCardDesign.DefaultBackground, hidden.Background);
    }

    [Fact]
    public void ACardWithNoNameIsNotShownToTheCashierAsACustomerName()
    {
        Assert.Null(MembershipWalletCard.KnownName(MembershipWalletCard.GuestName));
        Assert.Null(MembershipWalletCard.KnownName(null));
        Assert.Equal("أحمد خليل", MembershipWalletCard.KnownName(" أحمد خليل "));
        Assert.Equal("بطاقة عضوية · …0000", MembershipWalletCard.Display("9944000000000000", MembershipWalletCard.GuestName, null));
    }

    [Fact]
    public void NameAndPhoneAreCleaned()
    {
        Assert.Equal("أحمد خليل", MembershipWalletCard.CleanName("  أحمد \n  خليل "));
        Assert.Null(MembershipWalletCard.CleanName("ا"));
        Assert.Equal("0599123456", MembershipWalletCard.CleanPhone("0599-123 456"));
        Assert.Equal("+970599123456", MembershipWalletCard.CleanPhone("+970 599 123456"));
        Assert.Null(MembershipWalletCard.CleanPhone("12"));
        Assert.Equal("بطاقة عضوية · أحمد · 0599123456 · …0000", MembershipWalletCard.Display("9944000000000000", "أحمد", "0599123456"));
    }

    [Fact]
    public void GoogleSaveLinkIsASignedJwtCarryingACode128Barcode()
    {
        using var rsa = RSA.Create(2048);
        var account = new GoogleWalletPass.ServiceAccount("wallet@example.iam.gserviceaccount.com", rsa.ExportPkcs8PrivateKeyPem());
        var url = GoogleWalletPass.SaveUrl("3388000000012345678", account, "https://app.vellpos.com", Face, new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc));

        const string prefix = "https://pay.google.com/gp/v/save/";
        Assert.StartsWith(prefix, url);
        var parts = url[prefix.Length..].Split('.');
        Assert.Equal(3, parts.Length);
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        using var claims = JsonDocument.Parse(Decode(parts[1]));
        var root = claims.RootElement;
        Assert.Equal("savetowallet", root.GetProperty("typ").GetString());
        Assert.Equal("google", root.GetProperty("aud").GetString());
        Assert.Equal("wallet@example.iam.gserviceaccount.com", root.GetProperty("iss").GetString());
        var card = root.GetProperty("payload").GetProperty("genericObjects")[0];
        Assert.Equal("3388000000012345678.c9944000000000000", card.GetProperty("id").GetString());
        Assert.Equal("3388000000012345678.vellpos_member", card.GetProperty("classId").GetString());
        Assert.Equal("CODE_128", card.GetProperty("barcode").GetProperty("type").GetString());
        Assert.Equal("9944000000000000", card.GetProperty("barcode").GetProperty("value").GetString());
        Assert.Equal("عالم المدخن", card.GetProperty("cardTitle").GetProperty("defaultValue").GetProperty("value").GetString());
        Assert.Equal("أحمد خليل", card.GetProperty("header").GetProperty("defaultValue").GetProperty("value").GetString());
        Assert.Equal("#0A7D4F", card.GetProperty("hexBackgroundColor").GetString());
        Assert.Equal("ذهبي", card.GetProperty("textModulesData")[0].GetProperty("body").GetString());
    }

    [Fact]
    public void ApplePassIsASignedArchiveWithACode128Barcode()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Pass Type ID: pass.com.example.member", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        var bytes = AppleWalletPass.Build("pass.com.example.member", "TEAM123456", Face, certificate, null, DateTime.UtcNow);

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var names = zip.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Contains("pass.json", names);
        Assert.Contains("icon.png", names);
        Assert.Contains("icon@2x.png", names);
        Assert.Contains("manifest.json", names);
        Assert.Contains("signature", names);

        using var pass = JsonDocument.Parse(Read(zip, "pass.json"));
        Assert.Equal("pass.com.example.member", pass.RootElement.GetProperty("passTypeIdentifier").GetString());
        Assert.Equal("9944000000000000", pass.RootElement.GetProperty("serialNumber").GetString());
        Assert.Equal("عالم المدخن", pass.RootElement.GetProperty("logoText").GetString());
        var barcode = pass.RootElement.GetProperty("barcodes")[0];
        Assert.Equal("PKBarcodeFormatCode128", barcode.GetProperty("format").GetString());
        Assert.Equal("9944000000000000", barcode.GetProperty("message").GetString());
        Assert.Equal("أحمد خليل", pass.RootElement.GetProperty("storeCard").GetProperty("primaryFields")[0].GetProperty("value").GetString());

        // manifest يطابق الملفات، والتوقيع يطابق manifest.
        var manifestBytes = Read(zip, "manifest.json");
        using var manifest = JsonDocument.Parse(manifestBytes);
        Assert.Equal(Convert.ToHexString(SHA1.HashData(Read(zip, "pass.json"))).ToLowerInvariant(), manifest.RootElement.GetProperty("pass.json").GetString());
        var cms = new SignedCms(new ContentInfo(manifestBytes), detached: true);
        cms.Decode(Read(zip, "signature"));
        cms.CheckSignature(verifySignatureOnly: true);

        // الأيقونة PNG صحيح.
        var icon = Read(zip, "icon.png");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, icon[..8]);
        Assert.Equal("rgb(255, 255, 255)", AppleWalletPass.Readable("#0A7D4F"));
        Assert.Equal("rgb(20, 24, 31)", AppleWalletPass.Readable("#FFF4C2"));
    }

    [Fact]
    public void CardFromTheCounterCodeReachesThePointOfSaleAsAScannedAccount()
    {
        using var directory = new TempDirectory();
        var relay = new MembershipRelay(directory.Path);
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var token = MembershipTokens.CreateOpaqueToken();
        relay.TouchCounter(token, now, "محل التجربة", "الفرع الأول", new MembershipCardDesign { Title = "عالم المدخن" });

        var context = relay.ReadWalletContext(token, now);
        Assert.Equal("Counter", context?.Kind);
        Assert.Equal("عالم المدخن", context?.Card?.Title);
        // نشر لاحق بلا تصميم (استطلاع البيع) لا يمسح التصميم.
        relay.TouchCounter(token, now, "محل التجربة", "الفرع الأول");
        Assert.Equal("عالم المدخن", relay.ReadWalletContext(token, now)?.Card?.Title);

        var display = MembershipWalletCard.Display(Face.Number, Face.Name, Face.Phone);
        Assert.True(relay.CompleteCounterRemembered(token, MembershipWalletCard.Provider, Face.Number, display, display, now));
        var view = relay.ReadCounter(token, now);
        Assert.Equal("Verified", view?.Status);
        Assert.Equal("Wallet", view?.Provider);
        Assert.Equal(Face.Number, view?.Subject);
        Assert.Equal(display, view?.Email);

        // نقطة غير نشطة (لا شاشة بيع مفتوحة): البطاقة لا تُسلَّم، لكنها محفوظة ليُقرأ اسمها عند مسح الباركود لاحقاً.
        Assert.False(relay.CompleteCounterRemembered(token, MembershipWalletCard.Provider, Face.Number, display, display, now.AddMinutes(5)));
        relay.SaveCard(new MembershipWalletCardInfo(Face.Number, Face.Name, Face.Phone), now);
        Assert.Equal("أحمد خليل", relay.ReadCard(Face.Number)?.Name);
        Assert.Null(relay.ReadCard("9944000000000016"));
        Assert.Equal("أحمد خليل", new MembershipRelay(directory.Path).ReadCard(Face.Number)?.Name);
    }

    [Fact]
    public void CardFromACustomerEnrollmentCodeIsHandedToTheCashierAsAProvenAccount()
    {
        using var directory = new TempDirectory();
        var relay = new MembershipRelay(directory.Path);
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var token = MembershipTokens.CreateOpaqueToken();
        relay.Publish(new SharedEnrollmentPublish
        {
            EnrollmentId = Guid.NewGuid(),
            BusinessId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            CashierUserId = Guid.NewGuid(),
            Token = token,
            ExpiresAtUtc = now.AddMinutes(5),
            ShopName = "محل التجربة",
            CustomerName = "أحمد خليل",
            Tier = "ذهبي",
        }, now);

        var context = relay.ReadWalletContext(token, now);
        Assert.Equal("Enrollment", context?.Kind);
        Assert.Equal("أحمد خليل", context?.CustomerName);
        Assert.Equal("ذهبي", context?.Tier);

        Assert.True(relay.CompleteEnrollmentCard(token, Face.Number, "بطاقة محفظة · أحمد خليل", now));
        var ready = relay.Read(token, now);
        Assert.Equal("Wallet", ready?.Provider);
        Assert.Equal(Face.Number, ready?.Subject);
        Assert.NotNull(ready?.AttemptId);

        Assert.Equal("Expired", relay.ReadWalletContext(token, now.AddMinutes(6))?.Kind);
        Assert.False(relay.CompleteEnrollmentCard(token, Face.Number, "x", now.AddMinutes(6)));
    }

    [Fact]
    public void WalletIdentitiesAreAllowedByTheMigrationOnBothDatabases()
    {
        Assert.Equal("083_MembershipWalletCards", XtraPOS.Api.Data.Migrations.MigrationRunner.MembershipWalletCardsMigrationId);
        Assert.Equal("082_CentralMembershipWalletCards", XtraPOS.Api.Data.Central.CentralMigrationRunner.MembershipWalletCardsMigrationId);
        using var stream = typeof(MembershipWalletCard).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.MembershipWalletCards.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("N''Wallet''", sql, StringComparison.Ordinal);
        Assert.Contains("MembershipCardDesigns", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void CardCreationIsRateLimitedPerAddress()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var address = "test-" + Guid.NewGuid();
        for (var index = 0; index < 120; index++) Assert.True(MembershipWalletEndpoints.Allow(address, now));
        Assert.False(MembershipWalletEndpoints.Allow(address, now));
        Assert.True(MembershipWalletEndpoints.Allow(address, now.AddMinutes(11)));
    }

    private static byte[] Read(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static byte[] Decode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "xtrapos-wallet-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }
}
