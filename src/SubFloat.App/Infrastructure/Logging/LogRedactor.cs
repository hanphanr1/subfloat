using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace SubFloat.App.Infrastructure.Logging;

/// <summary>
/// Masks credentials in text bound for logs and crash reports: provider-style keys, bearer/basic credentials,
/// <c>name=value</c> / JSON credential pairs, and any secret value registered at run time (for example the API key
/// once the secret store has loaded it), whatever its shape.
/// </summary>
/// <remarks>Thread-safe. Registered values are held in a small bounded list.</remarks>
public sealed partial class LogRedactor
{
    public const string Mask = "[redacted]";

    /// <summary>At most this many registered values are kept (newest win).</summary>
    public const int MaxRegisteredSecrets = 16;

    /// <summary>Shorter registered values are ignored so ordinary words are never masked.</summary>
    public const int MinRegisteredSecretLength = 8;

    private static readonly string[] SecretNameSuffixes = ["apikey", "secret", "password", "passwd", "token", "authorization", "credential", "credentials"];

    private Registered _registered = Registered.Empty;

    public int RegisteredCount => _registered.OldestFirst.Length;

    /// <summary>Masks <paramref name="value"/> wherever it appears from now on.</summary>
    public void RegisterSecret(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < MinRegisteredSecretLength)
        {
            return;
        }

        Registered current, next;
        do
        {
            current = _registered;
            if (current.OldestFirst.Contains(value, StringComparer.Ordinal))
            {
                return;
            }

            ImmutableArray<string> kept = current.OldestFirst.Length >= MaxRegisteredSecrets
                ? current.OldestFirst.RemoveAt(0).Add(value)
                : current.OldestFirst.Add(value);
            next = new Registered(kept, kept.Sort(static (a, b) => b.Length.CompareTo(a.Length)));
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _registered, next, current), current));
    }

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Longest first: a registered value inside a longer one must not leave the longer one's tail behind.
        foreach (string secret in _registered.LongestFirst)
        {
            text = text.Replace(secret, Mask, StringComparison.Ordinal);
        }

        text = KnownTokenShapes().Replace(text, Mask);
        text = SchemeCredential().Replace(text, m => m.Groups["scheme"].Value + " " + Mask);
        text = NamedCredential().Replace(text, m => m.Groups["name"].Value + m.Groups["sep"].Value + Mask);
        return text;
    }

    /// <summary>
    /// Whether a structured log field with this name holds a credential (<c>ApiKey</c>, <c>Token</c>,
    /// <c>AccessToken</c>, <c>Password</c>, <c>Secret</c>, <c>Authorization</c>, <c>Key</c>). Such values are always masked.
    /// </summary>
    public static bool IsSecretFieldName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        string normalized = name.TrimStart('@', '$').Replace("_", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (normalized is "key" or "pwd" or "bearer")
        {
            return true;
        }

        foreach (string suffix in SecretNameSuffixes)
        {
            if (normalized.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Registered values in eviction order and in redaction order, swapped as one snapshot.</summary>
    private sealed record Registered(ImmutableArray<string> OldestFirst, ImmutableArray<string> LongestFirst)
    {
        public static readonly Registered Empty = new([], []);
    }

    [GeneratedRegex(
        @"\b(?:(?:sk|rk|pk)-[A-Za-z0-9_\-]{16,}|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{22,}|(?:AKIA|ASIA)[A-Z0-9]{16}|xox[baprs]-[A-Za-z0-9\-]{16,}|eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,})",
        RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenShapes();

    [GeneratedRegex(@"\b(?<scheme>Bearer|Basic)\s+[A-Za-z0-9._~+/=\-]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SchemeCredential();

    [GeneratedRegex(
        @"\b(?<name>(?:x-)?api[_\-]?key|(?:access|refresh|id|auth)[_\-]?token|client[_\-]?secret|secret|password|passwd|pwd|token|key|authorization)(?<sep>[""']?\s*[:=]\s*[""']?)(?<value>[^\s""'&,;}\]]+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NamedCredential();
}
