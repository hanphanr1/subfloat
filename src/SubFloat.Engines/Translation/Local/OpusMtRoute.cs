using System.Diagnostics.CodeAnalysis;
using SubFloat.Core.Catalog;

namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// A pack that can serve one route leg. <see cref="TargetLanguageToken"/> selects the output language of a
/// multilingual pack (prepended to every source line by the native shim); <see langword="null"/> for bilingual packs.
/// </summary>
public sealed record OpusMtPackSpec(string PackId, string? TargetLanguageToken)
{
    public bool NeedsLanguageToken => TargetLanguageToken is not null;
}

/// <summary>
/// Pack plan for a language pair: a direct Opus-MT pack, or a pivot through English when both legs exist
/// (<c>ja/ko/zh -&gt; en -&gt; vi</c>). Pack ids match the model catalog entries. <see cref="PackIds"/> are the light
/// packs a route needs; a leg may run on a larger enhanced pack instead when one is installed
/// (<see cref="GetLegCandidates"/>).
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

    // Enhanced packs, best first, keyed by the light pack they can replace. Never required: the light pack is the fallback.
    private static readonly Dictionary<string, OpusMtPackSpec[]> LegCandidates = BuildLegCandidates(
        (OfflineTranslationModelAdvisor.LightPack, new OpusMtPackSpec(OfflineTranslationModelAdvisor.StandardPack, ">>vie<<")));

    private OpusMtRoute(string sourceLanguage, string targetLanguage, string[] packIds)
    {
        SourceLanguage = sourceLanguage;
        TargetLanguage = targetLanguage;
        PackIds = packIds;
    }

    public static IReadOnlyList<string> SupportedPackIds { get; } = Array.ConvertAll(DirectPairs, p => PackId(p.Source, p.Target));

    /// <summary>Optional larger packs that replace a light pack when installed (catalog ids).</summary>
    public static IReadOnlyList<string> EnhancedPackIds { get; } =
        LegCandidates.Values.SelectMany(c => c.Take(c.Length - 1)).Select(c => c.PackId).ToArray();

    public string SourceLanguage { get; }

    public string TargetLanguage { get; }

    /// <summary>Packs in execution order.</summary>
    public IReadOnlyList<string> PackIds { get; }

    public bool IsPivot => PackIds.Count > 1;

    /// <summary>
    /// Packs that can serve leg <paramref name="leg"/>, best first. The last one is always the light pack
    /// <see cref="PackIds"/>[<paramref name="leg"/>]. Returns a shared cached list (no allocation).
    /// </summary>
    public IReadOnlyList<OpusMtPackSpec> GetLegCandidates(int leg)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(leg);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(leg, PackIds.Count);
        return LegCandidates[PackIds[leg]];
    }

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

    private static Dictionary<string, OpusMtPackSpec[]> BuildLegCandidates(params (string LightPackId, OpusMtPackSpec Enhanced)[] enhanced)
    {
        var candidates = new Dictionary<string, OpusMtPackSpec[]>(StringComparer.Ordinal);
        foreach ((string source, string target) in DirectPairs)
        {
            string light = PackId(source, target);
            OpusMtPackSpec[] better = enhanced.Where(e => e.LightPackId == light).Select(e => e.Enhanced).ToArray();
            candidates[light] = [.. better, new OpusMtPackSpec(light, null)];
        }

        return candidates;
    }

    private static bool IsDirect(string source, string target) =>
        Array.IndexOf(DirectPairs, (source, target)) >= 0;
}
