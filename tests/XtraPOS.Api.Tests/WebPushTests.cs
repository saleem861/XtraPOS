using System.Security.Cryptography;
using System.Text;
using XtraPOS.Api.Attendance;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class WebPushTests
{
    [Fact]
    public void Encrypts_exactly_as_the_rfc_8291_example()
    {
        var own = WebPush.Decode("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8")!;
        using var sender = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256, D = WebPush.Decode("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"), Q = new ECPoint { X = own[1..33], Y = own[33..] },
        });
        var target = new WebPush.Target("https://fcm.googleapis.com/x",
            WebPush.Decode("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4")!, WebPush.Decode("BTBZMqHH6r4Tts7J_aSIgg")!);
        Assert.Equal(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN",
            WebPush.Encode(WebPush.Encrypt(Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon"), target, sender, WebPush.Decode("DGv6ra1nlYgDCS1FRnbzlw")!)));
    }

    [Fact]
    public void Signs_for_the_push_service_origin()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = WebPush.Authorization("https://web.push.apple.com/abc", key, DateTimeOffset.UtcNow);
        var token = header.Split(',')[0]["t=".Length..].Split('.');
        Assert.Contains("\"aud\":\"https://web.push.apple.com\"", Encoding.UTF8.GetString(WebPush.Decode(token[1])!));
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes($"{token[0]}.{token[1]}"), WebPush.Decode(token[2])!, HashAlgorithmName.SHA256));
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", true)]
    [InlineData("https://web.push.apple.com/abc", true)]
    [InlineData("https://db5p.notify.windows.com/w/?token=x", true)]
    [InlineData("http://fcm.googleapis.com/x", false)]
    [InlineData("https://fcm.googleapis.com:8443/x", false)]
    [InlineData("https://fcm.googleapis.com.evil.com/x", false)]
    [InlineData("https://127.0.0.1/x", false)]
    [InlineData(null, false)]
    public void Only_known_push_services(string? endpoint, bool allowed) => Assert.Equal(allowed, WebPush.IsPushService(endpoint));
}
