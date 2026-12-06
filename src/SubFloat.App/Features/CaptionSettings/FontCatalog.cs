namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>One selectable caption font with Vietnamese diacritic coverage metadata.</summary>
public sealed record CaptionFontEntry(
    string FamilyName,
    bool IsBundledDefault,
    bool HasVerifiedVietnameseCoverage)
{
    public override string ToString() => FamilyName;
}

/// <summary>Supplies caption font choices (bundled Be Vietnam Pro first, then installed system fonts).</summary>
public interface IFontCatalogProvider
{
    IReadOnlyList<CaptionFontEntry> GetAvailableFonts();

    /// <summary>Checks whether <paramref name="familyName"/> covers all 134 precomposed Vietnamese letters (fail-closed).</summary>
    bool HasVerifiedVietnameseCoverage(string familyName);
}
