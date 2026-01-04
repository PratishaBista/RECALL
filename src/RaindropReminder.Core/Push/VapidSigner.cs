using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RaindropReminder.Core.Push;

/// <summary>Identifies this server to push services with a signed token (VAPID, RFC 8292).</summary>
public sealed class VapidSigner : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12); // RFC 8292 allows at most 24

    private readonly VapidOptions options;
    private readonly TimeProvider clock;
    private readonly ECDsa key;
    private readonly ConcurrentDictionary<string, (string Header, DateTimeOffset RenewAt)> cache = new();

    public VapidSigner(IOptions<VapidOptions> options, TimeProvider clock)
    {
        this.options = options.Value;
        this.clock = clock;
        var parameters = P256.DecodePublicKey(Base64Url.DecodeFromChars(this.options.PublicKey));
        parameters.D = Base64Url.DecodeFromChars(this.options.PrivateKey);
        key = ECDsa.Create(parameters);

        // Importing does not prove that the two halves belong together. Find out now, not at the first reminder.
        using var publicOnly = ECDsa.Create(P256.DecodePublicKey(Base64Url.DecodeFromChars(this.options.PublicKey)));
        if (!publicOnly.VerifyData("probe"u8, key.SignData("probe"u8, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256))
            throw new InvalidOperationException("Vapid:PublicKey and Vapid:PrivateKey do not form a pair.");
    }

    public string PublicKey => options.PublicKey;

    public string CreateAuthorizationHeader(Uri endpoint)
    {
        var audience = endpoint.GetLeftPart(UriPartial.Authority);
        var now = clock.GetUtcNow();
        if (cache.TryGetValue(audience, out var cached) && cached.RenewAt > now) return cached.Header;

        var header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);
        var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = audience,
            exp = (now + Lifetime).ToUnixTimeSeconds(),
            sub = options.Subject,
        }));
        byte[] signature;
        lock (key) signature = key.SignData(System.Text.Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256);

        var value = $"vapid t={header}.{claims}.{Base64Url.EncodeToString(signature)}, k={options.PublicKey}";
        cache[audience] = (value, now + Lifetime / 2);
        return value;
    }

    public static (string PublicKey, string PrivateKey) GenerateKeys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(true);
        return (Base64Url.EncodeToString(P256.EncodePublicKey(parameters.Q)), Base64Url.EncodeToString(parameters.D));
    }

    public void Dispose() => key.Dispose();
}
