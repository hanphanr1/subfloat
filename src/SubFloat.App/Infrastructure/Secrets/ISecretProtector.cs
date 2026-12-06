namespace SubFloat.App.Infrastructure.Secrets;

/// <summary>
/// Seals and opens the secret file payload. Windows uses DPAPI (<see cref="DpapiSecretProtector"/>); tests use a
/// deterministic stand-in so the file format and lifecycle are covered on every platform.
/// </summary>
/// <remarks>Implementations must not log or echo their input in exception messages.</remarks>
public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);

    /// <exception cref="System.Security.Cryptography.CryptographicException">The data cannot be opened by this user.</exception>
    byte[] Unprotect(byte[] protectedData);
}
