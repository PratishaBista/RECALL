using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using RaindropReminder.Core;
using RaindropReminder.Core.Domain;
using RaindropReminder.Core.Push;

namespace RaindropReminder.Tests;

public class WebPushTests
{
    [Fact]
    public void Encryption_matches_the_example_in_RFC_8291()
    {
        var parameters = P256.DecodePublicKey(Decode("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8"));
        parameters.D = Decode("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
        using var serverKey = ECDiffieHellman.Create(parameters);

        var message = WebPushEncryption.Encrypt(
            "When I grow up, I want to be a watermelon"u8,
            Decode("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"),
            Decode("BTBZMqHH6r4Tts7J_aSIgg"), serverKey, Decode("DGv6ra1nlYgDCS1FRnbzlw"));

        Assert.Equal(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_"
            + "yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN",
            Base64Url.EncodeToString(message));
    }

    [Fact]
    public void Vapid_token_is_signed_and_bound_to_the_push_service()
    {
        var (publicKey, privateKey) = VapidSigner.GenerateKeys();
        using var signer = Signer(publicKey, privateKey);

        var header = signer.CreateAuthorizationHeader(new Uri("https://fcm.googleapis.com/fcm/send/abc"));

        Assert.EndsWith($", k={publicKey}", header);
        var token = header["vapid t=".Length..header.IndexOf(',')].Split('.');
        Assert.Contains("\"aud\":\"https://fcm.googleapis.com\"", Encoding.UTF8.GetString(Decode(token[1])));
        using var key = ECDsa.Create(P256.DecodePublicKey(Decode(publicKey)));
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes($"{token[0]}.{token[1]}"), Decode(token[2]), HashAlgorithmName.SHA256));
    }

    [Fact]
    public void Mismatched_vapid_keys_are_refused_at_startup() =>
        Assert.ThrowsAny<Exception>(() => Signer(VapidSigner.GenerateKeys().PublicKey, VapidSigner.GenerateKeys().PrivateKey));

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/x", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/x", true)]
    [InlineData("https://web.push.apple.com/x", true)]
    [InlineData("http://fcm.googleapis.com/x", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://localhost/x", false)]
    [InlineData("https://fcm.googleapis.com.evil.test/x", false)]
    [InlineData("https://evilpush.apple.com/x", false)]
    [InlineData("https://fcm.googleapis.com:8443/x", false)]
    [InlineData("https://user@fcm.googleapis.com/x", false)]
    public void Only_known_push_services_are_accepted(string endpoint, bool valid) =>
        Assert.Equal(valid, new PushTarget(endpoint, VapidSigner.GenerateKeys().PublicKey, "BTBZMqHH6r4Tts7J_aSIgg").IsValid());

    [Fact]
    public void Malformed_keys_are_rejected()
    {
        var offCurve = Base64Url.EncodeToString([0x04, .. Enumerable.Repeat((byte)1, 64)]);
        Assert.False(new PushTarget("https://fcm.googleapis.com/x", offCurve, "BTBZMqHH6r4Tts7J_aSIgg").IsValid());
        Assert.False(new PushTarget("https://fcm.googleapis.com/x", VapidSigner.GenerateKeys().PublicKey, "!!").IsValid());
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, PushOutcome.Accepted)]
    [InlineData(HttpStatusCode.Gone, PushOutcome.Gone)]
    [InlineData(HttpStatusCode.NotFound, PushOutcome.Gone)]
    [InlineData(HttpStatusCode.TooManyRequests, PushOutcome.Retry)]
    [InlineData(HttpStatusCode.ServiceUnavailable, PushOutcome.Retry)]
    [InlineData(HttpStatusCode.Forbidden, PushOutcome.Rejected)]
    public async Task Push_service_responses_are_classified(HttpStatusCode status, PushOutcome expected)
    {
        var (publicKey, privateKey) = VapidSigner.GenerateKeys();
        using var signer = Signer(publicKey, privateKey);
        HttpRequestMessage? sent = null;
        using var http = new HttpClient(new StubHandler(request =>
        {
            sent = request;
            return new HttpResponseMessage(status);
        }));

        var result = await new PushSender(http, signer, TimeProvider.System).SendAsync(
            new("https://fcm.googleapis.com/x", VapidSigner.GenerateKeys().PublicKey, "BTBZMqHH6r4Tts7J_aSIgg"),
            "{}"u8.ToArray(), TimeSpan.FromHours(1), "topic", default);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal("3600", sent!.Headers.GetValues("TTL").Single());
        Assert.Equal("topic", sent.Headers.GetValues("Topic").Single());
    }

    [Fact]
    public void Payload_always_fits_into_one_message()
    {
        var bookmark = new Bookmark { Title = string.Concat(Enumerable.Repeat("\U0001F4A7", 500)), Link = "https://x.test/" + new string('a', 5000), Domain = new string('ü', 300) };
        var payload = PushPayload.For(new Reminder { Bookmark = bookmark });

        Assert.True(payload.ToBytes().Length <= WebPushEncryption.MaxPlaintextLength);
        Assert.Null(payload.Url);
    }

    private static byte[] Decode(string value) => Base64Url.DecodeFromChars(value);

    private static VapidSigner Signer(string publicKey, string privateKey) => new(
        Options.Create(new VapidOptions { Subject = "mailto:test@example.com", PublicKey = publicKey, PrivateKey = privateKey }), TimeProvider.System);

    private class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }
}
