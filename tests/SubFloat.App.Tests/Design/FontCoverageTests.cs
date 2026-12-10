using System.IO;
using System.Xml.Linq;
using SubFloat.App.Design;
using Xunit;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Verifies bundled Be Vietnam Pro fonts (Medium + SemiBold), SIL OFL 1.1 text, provenance,
/// file-size budget, full 134-letter Vietnamese glyph coverage, and typography/fallback contract.
/// </summary>
public sealed class FontCoverageTests
{
    private const long MaxAssetBytes = 1_000_000;
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Vietnamese_catalog_contains_exact_134_unique_precomposed_letters()
    {
        string letters = OpenTypeFontInspector.VietnamesePrecomposedLetters;
        Assert.Equal(134, letters.Length);
        Assert.Equal(134, letters.Distinct().Count());
    }

    [Theory]
    [InlineData("BeVietnamPro-Medium.ttf", "Be Vietnam Pro")]
    [InlineData("BeVietnamPro-SemiBold.ttf", "Be Vietnam Pro")]
    [InlineData("BeVietnamPro-Bold.ttf", "Be Vietnam Pro")]
    [InlineData("Inter-Medium.ttf", "Inter")]
    [InlineData("Inter-SemiBold.ttf", "Inter")]
    [InlineData("Inter-Bold.ttf", "Inter")]
    [InlineData("NunitoSans-Medium.ttf", "Nunito Sans")]
    [InlineData("NunitoSans-SemiBold.ttf", "Nunito Sans")]
    [InlineData("NunitoSans-Bold.ttf", "Nunito Sans")]
    public void Bundled_caption_font_covers_all_134_vietnamese_letters_and_ascii(string fileName, string expectedFamily)
    {
        string path = Path.Combine(DesignTestPaths.FontsDir, fileName);
        Assert.True(File.Exists(path), $"Expected font file '{path}'.");

        long size = new FileInfo(path).Length;
        Assert.InRange(size, 20_000, MaxAssetBytes - 1);

        string? family = OpenTypeFontInspector.ReadFontFamilyName(path);
        Assert.Equal(expectedFamily, family);

        HashSet<int> codePoints = OpenTypeFontInspector.ReadSupportedCodePoints(path);
        IReadOnlyList<char> missingVi = OpenTypeFontInspector.FindMissingCharacters(codePoints, OpenTypeFontInspector.VietnamesePrecomposedLetters);
        IReadOnlyList<char> missingAscii = OpenTypeFontInspector.FindMissingCharacters(codePoints, OpenTypeFontInspector.AsciiLetters);

        Assert.True(missingVi.Count == 0, $"{fileName} is missing Vietnamese letters: {new string([.. missingVi])}");
        Assert.True(missingAscii.Count == 0, $"{fileName} is missing ASCII letters: {new string([.. missingAscii])}");

        // Negative control (NIT-10): Latin/Vietnamese caption font must report CJK glyphs as missing so a broken parser cannot pass tautologically.
        IReadOnlyList<char> missingCjk = OpenTypeFontInspector.FindMissingCharacters(codePoints, "字실");
        Assert.Contains('字', missingCjk);
        Assert.Contains('실', missingCjk);
    }

    [Fact]
    public void Official_ofl_licence_and_provenance_sit_beside_the_fonts()
    {
        string oflPath = Path.Combine(DesignTestPaths.FontsDir, "OFL.txt");
        string oflInterPath = Path.Combine(DesignTestPaths.FontsDir, "OFL-Inter.txt");
        string oflNunitoPath = Path.Combine(DesignTestPaths.FontsDir, "OFL-NunitoSans.txt");
        string provenancePath = Path.Combine(DesignTestPaths.FontsDir, "PROVENANCE.md");

        Assert.True(File.Exists(oflPath), "SIL OFL.txt must be committed beside the font files.");
        Assert.True(File.Exists(oflInterPath), "SIL OFL-Inter.txt must be committed beside Inter font files.");
        Assert.True(File.Exists(oflNunitoPath), "SIL OFL-NunitoSans.txt must be committed beside Nunito Sans font files.");
        Assert.True(File.Exists(provenancePath), "PROVENANCE.md must record the pinned upstream source and SHA-256 hashes.");

        string ofl = File.ReadAllText(oflPath);
        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", ofl, StringComparison.Ordinal);
        Assert.Contains("Be Vietnam Pro", ofl, StringComparison.Ordinal);

        string oflInter = File.ReadAllText(oflInterPath);
        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", oflInter, StringComparison.Ordinal);
        Assert.Contains("Inter", oflInter, StringComparison.Ordinal);

        string oflNunito = File.ReadAllText(oflNunitoPath);
        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", oflNunito, StringComparison.Ordinal);
        Assert.Contains("Nunito Sans", oflNunito, StringComparison.Ordinal);

        string provenance = File.ReadAllText(provenancePath);
        Assert.Contains("https://", provenance, StringComparison.Ordinal);
        foreach (string expectedFile in new[]
        {
            "BeVietnamPro-Medium.ttf",
            "BeVietnamPro-SemiBold.ttf",
            "BeVietnamPro-Bold.ttf",
            "Inter-Medium.ttf",
            "Inter-SemiBold.ttf",
            "Inter-Bold.ttf",
            "NunitoSans-Medium.ttf",
            "NunitoSans-SemiBold.ttf",
            "NunitoSans-Bold.ttf",
        })
        {
            Assert.Contains(expectedFile, provenance, StringComparison.Ordinal);
        }

        Assert.Contains("SIL OFL 1.1", provenance, StringComparison.Ordinal);
    }

