using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace SubFloat.App.Infrastructure.Secrets;

/// <summary>
/// Windows DPAPI with <see cref="DataProtectionScope.CurrentUser"/> and an app-specific entropy, so only the same Windows
/// user can open the file and other DPAPI consumers cannot open it by accident (SPEC §4.4, §7).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Not a secret: it scopes the blob to this app. Changing it makes existing secret files unreadable.
    private static readonly byte[] Entropy = "SubFloat.SecretStore.v1"u8.ToArray();

    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
    }

    public byte[] Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);
        return ProtectedData.Unprotect(protectedData, Entropy, DataProtectionScope.CurrentUser);
    }
}
