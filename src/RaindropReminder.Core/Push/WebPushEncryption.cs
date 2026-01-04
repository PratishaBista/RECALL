using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RaindropReminder.Core.Push;

/// <summary>
/// Message encryption for Web Push (RFC 8291) using the aes128gcm content coding (RFC 8188). Built on the .NET
/// primitives because the available NuGet packages depend on an unmaintained BouncyCastle build. Verified against the
/// example in RFC 8291, appendix A.
/// </summary>
public static class WebPushEncryption
{
    private const int RecordSize = 4096;
    private const int SaltLength = 16;
    private const int TagLength = 16;
    private const int HeaderLength = SaltLength + 4 + 1 + P256.PublicKeyLength;

    /// <summary>Push services must accept 4096 bytes, of which the header, padding delimiter and tag take their share.</summary>
    public const int MaxPlaintextLength = RecordSize - HeaderLength - 1 - TagLength;

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[] clientPublicKey, byte[] authSecret)
    {
        using var serverKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(plaintext, clientPublicKey, authSecret, serverKey, RandomNumberGenerator.GetBytes(SaltLength));
    }

    internal static byte[] Encrypt(
        ReadOnlySpan<byte> plaintext, byte[] clientPublicKey, byte[] authSecret, ECDiffieHellman serverKey, byte[] salt)
    {
        if (plaintext.Length > MaxPlaintextLength) throw new ArgumentException("Push payload is too large.", nameof(plaintext));

        var serverPublicKey = P256.EncodePublicKey(serverKey.ExportParameters(false).Q);
        using var clientKey = ECDiffieHellman.Create(P256.DecodePublicKey(clientPublicKey));
        var sharedSecret = serverKey.DeriveRawSecretAgreement(clientKey.PublicKey);

        byte[] keyInfo = [.. "WebPush: info\0"u8, .. clientPublicKey, .. serverPublicKey];
        var inputKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, authSecret, keyInfo);
        var contentKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, inputKey, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, inputKey, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        var message = new byte[HeaderLength + plaintext.Length + 1 + TagLength];
        salt.CopyTo(message, 0);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(SaltLength), RecordSize);
        message[SaltLength + 4] = P256.PublicKeyLength;
        serverPublicKey.CopyTo(message, SaltLength + 5);

        byte[] record = [.. plaintext, 0x02]; // 0x02 marks the last record
        using var aes = new AesGcm(contentKey, TagLength);
        aes.Encrypt(nonce, record, message.AsSpan(HeaderLength, record.Length), message.AsSpan(HeaderLength + record.Length));
        return message;
    }
}

/// <summary>Conversions between .NET key parameters and the raw formats Web Push uses.</summary>
public static class P256
{
    public const int PublicKeyLength = 65;

    public static byte[] EncodePublicKey(ECPoint q) => [0x04, .. q.X!, .. q.Y!];

    /// <exception cref="CryptographicException">The bytes do not have the form of an uncompressed point.</exception>
    public static ECParameters DecodePublicKey(byte[] key)
    {
        if (key.Length != PublicKeyLength || key[0] != 0x04) throw new CryptographicException("Not an uncompressed P-256 point.");
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = key[1..33], Y = key[33..65] },
        };
    }
}
