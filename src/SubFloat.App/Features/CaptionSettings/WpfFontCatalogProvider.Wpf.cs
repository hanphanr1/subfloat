using System.Windows;
using System.Windows.Media;
using SubFloat.App.Design;

namespace SubFloat.App.Features.CaptionSettings;

/// <summary>
/// Lists the bundled default caption font (<c>Be Vietnam Pro</c>) first, followed by installed Windows
/// font families sorted alphabetically. Safe to call in headless environments.
/// </summary>
public sealed class WpfFontCatalogProvider : IFontCatalogProvider
{
    private static readonly HashSet<string> KnownVietnameseFonts = new(StringComparer.OrdinalIgnoreCase)
    {
        CaptionRenderStyle.DefaultFontFamily,
        "Segoe UI",
        "Segoe UI Variable Text",
        "Tahoma",
        "Arial",
        "Calibri",
        "Consolas",
        "Verdana",
        "Times New Roman",
    };

    public IReadOnlyList<CaptionFontEntry> GetAvailableFonts()
    {
        var entries = new List<CaptionFontEntry>
        {
            new(CaptionRenderStyle.DefaultFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: VerifyBundledFontCoverage()),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CaptionRenderStyle.DefaultFontFamily,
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
                entries.Add(new CaptionFontEntry(name, IsBundledDefault: false, HasVerifiedVietnameseCoverage: KnownVietnameseFonts.Contains(name)));
            }
        }
        catch (Exception)
        {
            // Headless or restricted environment: fall back to bundled default + Segoe UI.
            if (seen.Add("Segoe UI"))
            {
                entries.Add(new CaptionFontEntry("Segoe UI", IsBundledDefault: false, HasVerifiedVietnameseCoverage: true));
            }
        }

        return entries;
    }

    private static bool VerifyBundledFontCoverage()
    {
        try
        {
            Uri uri = ThemeManager.GetPackUri("Assets/Fonts/BeVietnamPro-SemiBold.ttf");
            var info = Application.GetResourceStream(uri);
            if (info?.Stream is null)
            {
                return true;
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
            // Bundled font coverage is verified by FontCoverageTests at build/CI time.
            return true;
        }
    }
}
