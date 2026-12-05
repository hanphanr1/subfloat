using System.Diagnostics.CodeAnalysis;

namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// Pack plan for a language pair: a direct Opus-MT pack, or a pivot through English when both legs exist
/// (<c>ja/ko/zh -&gt; en -&gt; vi</c>). Pack ids match the model catalog entries.
/// </summary>
public sealed class OpusMtRoute
{
    private static readonly (string Source, string Target)[] DirectPairs =
    [
        ("en", "vi"),
        ("vi", "en"),
        ("ja", "en"),
        ("ko", "en"),
        ("zh", "en"),
    ];

    private OpusMtRoute(string sourceLanguage, string targetLanguage, string[] packIds)
    {
        SourceLanguage = sourceLanguage;
        TargetLanguage = targetLanguage;
        PackIds = packIds;
    }

    public static IReadOnlyList<string> SupportedPackIds { get; } = Array.ConvertAll(DirectPairs, p => PackId(p.Source, p.Target));

    public string SourceLanguage { get; }

    public string TargetLanguage { get; }

    /// <summary>Packs in execution order.</summary>
    public IReadOnlyList<string> PackIds { get; }

    public bool IsPivot => PackIds.Count > 1;

    public static bool TryCreate(string? sourceLanguage, string? targetLanguage, [NotNullWhen(true)] out OpusMtRoute? route)
    {
        route = null;
        string source = NormalizeLanguage(sourceLanguage);
        string target = NormalizeLanguage(targetLanguage);
        if (source.Length == 0 || target.Length == 0 || source == target)
        {
            return false;
        }

        if (IsDirect(source, target))
        {
            route = new OpusMtRoute(source, target, [PackId(source, target)]);
            return true;
        }

        if (source != "en" && target != "en" && IsDirect(source, "en") && IsDirect("en", target))
        {
            route = new OpusMtRoute(source, target, [PackId(source, "en"), PackId("en", target)]);
            return true;
        }

        return false;
    }

    /// <summary>Lower-cased primary subtag (<c>zh-Hans</c> -&gt; <c>zh</c>); empty when the code is not a 2–3 letter language.</summary>
    internal static string NormalizeLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = code.AsSpan().Trim();
        int separator = span.IndexOfAny('-', '_');
        if (separator >= 0)
        {
            span = span[..separator];
        }

        if (span.Length is < 2 or > 3)
        {
            return string.Empty;
        }

        foreach (char c in span)
        {
            if (!char.IsAsciiLetter(c))
            {
                return string.Empty;
            }
        }

        return span.ToString().ToLowerInvariant();
    }

    private static string PackId(string source, string target) => $"opus-mt-{source}-{target}";

    private static bool IsDirect(string source, string target) =>
        Array.IndexOf(DirectPairs, (source, target)) >= 0;
}
