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
    public void KnownCredentialsAreTheShopsOwnFingerprintsLastUsedFirst()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xtrapos-passkeys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var shop = Guid.NewGuid();
            var now = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
            var face = MembershipWalletCardFace.From("9944000000000000", "أحمد خليل", null, "محل التجربة", null, null);
            var store = new MembershipPasskeyStore(directory);
            for (var index = 0; index < 70; index++) store.Save(new MembershipPasskey.Registered($"cred-{index}", [1], 0), face, now.AddMinutes(index), shop);
            store.Save(new MembershipPasskey.Registered("other-shop", [1], 0), face, now.AddDays(1), Guid.NewGuid());
            var password = store.SavePassword("2468", face, now.AddDays(1), shop);
            store.Used("cred-0", 1, now.AddDays(2));

            var known = store.KnownCredentials(shop);
            Assert.Equal(MembershipPasskeyStore.KnownCredentialLimit, known.Length);
            Assert.Equal("cred-0", known[0]);
            Assert.Equal("cred-69", known[1]);
            Assert.DoesNotContain("other-shop", known);
            Assert.DoesNotContain(password, known);
            Assert.Empty(store.KnownCredentials(null));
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
    public void DisplayCodeCarriesAnHourStampSoASavedLinkStopsWorking()
    {
        var secret = Enumerable.Range(1, 32).Select(item => (byte)item).ToArray();
        var token = MembershipTokens.CreateOpaqueToken();
        var now = new DateTime(2026, 12, 19, 10, 0, 30, DateTimeKind.Utc);
        var stamp = MembershipCounterStamp.Create(secret, token, now);
        Assert.NotNull(stamp);
        Assert.Equal(10, stamp!.Length);

        // بالتاريخ والساعة (قرار المالك 20 ديسمبر 2026): صالح هذه الساعة والتي تليها، وفرق دقائق في ساعة الجهاز لا يضر،
        // ثم ينتهي: رابط محفوظ في البيت لا يدخل شاشة البيع بعد ساعتين.
        Assert.True(MembershipCounterStamp.Valid(secret, token, stamp, now));
        Assert.True(MembershipCounterStamp.Valid(secret, token, stamp.ToUpperInvariant(), now.AddMinutes(45)));
        Assert.True(MembershipCounterStamp.Valid(secret, token, stamp, now.AddMinutes(90)));
        Assert.True(MembershipCounterStamp.Valid(secret, token, stamp, now.AddMinutes(-10)));
        Assert.False(MembershipCounterStamp.Valid(secret, token, stamp, now.AddHours(2)));
        Assert.False(MembershipCounterStamp.Valid(secret, token, stamp, now.AddHours(3)));
        // الدقيقة التالية الختم نفسه، والساعة التالية ختمها مختلف، والختم لا ينفع لنقطة أخرى ولا بمفتاح شركة أخرى.
        Assert.Equal(stamp, MembershipCounterStamp.Create(secret, token, now.AddMinutes(1)));
        Assert.NotEqual(stamp, MembershipCounterStamp.Create(secret, token, now.AddHours(1)));
        Assert.False(MembershipCounterStamp.Valid(secret, MembershipTokens.CreateOpaqueToken(), stamp, now));
        Assert.False(MembershipCounterStamp.Valid(Enumerable.Range(2, 32).Select(item => (byte)item).ToArray(), token, stamp, now));
        Assert.False(MembershipCounterStamp.Valid(secret, token, null, now));
        Assert.False(MembershipCounterStamp.Valid(secret, token, "", now));
        Assert.False(MembershipCounterStamp.Valid(null, token, stamp, now));
        Assert.Null(MembershipCounterStamp.Create(null, token, now));
    }

    [Fact]
    public void OnlyATillWithTheNewProgramAsksForTheStamp()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xtrapos-relay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var relay = new MembershipRelay(directory);
            var now = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var old = MembershipTokens.CreateOpaqueToken();
            relay.TouchCounter(old, now, "محل التجربة");
            Assert.False(relay.ReadWalletContext(old, now)!.Stamped);

            var fresh = MembershipTokens.CreateOpaqueToken();
            relay.TouchCounter(fresh, now, "محل التجربة", stamps: true);
            Assert.True(relay.ReadWalletContext(fresh, now)!.Stamped);
            // نشر لاحق لا يذكر الختم (اسم زبون البيع مثلاً) لا يلغي الحماية.
            relay.TouchCounter(fresh, now, null, null, null, new MembershipCounterCustomer("sale1", "يحيى خضر", null, "ذهبي"));
            Assert.True(relay.ReadWalletContext(fresh, now)!.Stamped);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CardActivatedByPasswordOpensWithItsIdAndPasswordOnlyAndLocksAfterWrongGuesses()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xtrapos-passkeys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MembershipPasskeyStore(directory);
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var business = Guid.NewGuid();
            var face = MembershipWalletCardFace.From("9944123456789015", "ابراهيم خطيب", null, "عالم المدخن", new MembershipCardDesign(), "ذهبي");
            Assert.False(MembershipPasskeyStore.PasswordAcceptable("123"));
            Assert.False(MembershipPasskeyStore.PasswordAcceptable("    "));
            Assert.True(MembershipPasskeyStore.PasswordAcceptable("1234"));

            var id = store.SavePassword("سرّي2468", face, now, business, "ذهبي");
            Assert.StartsWith(MembershipPasskeyStore.PasswordPrefix, id);
            Assert.True(store.HasPasskey(face.Number));
            // لا تُفتح من مسار البصمة، ولا بمعرّف آخر، ولا بلا كلمة السر.
            Assert.Null(store.Find(id));
            Assert.Null(store.CheckPassword(MembershipPasskeyStore.PasswordPrefix + "unknown", "سرّي2468", now, out _));
            Assert.Null(store.CheckPassword(id, null, now, out _));

            var opened = store.CheckPassword(id, "سرّي2468", now, out var locked);
            Assert.False(locked);
            Assert.Equal(face.Number, opened?.Face.Number);
            Assert.Equal(business, opened?.BusinessId);

            // بعد إعادة التشغيل تبقى البطاقة، وكلمة السر لا تُحفظ نصاً.
            var again = new MembershipPasskeyStore(directory);
            Assert.NotNull(again.CheckPassword(id, "سرّي2468", now, out _));
            Assert.DoesNotContain("سرّي2468", File.ReadAllText(Path.Combine(directory, "membership-passkeys.json")));

            // خمس محاولات خاطئة تقفل البطاقة ربع ساعة حتى على كلمة السر الصحيحة.
            for (var attempt = 1; attempt <= MembershipPasskeyStore.PasswordMaxWrong; attempt++)
            {
                Assert.Null(again.CheckPassword(id, "0000", now, out locked));
                Assert.Equal(attempt == MembershipPasskeyStore.PasswordMaxWrong, locked);
            }
            Assert.Null(again.CheckPassword(id, "سرّي2468", now.AddMinutes(5), out locked));
            Assert.True(locked);
            Assert.NotNull(again.CheckPassword(id, "سرّي2468", now.AddMinutes(16), out locked));
            Assert.False(locked);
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

    // ---------------------------------------------------------------- 19 ديسمبر 2026: تحقق بلا شبكة، أيقونة، ترقية القدامى

    private static string Scratch() => Directory.CreateTempSubdirectory("xtrapos-signed-").FullName;

    [Fact]
    public void SignedCodeIsVerifiedWithTheCompanyKeyAloneAndCarriesTheCardAndTime()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var card = MembershipWalletCard.NewNumber();
        var now = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);

        var code = MembershipSignedCode.Create(card, now, secret)!;

        Assert.Equal(MembershipSignedCode.Length, code.Length);
        Assert.StartsWith("9946", code, StringComparison.Ordinal);
        Assert.All(code, item => Assert.True(char.IsAsciiDigit(item)));
        var read = MembershipSignedCode.Read(code, secret);
        Assert.Equal(card, read?.Number);
        Assert.Equal(now, read?.IssuedAtUtc);
        // قارئ الباركود بلوحة عربية أو بفراغات.
        var arabic = string.Concat(code.Select(item => (char)('\u0660' + (item - '0'))));
        Assert.Equal(card, MembershipSignedCode.Read(" " + arabic + " ", secret)?.Number);
        // مفتاح شركة أخرى، أو رقم واحد تغيّر: مرفوض.
        Assert.Null(MembershipSignedCode.Read(code, RandomNumberGenerator.GetBytes(32)));
        var tampered = code[..20] + (char)('0' + (code[20] - '0' + 1) % 10) + code[21..];
        Assert.Null(MembershipSignedCode.Read(tampered, secret));
        Assert.Null(MembershipSignedCode.Read(code, null));
        // ليس رقم بطاقة ولا رمزاً عادياً، فلا يختلط بهما ولا بباركود صنف.
        Assert.Null(MembershipWalletCard.Normalize(code));
        Assert.Null(MembershipLiveCode.Normalize(code));
        Assert.Null(MembershipSignedCode.Normalize("7290001234567"));
        Assert.Null(MembershipSignedCode.Create("7290001234567", now, secret));
    }

    // «البطاقة بلا إنترنت» (19 ديسمبر 2026): هاتف الزبون يولّد الرمز بمفتاح بطاقته، وجهاز البيع يتحقق بمفتاح الشركة.
    [Fact]
    public void OfflineCodeMadeOnThePhoneIsVerifiedWithTheCompanyKeyAndBelongsToOneCard()
    {
        var secret = Enumerable.Range(1, 32).Select(item => (byte)item).ToArray();
        const string card = "9944123456789015";
        var now = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        var key = MembershipSignedCode.CardKey(secret, card)!;

        // المثال نفسه في MembershipCardPage.test.tsx: الهاتف (offlineCard.ts) والخادم يولّدان الرمز نفسه.
        Assert.Equal("urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg", Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        var code = MembershipSignedCode.CreateOffline(card, now, key)!;
        Assert.Equal("9947030448800123456789018960231408", code);

        var read = MembershipSignedCode.ReadOffline(code, secret);
        Assert.Equal(card, read?.Number);
        Assert.Equal(now, read?.IssuedAtUtc);
        Assert.Equal(code, MembershipSignedCode.Normalize(code));
        // ليس رمزاً وقّعه الموقع، ولا يُقبل رمز الموقع كأنه من الهاتف.
        Assert.Null(MembershipSignedCode.Read(code, secret));
        Assert.Null(MembershipSignedCode.Read(code, key));
        Assert.Null(MembershipSignedCode.ReadOffline(MembershipSignedCode.Create(card, now, secret), secret));
        // مفتاح بطاقة أخرى لا يولّد رمزاً لهذه البطاقة، ولا يُقبل مع شركة أخرى، ولا إن تغيّر رقم.
        var other = MembershipWalletCard.NewNumber();
        Assert.Null(MembershipSignedCode.ReadOffline(MembershipSignedCode.CreateOffline(card, now, MembershipSignedCode.CardKey(secret, other)), secret));
        Assert.Null(MembershipSignedCode.ReadOffline(code, RandomNumberGenerator.GetBytes(32)));
        var tampered = code[..8] + (char)('0' + (code[8] - '0' + 1) % 10) + code[9..];
        Assert.Null(MembershipSignedCode.ReadOffline(tampered, secret));
        Assert.Null(MembershipSignedCode.CardKey(secret, "7290001234567"));
        Assert.Null(MembershipSignedCode.CardKey(null, card));
    }

    [Fact]
    public void CompanyKeySurvivesARestartAndSigningWaitsForOldProgramsToUpdate()
    {
        var directory = Scratch();
        var business = Guid.NewGuid();
        var now = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        var site = new MembershipCodeSecrets(directory);
        var secret = site.GetOrCreate(business)!;

        Assert.Equal(secret, site.GetOrCreate(business));
        // لم ينشر أي جهاز محدَّث بعد: لا توقيع.
        Assert.Null(site.Signing(business, now));
        site.MarkBranch(business, signed: false, now);
        site.MarkBranch(business, signed: true, now.AddMinutes(1));
        // جهاز بنسخة قديمة نشر قبل دقيقة: يبقى الرمز العادي يوماً.
        Assert.Null(site.Signing(business, now.AddHours(2)));
        Assert.Equal(secret, site.Signing(business, now.AddHours(25)));
        Assert.Equal(secret, new MembershipCodeSecrets(directory).Signing(business, now.AddHours(25)));

        // جهاز الفرع يحفظ ما سلّمه الموقع، ويبقى عنده والإنترنت مقطوع.
        var branchDirectory = Scratch();
        var branch = new MembershipCodeSecrets(branchDirectory);
        Assert.Null(branch.Find(business));
        branch.Remember(business, Convert.ToBase64String(secret));
        branch.Remember(business, "not-a-key");
        Assert.Equal(secret, new MembershipCodeSecrets(branchDirectory).Find(business));

        // الرمز لمسح واحد عند الجهاز.
        Assert.True(branch.Use("99460001", now));
        Assert.False(branch.Use("99460001", now.AddMinutes(4)));
        Assert.True(branch.Use("99460002", now));
    }

    private static byte[] Png(int size, int length = 200)
    {
        var bytes = new byte[length];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(bytes, 0);
        bytes[18] = (byte)(size >> 8); bytes[19] = (byte)size;
        bytes[22] = (byte)(size >> 8); bytes[23] = (byte)size;
        return bytes;
    }

    [Fact]
    public void CompanyIconMustBeTwoSquarePngsAndIsKeptOnTheSite()
    {
        var icon = MembershipCardIcon.From(Png(192), Png(512))!;

        Assert.True(MembershipCardIcon.IsVersion(icon.Version));
        Assert.Null(MembershipCardIcon.From(Png(512), Png(512)));
        Assert.Null(MembershipCardIcon.From(Png(192), Png(256)));
        Assert.Null(MembershipCardIcon.From(Png(192), Encoding.ASCII.GetBytes("<svg onload=alert(1)>" + new string(' ', 60))));
        Assert.Null(MembershipCardIcon.From(Png(192), Png(512, MembershipCardIcon.MaxBytes + 1)));

        var directory = Scratch();
        var business = Guid.NewGuid();
        var store = new MembershipCardIconStore(directory);
        Assert.Null(store.Version(business));
        Assert.Null(store.Read(business, 192));
        store.Save(business, icon);
        var restarted = new MembershipCardIconStore(directory);
        Assert.Equal(icon.Version, restarted.Version(business));
        Assert.Equal(icon.Png192, restarted.Read(business, 192));
        Assert.Equal(icon.Png512, restarted.Read(business, 512));
        Assert.Null(restarted.Read(business, 64));
        restarted.Save(business, null);
        Assert.Null(new MembershipCardIconStore(directory).Version(business));
    }

    [Fact]
    public void OldMemberVerifiedByABranchIsOfferedACardOnceAndItsLinkWaitsForTheBranch()
    {
        var upgrades = new MembershipUpgrades();
        var business = Guid.NewGuid();
        var now = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        upgrades.Remember(new MembershipMemberFace(business, "Google", "sub-1", "يحيى خضر", null, "ذهبي", false), now);

        Assert.Equal("يحيى خضر", upgrades.Find("Google", "sub-1", now.AddMinutes(5))?.Name);
        Assert.Null(upgrades.Find("Google", "sub-2", now));
        Assert.Null(upgrades.Find("Apple", "sub-1", now));
        Assert.Null(upgrades.Find("Google", "sub-1", now.AddMinutes(31)));
        upgrades.MarkCard("Google", "sub-1");
        Assert.True(upgrades.Find("Google", "sub-1", now)?.HasCard);

        var card = MembershipWalletCard.NewNumber();
        upgrades.Queue(business, new MembershipCardUpgrade(card, "يحيى خضر", null, "Google", "sub-1"), now);
        Assert.Empty(upgrades.Take(Guid.NewGuid()));
        Assert.Equal(card, Assert.Single(upgrades.Take(business)).Number);
        // يُسلَّم مرة واحدة.
        Assert.Empty(upgrades.Take(business));
    }

    [Fact]
    public void UpgradeCardRemembersTheOldAccountItBelongsTo()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var directory = Scratch();
        var store = new MembershipPasskeyStore(directory);
        var face = MembershipWalletCardFace.From(MembershipWalletCard.NewNumber(), "يحيى خضر", null, "عالم المدخن", null, "ذهبي");
        var registered = new MembershipPasskey.Registered("cred-upgrade", key.ExportSubjectPublicKeyInfo(), 0);

        store.Save(registered, face, DateTime.UtcNow, Guid.NewGuid(), "ذهبي", "Google", "sub-1");

        var restarted = new MembershipPasskeyStore(directory);
        Assert.True(restarted.HasUpgrade("Google", "sub-1"));
        Assert.False(restarted.HasUpgrade("Google", "sub-2"));
        var info = restarted.CardInfo(face.Number);
        Assert.Equal("Google", info?.ViaProvider);
        Assert.Equal("sub-1", info?.ViaSubject);
        Assert.Null(restarted.CardInfo(MembershipWalletCard.NewNumber()));
    }

    [Fact]
    public void IconColumnsMigrationIsRegisteredOnBothDatabases()
    {
        Assert.Equal("084_MembershipCardIcons", XtraPOS.Api.Data.Migrations.MigrationRunner.MembershipCardIconsMigrationId);
        Assert.Equal("083_CentralMembershipCardIcons", XtraPOS.Api.Data.Central.CentralMigrationRunner.MembershipCardIconsMigrationId);
        using var stream = typeof(MembershipWalletCard).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.MembershipCardIcons.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("IconVersion", sql, StringComparison.Ordinal);
        Assert.Contains("COL_LENGTH", sql, StringComparison.Ordinal);
    }
}
