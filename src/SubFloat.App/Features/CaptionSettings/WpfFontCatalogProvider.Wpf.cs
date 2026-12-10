using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using SubFloat.App.Design;

namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>
/// Lists the default caption font (backed by bundled <c>Be Vietnam Pro</c> first, with <c>Segoe UI Variable</c> /
/// <c>Segoe UI</c> and CJK fallbacks) and explicit <c>Be Vietnam Pro</c> first, followed by installed Windows font
/// families sorted alphabetically. Caches enumeration and verifies Vietnamese coverage on demand via
/// <see cref="GlyphTypeface.CharacterToGlyphMap"/> (fail-closed).
/// </summary>
public sealed class WpfFontCatalogProvider : IFontCatalogProvider
{
    private static readonly Lazy<bool> BundledFontVerified = new(() => VerifyBundledFontCoverage("Assets/Fonts/BeVietnamPro-SemiBold.ttf"));
    private static readonly Lazy<bool> BundledInterVerified = new(() => VerifyBundledFontCoverage("Assets/Fonts/Inter-SemiBold.ttf"));
    private static readonly Lazy<bool> BundledNunitoSansVerified = new(() => VerifyBundledFontCoverage("Assets/Fonts/NunitoSans-SemiBold.ttf"));
    private static readonly Lazy<bool> DefaultFontVerified = new(VerifyDefaultFontCoverage);
    // Process-lifetime cache: fonts newly installed while SubFloat is running appear after restart.
    private static readonly Lazy<IReadOnlyList<CaptionFontEntry>> CachedFonts = new(BuildFontList);
    private static readonly ConcurrentDictionary<string, bool> CoverageCache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<CaptionFontEntry> GetAvailableFonts() => CachedFonts.Value;

    public bool HasVerifiedVietnameseCoverage(string familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return false;
        }

        string trimmed = familyName.Trim();
        if (string.Equals(trimmed, CaptionRenderStyle.DefaultFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            return DefaultFontVerified.Value;
        }

        if (string.Equals(trimmed, CaptionRenderStyle.BundledFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            return BundledFontVerified.Value;
        }

        if (string.Equals(trimmed, CaptionRenderStyle.BundledInterFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            return BundledInterVerified.Value;
        }

        if (string.Equals(trimmed, CaptionRenderStyle.BundledNunitoSansFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            return BundledNunitoSansVerified.Value;
        }

        return CoverageCache.GetOrAdd(trimmed, CheckInstalledFontCoverage);
    }

    private static IReadOnlyList<CaptionFontEntry> BuildFontList()
    {
        var entries = new List<CaptionFontEntry>
        {
            new(CaptionRenderStyle.DefaultFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: DefaultFontVerified.Value),
            new(CaptionRenderStyle.BundledFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: BundledFontVerified.Value),
            new(CaptionRenderStyle.BundledInterFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: BundledInterVerified.Value),
            new(CaptionRenderStyle.BundledNunitoSansFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: BundledNunitoSansVerified.Value),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CaptionRenderStyle.DefaultFontFamily,
            CaptionRenderStyle.BundledFontFamily,
            CaptionRenderStyle.BundledInterFontFamily,
            CaptionRenderStyle.BundledNunitoSansFontFamily,
        };

        try
        {
            List<string> installed = [];
            foreach (FontFamily family in Fonts.SystemFontFamilies)
            {
                string? name = family.Source;
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                {
                    installed.Add(name);
                }
            }

            installed.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string name in installed)
            {
                entries.Add(new CaptionFontEntry(name, IsBundledDefault: false, HasVerifiedVietnameseCoverage: false));
            }
        }
        catch (Exception)
        {
            // Headless or restricted environment: fall back to default + bundled + Segoe UI.
            if (seen.Add("Segoe UI"))
            {
                entries.Add(new CaptionFontEntry("Segoe UI", IsBundledDefault: false, HasVerifiedVietnameseCoverage: false));
            }
        }

        return entries;
    }

    private static bool VerifyDefaultFontCoverage() =>
        BundledFontVerified.Value
        || CheckInstalledFontCoverage("Segoe UI Variable Text")
        || CheckInstalledFontCoverage("Segoe UI Variable")
        || CheckInstalledFontCoverage("Segoe UI");

    private static bool CheckInstalledFontCoverage(string familyName)
    {
        try
        {
            var typeface = new Typeface(new FontFamily(familyName), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            if (!typeface.TryGetGlyphTypeface(out GlyphTypeface? glyphTypeface) || glyphTypeface is null)
            {
                return false;
            }

            IDictionary<int, ushort> map = glyphTypeface.CharacterToGlyphMap;
            foreach (char ch in OpenTypeFontInspector.VietnamesePrecomposedLetters)
            {
                if (!map.TryGetValue(ch, out ushort glyphIndex) || glyphIndex == 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool VerifyBundledFontCoverage(string assetRelativePath)
    {
        try
        {
            Uri uri = ThemeManager.GetPackUri(assetRelativePath);
            var info = Application.GetResourceStream(uri);
            if (info?.Stream is null)
            {
                return false;
            }

            using var stream = info.Stream;
            byte[] bytes = new byte[stream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            HashSet<int> codePoints = OpenTypeFontInspector.ReadSupportedCodePoints(bytes.AsSpan(0, offset));
            return OpenTypeFontInspector.FindMissingCharacters(codePoints, OpenTypeFontInspector.VietnamesePrecomposedLetters).Count == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
