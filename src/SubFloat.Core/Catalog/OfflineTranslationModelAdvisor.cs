using SubFloat.Core.Settings;

namespace SubFloat.Core.Catalog;

/// <summary>Selects the English-to-Vietnamese leg of the offline translation route.</summary>
public static class OfflineTranslationModelAdvisor
{
    public const string LightPack = "opus-mt-en-vi";
    public const string StandardPack = "opus-mt-tc-big-en-vi";
    public const long StandardMemoryBytes = 8L * 1024 * 1024 * 1024;

    public static string SelectEnglishToVietnamese(
        OfflineTranslationTier preference, long totalMemoryBytes, bool standardAvailable = true) =>
        standardAvailable && (preference == OfflineTranslationTier.Standard
            || (preference == OfflineTranslationTier.Auto && totalMemoryBytes >= StandardMemoryBytes))
            ? StandardPack
            : LightPack;
}
