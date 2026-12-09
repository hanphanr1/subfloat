using System.IO;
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
    public static IReadOnlyList<string> Required(
        string? translationModelId, string? sourceLanguage, string targetLanguage, ModelCatalog catalog,
        string englishToVietnamesePack = OfflineTranslationModelAdvisor.LightPack)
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
        if (!OpusMtRoute.TryCreate(source, targetLanguage, out OpusMtRoute? route))
        {
            return [];
        }

        // A catalog that does not publish the Standard pack keeps the Light leg, so translation is never dropped.
        if (englishToVietnamesePack != OfflineTranslationModelAdvisor.StandardPack
            || route.PackIds[^1] != OfflineTranslationModelAdvisor.LightPack
            || catalog.FindById(englishToVietnamesePack) is not { IsPublished: true })
        {
            return route.PackIds;
        }

        return route.IsPivot ? [route.PackIds[0], englishToVietnamesePack] : [englishToVietnamesePack];
    }

    /// <summary>
    /// Returns <see langword="true"/> when at least one local Opus-MT pack is present under
    /// <paramref name="rootDirectory"/>, so a remote translator can attach a lazy offline fallback.
    /// </summary>
    public static bool HasAnyInstalledPack(string? rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return false;
        }

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(rootDirectory, "opus-mt-*"))
            {
                if (File.Exists(Path.Combine(dir, "model.bin")))
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private static bool IsFamily(string id) =>
        string.Equals(id, FamilyId, StringComparison.OrdinalIgnoreCase) || id.StartsWith("opus-mt-", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuto(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase);
}
