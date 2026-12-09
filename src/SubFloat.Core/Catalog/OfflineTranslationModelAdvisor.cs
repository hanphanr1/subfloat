using SubFloat.Core.Settings;

namespace SubFloat.Core.Catalog;

/// <summary>Selects the English-to-Vietnamese leg of the offline translation route.</summary>
public static class OfflineTranslationModelAdvisor
{
    public const string LightPack = "opus-mt-en-vi";
    public const string StandardPack = "opus-mt-tc-big-en-vi";

    /// <summary>
    /// Standard on 8 GiB or more (with the same firmware reporting slack as <see cref="AsrModelAdvisor.IsUnder8GiB"/>)
    /// or when the user chose it; Light otherwise, and whenever Standard is not available.
    /// </summary>
    public static string SelectEnglishToVietnamese(
        OfflineTranslationTier preference, long totalMemoryBytes, bool standardAvailable = true) =>
        standardAvailable && (preference == OfflineTranslationTier.Standard
            || (preference == OfflineTranslationTier.Auto && !AsrModelAdvisor.IsUnder8GiB(totalMemoryBytes)))
            ? StandardPack
            : LightPack;
}
