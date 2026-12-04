using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace SubFloat.Core.Settings;

/// <summary>Process-lifetime secret store for tests, demo mode and platforms without an encrypted store.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<string, Secret> _secrets = new(StringComparer.Ordinal);

    public bool TryGet(string name, [NotNullWhen(true)] out Secret? secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _secrets.TryGetValue(name, out secret);
    }

    public void Set(string name, Secret secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(secret);
        _secrets[name] = secret;
    }

    public bool Remove(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _secrets.TryRemove(name, out _);
    }

    public bool Contains(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _secrets.ContainsKey(name);
    }
}
