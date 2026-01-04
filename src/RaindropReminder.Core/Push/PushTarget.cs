using System.Buffers.Text;
using System.Security.Cryptography;

namespace RaindropReminder.Core.Push;

/// <summary>What the browser's <c>PushSubscription</c> contains. Keys are base64url, as the browser encodes them.</summary>
public record PushTarget(string Endpoint, string P256dh, string Auth)
{
    /// <summary>
    /// The push services behind Chrome, Edge, Firefox and Safari. Endpoints come from the client and the server sends
    /// requests to them, so anything else is refused: otherwise a user could aim the server at internal addresses.
    /// </summary>
    private static readonly string[] AllowedHosts =
    [
        "fcm.googleapis.com",
        "push.services.mozilla.com",
        "notify.windows.com",
        "push.apple.com",
    ];

    public bool IsValid()
    {
        if (Endpoint is not { Length: <= 2048 } || P256dh is not { Length: <= 100 } || Auth is not { Length: <= 50 }) return false;
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return false;
        if (!AllowedHosts.Any(h => uri.Host == h || uri.Host.EndsWith("." + h, StringComparison.Ordinal))) return false;

        try
        {
            // Importing the key is what checks that the point lies on the curve.
            using var key = ECDiffieHellman.Create(P256.DecodePublicKey(Base64Url.DecodeFromChars(P256dh)));
            return Base64Url.DecodeFromChars(Auth).Length == 16;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or PlatformNotSupportedException) // the last on Windows
        {
            return false;
        }
    }

    public static byte[] Hash(string endpoint) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(endpoint));
}