    [Fact]
    public void Typography_dictionary_declares_spec_font_stacks_and_scale()
    {
        XDocument typo = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Typography.xaml"));

        string chromeFont = ReadToken(typo, DesignTokenKeys.Fonts.Chrome);
        Assert.Contains("Segoe UI Variable Text", chromeFont, StringComparison.Ordinal);
        Assert.Contains("Segoe UI", chromeFont, StringComparison.Ordinal);

        string captionFont = ReadToken(typo, DesignTokenKeys.Fonts.Caption);
        Assert.Contains("Be Vietnam Pro", captionFont, StringComparison.Ordinal);
        Assert.Contains("Segoe UI", captionFont, StringComparison.Ordinal);
        Assert.True(
            captionFont.IndexOf("Be Vietnam Pro", StringComparison.Ordinal) < captionFont.IndexOf("Segoe UI", StringComparison.Ordinal),
            $"Bundled Be Vietnam Pro must precede Segoe UI in Font.Caption so Vietnamese renders in Be Vietnam Pro, got '{captionFont}'.");
        Assert.Contains("Yu Gothic UI", captionFont, StringComparison.Ordinal);
        Assert.Contains("Malgun Gothic", captionFont, StringComparison.Ordinal);
        Assert.Contains("Microsoft YaHei UI", captionFont, StringComparison.Ordinal);

        string interFont = ReadToken(typo, DesignTokenKeys.Fonts.CaptionBundledInter);
        Assert.Contains("/SubFloat;component/Assets/Fonts/#Inter", interFont, StringComparison.Ordinal);
        Assert.Contains("Segoe UI", interFont, StringComparison.Ordinal);

        string nunitoFont = ReadToken(typo, DesignTokenKeys.Fonts.CaptionBundledNunitoSans);
        Assert.Contains("/SubFloat;component/Assets/Fonts/#Nunito Sans", nunitoFont, StringComparison.Ordinal);
        Assert.Contains("Segoe UI", nunitoFont, StringComparison.Ordinal);

        // SPEC §5.1 scale: 12/18, 14/21, 16/24, 20/28, 28/34.
        Assert.Equal("12", ReadToken(typo, "Type.Size.Xs"));
        Assert.Equal("18", ReadToken(typo, "Type.LineHeight.Xs"));
        Assert.Equal("14", ReadToken(typo, "Type.Size.Sm"));
        Assert.Equal("21", ReadToken(typo, "Type.LineHeight.Sm"));
        Assert.Equal("16", ReadToken(typo, "Type.Size.Md"));
        Assert.Equal("24", ReadToken(typo, "Type.LineHeight.Md"));
        Assert.Equal("20", ReadToken(typo, "Type.Size.Lg"));
        Assert.Equal("28", ReadToken(typo, "Type.LineHeight.Lg"));
        Assert.Equal("28", ReadToken(typo, "Type.Size.Xl"));
        Assert.Equal("34", ReadToken(typo, "Type.LineHeight.Xl"));
    }

    private static string ReadToken(XDocument doc, string key)
    {
        XElement? element = doc.Root!.Elements()
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, key, StringComparison.Ordinal));
        Assert.NotNull(element);
        return element!.Value.Trim();
    }
}
