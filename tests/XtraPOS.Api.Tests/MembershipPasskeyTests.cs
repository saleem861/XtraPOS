using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using XtraPOS.Api.Membership;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«العضوية بالبصمة» (18 ديسمبر 2026): التحقق من WebAuthn، الرمز المتغير، واسم زبون البيع على رمز النقطة.</summary>
public class MembershipPasskeyTests
{
    private const string Origin = "https://app.vellpos.com";
    private static readonly byte[] CredentialId = Enumerable.Range(1, 20).Select(item => (byte)item).ToArray();

    private static byte[] ClientData(string type, byte[] challenge, string origin = Origin) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type, challenge = WebEncoders.Base64UrlEncode(challenge), origin, crossOrigin = false });

    private static byte[] AuthData(byte flags, uint count, ECDsa? attested = null, string rpId = "app.vellpos.com")
    {
        using var stream = new MemoryStream();
        stream.Write(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        stream.WriteByte(flags);
        stream.Write([(byte)(count >> 24), (byte)(count >> 16), (byte)(count >> 8), (byte)count]);
        if (attested is not null)
        {
            stream.Write(new byte[16]);
            stream.Write([(byte)(CredentialId.Length >> 8), (byte)CredentialId.Length]);
            stream.Write(CredentialId);
            var point = attested.ExportParameters(false).Q;
            var cose = new CborWriter();
            cose.WriteStartMap(5);
            cose.WriteInt32(1); cose.WriteInt32(2);
            cose.WriteInt32(3); cose.WriteInt32(-7);
            cose.WriteInt32(-1); cose.WriteInt32(1);
            cose.WriteInt32(-2); cose.WriteByteString(point.X!);
            cose.WriteInt32(-3); cose.WriteByteString(point.Y!);
            cose.WriteEndMap();
            stream.Write(cose.Encode());
        }
        return stream.ToArray();
    }

    private static byte[] Attestation(byte[] authData)
    {
        var writer = new CborWriter();
        writer.WriteStartMap(3);
        writer.WriteTextString("fmt"); writer.WriteTextString("none");
        writer.WriteTextString("attStmt"); writer.WriteStartMap(0); writer.WriteEndMap();
        writer.WriteTextString("authData"); writer.WriteByteString(authData);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static byte[] Sign(ECDsa key, byte[] authData, byte[] clientData) =>
        key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    [Fact]
    public void RegistrationThenAssertionVerifyWithTheStoredKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var challenge = RandomNumberGenerator.GetBytes(32);
        var registered = MembershipPasskey.VerifyRegistration(ClientData("webauthn.create", challenge), Attestation(AuthData(0x45, 0, key)), challenge, Origin);
        Assert.NotNull(registered);
        Assert.Equal(WebEncoders.Base64UrlEncode(CredentialId), registered!.CredentialId);

        var next = RandomNumberGenerator.GetBytes(32);
        var authData = AuthData(0x05, 7);
        var clientData = ClientData("webauthn.get", next);
        Assert.Equal(7u, MembershipPasskey.VerifyAssertion(clientData, authData, Sign(key, authData, clientData), registered.PublicKey, next, Origin));

        // مفتاح آخر، تحدٍّ آخر، موقع آخر، أو بلا بصمة: يُرفض.
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(MembershipPasskey.VerifyAssertion(clientData, authData, Sign(other, authData, clientData), registered.PublicKey, next, Origin));
        Assert.Null(MembershipPasskey.VerifyAssertion(clientData, authData, Sign(key, authData, clientData), registered.PublicKey, challenge, Origin));
        var foreign = ClientData("webauthn.get", next, "https://evil.example");
        Assert.Null(MembershipPasskey.VerifyAssertion(foreign, authData, Sign(key, authData, foreign), registered.PublicKey, next, Origin));
        var untouched = AuthData(0x01, 8);
        Assert.Null(MembershipPasskey.VerifyAssertion(clientData, untouched, Sign(key, untouched, clientData), registered.PublicKey, next, Origin));
        var otherSite = AuthData(0x05, 8, null, "evil.example");
        Assert.Null(MembershipPasskey.VerifyAssertion(clientData, otherSite, Sign(key, otherSite, clientData), registered.PublicKey, next, Origin));
    }

    [Fact]
    public void RegistrationRejectsWrongChallengeTypeOrMissingFingerprint()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var challenge = RandomNumberGenerator.GetBytes(32);
        var good = Attestation(AuthData(0x45, 0, key));
        Assert.Null(MembershipPasskey.VerifyRegistration(ClientData("webauthn.create", RandomNumberGenerator.GetBytes(32)), good, challenge, Origin));
        Assert.Null(MembershipPasskey.VerifyRegistration(ClientData("webauthn.get", challenge), good, challenge, Origin));
        Assert.Null(MembershipPasskey.VerifyRegistration(ClientData("webauthn.create", challenge), Attestation(AuthData(0x41, 0, key)), challenge, Origin));
        Assert.Null(MembershipPasskey.VerifyRegistration(ClientData("webauthn.create", challenge), [1, 2, 3], challenge, Origin));
        Assert.Null(MembershipPasskey.VerifyRegistration(null, good, challenge, Origin));
    }

    [Fact]
    public void LiveCodeHasItsOwnPrefixAndWorksOnceForOneMinute()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xtrapos-passkeys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MembershipPasskeyStore(directory);
            var now = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var code = store.NewCode("9944000000000000", now).Code;
            Assert.StartsWith("9945", code);
            Assert.Equal(16, code.Length);
            Assert.Null(MembershipWalletCard.Normalize(code));
            Assert.Equal(code, MembershipLiveCode.Normalize(" " + code[..4] + " " + code[4..] + "\n"));

            // مسح واحد فقط: صورة الرمز لا تنفع بعد مسحه.
            Assert.Equal("9944000000000000", store.Redeem(code, now.AddSeconds(20)));
            Assert.Null(store.Redeem(code, now.AddSeconds(21)));

            // رمز جديد يلغي السابق، وينتهي بعد دقيقة (مع مهلة قصيرة).
            var first = store.NewCode("9944000000000000", now).Code;
            var second = store.NewCode("9944000000000000", now.AddSeconds(50)).Code;
            Assert.Null(store.Redeem(first, now.AddSeconds(51)));
            Assert.Null(store.Redeem(second, now.AddSeconds(50 + 71)));
            Assert.Null(store.Redeem("9945000000000000", now));
            Assert.Null(store.Redeem("6291041500213", now));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void FourDigitCodeWorksOnceForItsOwnShopAndCannotBeGuessed()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xtrapos-passkeys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MembershipPasskeyStore(directory);
            var now = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var shop = Guid.NewGuid();
            var issued = store.NewCode("9944000000000000", now, shop);
            Assert.NotNull(issued.Short);
            Assert.Equal(4, issued.Short!.Length);
            Assert.InRange(int.Parse(issued.Short), 1000, 9999);
            // بلا شركة معروفة لا رقم قصير.
            Assert.Null(store.NewCode("9944000000000018", now).Short);

            // شركة أخرى لا تدخل بهذا الرقم، وصاحبة البطاقة تدخل مرة واحدة، والرمز الطويل يُلغى معه.
            Assert.Null(store.RedeemShort(issued.Short, Guid.NewGuid(), now));
            Assert.Equal("9944000000000000", store.RedeemShort(issued.Short, shop, now.AddSeconds(30)));
            Assert.Null(store.RedeemShort(issued.Short, shop, now.AddSeconds(31)));
            Assert.Null(store.Redeem(issued.Code, now.AddSeconds(31)));

            // منتهٍ بعد دقيقة.
            var late = store.NewCode("9944000000000000", now, shop);
            Assert.Null(store.RedeemShort(late.Short, shop, now.AddSeconds(71)));

            // تخمين: بعد 8 أخطاء تُرفض حتى المحاولة الصحيحة إلى أن تنقضي 5 دقائق.
            var guessed = Guid.NewGuid();
            var real = store.NewCode("9944000000000026", now, guessed);
            for (var index = 0; index < 8; index++) Assert.Null(store.RedeemShort(real.Short == "1000" ? "1001" : "1000", guessed, now));
            Assert.Null(store.RedeemShort(real.Short, guessed, now.AddSeconds(5)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void PasskeysSurviveARestartAndKeepTheCardFace()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xtrapos-passkeys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var face = MembershipWalletCardFace.From("9944000000000000", "أحمد خليل", null, "محل التجربة", new MembershipCardDesign { Title = "عالم المدخن" }, "ذهبي");
            var now = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            new MembershipPasskeyStore(directory).Save(new MembershipPasskey.Registered("cred-1", [1, 2, 3], 0), face, now);

            var reopened = new MembershipPasskeyStore(directory);
            var found = reopened.Find("cred-1");
            Assert.Equal("أحمد خليل", found?.Face.Name);
            Assert.Equal("عالم المدخن", found?.Face.Title);
            Assert.Equal([1, 2, 3], found?.PublicKey);
            Assert.True(reopened.HasPasskey("9944000000000000"));
            Assert.Null(reopened.Find("cred-2"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CounterCodeShowsTheSaleCustomerOnceUntilTheCashierEntersHimAgain()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xtrapos-relay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var relay = new MembershipRelay(directory);
            var now = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var token = MembershipTokens.CreateOpaqueToken();
            relay.TouchCounter(token, now, "محل التجربة");
            Assert.Null(relay.ReadWalletContext(token, now)?.CustomerName);

            relay.TouchCounter(token, now, null, null, null, new MembershipCounterCustomer("sale1", "يحيى خضر", "0599000111", "ذهبي"));
            var context = relay.ReadWalletContext(token, now);
            Assert.Equal("Counter", context?.Kind);
            Assert.Equal("يحيى خضر", context?.CustomerName);
            Assert.Equal("ذهبي", context?.Tier);

            // بطاقة واحدة لكل إدخال: بعد إنشائها يُرفض الرمز لهذا الزبون.
            relay.MarkCounterCustomerUsed(token);
            relay.TouchCounter(token, now, null, null, null, new MembershipCounterCustomer("sale1", "يحيى خضر", null, "ذهبي"));
            Assert.Equal("Used", relay.ReadWalletContext(token, now)?.Kind);

            // البائع أدخله من جديد (حساب آخر: ابنه أو زوجته): الرمز يعمل مرة أخرى.
            relay.TouchCounter(token, now, null, null, null, new MembershipCounterCustomer("", null, null, null));
            Assert.Null(relay.ReadWalletContext(token, now)?.CustomerName);
            relay.TouchCounter(token, now, null, null, null, new MembershipCounterCustomer("sale1", "يحيى خضر", null, "ذهبي"));
            Assert.Equal("Counter", relay.ReadWalletContext(token, now)?.Kind);

            // شاشة البيع أُغلقت (لا نشر منذ دقيقتين): الاسم لا يظهر لمن يفتح الرابط لاحقاً.
            Assert.Null(relay.ReadWalletContext(token, now.AddMinutes(3))?.CustomerName);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CardColourFollowsTheCustomerTierUnlessTurnedOff()
    {
        var design = new MembershipCardDesign { Background = "#0a7d4f" };
        Assert.Equal("#9A7400", MembershipWalletCardFace.From("9944000000000000", "أحمد", null, null, design, "ذهبي").Background);
        Assert.Equal("#5F6B7A", MembershipWalletCardFace.From("9944000000000000", "أحمد", null, null, design, "فضي").Background);
        Assert.Equal("#0A7D4F", MembershipWalletCardFace.From("9944000000000000", "أحمد", null, null, design, "السعر العادي").Background);
        Assert.Equal("#0A7D4F", MembershipWalletCardFace.From("9944000000000000", "أحمد", null, null, design with { ColorByTier = false }, "ذهبي").Background);
    }
}
