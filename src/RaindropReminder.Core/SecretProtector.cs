using Microsoft.AspNetCore.DataProtection;

namespace RaindropReminder.Core;

/// <summary>Encrypts secrets at rest. Each kind has its own purpose, so one cannot be substituted for another.</summary>
public class SecretProtector(IDataProtectionProvider provider)
{
    public IDataProtector Tokens { get; } = provider.CreateProtector("RaindropTokens.v1");
    public IDataProtector PushSubscriptions { get; } = provider.CreateProtector("PushSubscriptions.v1");
}
