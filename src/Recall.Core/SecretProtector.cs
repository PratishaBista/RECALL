using Microsoft.AspNetCore.DataProtection;

namespace Recall.Core;

/// <summary>Encrypts secrets at rest. Each kind has its own purpose, so one cannot be substituted for another.</summary>
public class SecretProtector(IDataProtectionProvider provider)
{
    // The purposes are part of the encryption keys. Renaming one makes everything stored with it unreadable.
    public IDataProtector Tokens { get; } = provider.CreateProtector("RaindropTokens.v1");
    public IDataProtector PushSubscriptions { get; } = provider.CreateProtector("PushSubscriptions.v1");
}
