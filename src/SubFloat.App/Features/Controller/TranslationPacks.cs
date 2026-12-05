using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Engines.Translation.Local;

namespace SubFloat.App.Features.Controller;

/// <summary>
/// Maps the on-device translation setting to the catalog packs a language pair needs. The setting holds the family id
/// <see cref="FamilyId"/>; the catalog holds one pack per direction (<c>opus-mt-en-vi</c>, …), and <c>ja/ko/zh → vi</c>
/// needs both <c>&lt;src&gt;-en</c> and <c>en-vi</c> (pivot through English).
/// </summary>
public static class TranslationPacks
{
    /// <summary>The settings value that stands for "Opus-MT packs, chosen by language pair".</summary>
    public const string FamilyId = "opus-mt-ct2-int8";

    /// <summary>The hub language every pivot route passes through.</summary>
    public const string PivotLanguage = "en";

    /// <summary>
    /// Packs that must be on disk before translation can start, in route order. With auto-detect the spoken language
    /// is unknown, so the English route into the target is required (the pivot routes share its last leg); packs for
    /// other detected languages load on demand and a missing one shows the translation badge. Empty when no pack is
    /// needed (same language, or a pair no pack covers).
    /// </summary>
    public static IReadOnlyList<string> Required(string? translationModelId, string? sourceLanguage, string targetLanguage, ModelCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        string? id = translationModelId?.Trim();
        if (!string.IsNullOrEmpty(id) && !IsFamily(id) &&
            catalog.FindById(id) is { Role: ModelRole.Translation } explicitEntry &&
            !explicitEntry.Id.StartsWith("opus-mt-", StringComparison.Ordinal))
        {
            return [explicitEntry.Id];
        }

        string? source = IsAuto(sourceLanguage) ? PivotLanguage : sourceLanguage!.Trim();
        return OpusMtRoute.TryCreate(source, targetLanguage, out OpusMtRoute? route) ? route.PackIds : [];
    }

    private static bool IsFamily(string id) =>
        string.Equals(id, FamilyId, StringComparison.OrdinalIgnoreCase) || id.StartsWith("opus-mt-", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuto(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase);
}
