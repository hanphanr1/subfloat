using System.Globalization;
using System.Text;
using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Text;

public sealed class TextUnitsTests
{
    [Fact]
    public void Tokenize_EnglishAndVietnamese_SplitsIntoWordsAndNormalizesNfc()
    {
        // NFD decomposed "Tiếng Việt"
        string nfdVietnamese = "Tie\u0302\u0301ng Vie\u0323\u0302t o\u031B\u0300i";
        var units = TextUnits.Tokenize(nfdVietnamese, "vi");

        Assert.Equal(3, units.Count);
        Assert.Equal("Tiếng", units[0].Text);
        Assert.Equal("Việt", units[1].Text);
        Assert.Equal("ời", units[2].Text);
        Assert.True(units[0].Text.IsNormalized(NormalizationForm.FormC));
        Assert.True(units[1].Text.IsNormalized(NormalizationForm.FormC));
    }

    [Theory]
    [InlineData("ja", "今日はいい天気", new[] { "今", "日", "は", "い", "い", "天", "気" })]
    [InlineData("ja-JP", "東京タワー", new[] { "東", "京", "タ", "ワ", "ー" })]
    [InlineData("zh", "你好世界", new[] { "你", "好", "世", "界" })]
    [InlineData("zh-CN", "今天天气很好", new[] { "今", "天", "天", "气", "很", "好" })]
    [InlineData("zh-TW", "繁體中文", new[] { "繁", "體", "中", "文" })]
    public void Tokenize_JapaneseAndChinese_UsesPerCharacterUnits(
        string language,
        string input,
        string[] expectedUnits)
    {
        var units = TextUnits.Tokenize(input, language);

        Assert.Equal(expectedUnits, units.Select(u => u.Text).ToArray());
    }

    [Fact]
    public void Tokenize_JapaneseSupplementaryIdeograph_KeepsSurrogatePairAsSingleUnit()
    {
        const string surrogateChar = "\U00020000";
        var units = TextUnits.Tokenize($"あ{surrogateChar}い", "ja");

        Assert.Equal(new[] { "あ", surrogateChar, "い" }, units.Select(u => u.Text).ToArray());
        Assert.Equal(2, units[1].CellWidth);
    }

    [Fact]
    public void GetCellWidth_AssignsWideWidth2AndNarrowWidth1AndCombiningWidth0()
    {
        Assert.Equal(5, TextUnits.GetCellWidth("Hello"));
        Assert.Equal(10, TextUnits.GetCellWidth("Tiếng Việt")); // 10 NFC letters/space
        Assert.Equal(10, TextUnits.GetCellWidth("Tie\u0302\u0301ng Vie\u0323\u0302t")); // NFD normalises to NFC width 10
        Assert.Equal(4, TextUnits.GetCellWidth("東京"));
        Assert.Equal(4, TextUnits.GetCellWidth("中文"));
        Assert.Equal(4, TextUnits.GetCellWidth("한국"));
    }

    [Theory]
    [InlineData("A", 1)]
    [InlineData("ệ", 1)]
    [InlineData("Đ", 1)]
    [InlineData("ｱ", 1)] // Halfwidth Katakana
    [InlineData("あ", 2)] // Hiragana
    [InlineData("ア", 2)] // Katakana
    [InlineData("漢", 2)] // CJK Unified Ideograph
    [InlineData("한", 2)] // Hangul Syllable
    [InlineData("Ａ", 2)] // Fullwidth Latin
    [InlineData("\u3000", 2)] // Ideographic Space
    [InlineData("\u200B", 0)] // Zero-Width Space
    [InlineData("\u0301", 0)] // Combining Acute Accent
    public void GetCellWidth_IndividualCharactersMatchEastAsianWidths(string text, int expectedWidth)
    {
        Assert.Equal(expectedWidth, TextUnits.GetCellWidth(text));
    }

    [Fact]
    public void GetCellWidth_MixedLatinAndCjk_SumsCorrectly()
    {
        Assert.Equal(7, TextUnits.GetCellWidth("ABCあ漢"));
    }

    [Theory]
    [InlineData("Tiếng Việt", "tieng viet", true)]
    [InlineData("Đà Nẵng", "da nang", true)]
    [InlineData("Tie\u0302\u0301ng Vie\u0323\u0302t", "Tiếng Việt", true)]
    [InlineData("Phở Bò", "pho bo", true)]
    [InlineData("Phở Bò", "phở gà", false)]
    [InlineData("Café!", "cafe", true)]
    public void EqualsDiacriticInsensitive_ComparesVietnameseAndAccentedTextCorrectly(
        string left,
        string right,
        bool expectedEqual)
    {
        Assert.Equal(expectedEqual, TextUnits.EqualsDiacriticInsensitive(left, right));
    }

    [Fact]
    public void Comparison_IsCultureInvariantUnderTurkishLocale()
    {
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

            Assert.True(TextUnits.EqualsDiacriticInsensitive("TITLE", "title"));
            Assert.True(TextUnits.EqualsDiacriticInsensitive("I", "i"));

            var upper = TextUnits.Tokenize("IN THE END", "en");
            var lower = TextUnits.Tokenize("in the end", "en");

            Assert.Equal(upper.Count, lower.Count);
            for (int i = 0; i < upper.Count; i++)
            {
                Assert.True(TextUnits.AreEquivalent(upper[i], lower[i], ignoreDiacritics: false));
                Assert.True(TextUnits.AreEquivalent(upper[i], lower[i], ignoreDiacritics: true));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void NormalizeNfc_SanitizesUnpairedSurrogatesWithoutThrowing()
    {
        string input = "hello \uD800 world \uDC00!";
        string normalized = TextUnits.NormalizeNfc(input);

        Assert.Contains("\uFFFD", normalized, StringComparison.Ordinal);
        Assert.True(normalized.IsNormalized(NormalizationForm.FormC));
    }

    [Fact]
    public void Tokenize_ZwjAndZwnj_DoNotSplitWordsOrEmojiSequences()
    {
        const string familyEmoji = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        var enUnits = TextUnits.Tokenize($"hi {familyEmoji} there", "en");
        Assert.Equal(new[] { "hi", familyEmoji, "there" }, enUnits.Select(u => u.Text).ToArray());

        var jaUnits = TextUnits.Tokenize($"あ{familyEmoji}い", "ja");
        Assert.Equal(new[] { "あ", familyEmoji, "い" }, jaUnits.Select(u => u.Text).ToArray());

        const string persianWithZwnj = "می\u200Cخواهم";
        var faUnits = TextUnits.Tokenize(persianWithZwnj, "fa");
        Assert.Equal(new[] { persianWithZwnj }, faUnits.Select(u => u.Text).ToArray());

        // Verify HypothesisStabilizer preserves ZWJ inside committed text.
        var stabilizer = new HypothesisStabilizer("en");
        stabilizer.Update($"hi {familyEmoji}");
        var committed = stabilizer.Update($"hi {familyEmoji} there");
        Assert.Equal($"hi {familyEmoji}", committed.Committed);
        Assert.Equal("there", committed.Tail);
    }

    [Fact]
    public void Runtime_InvariantGlobalizationIsDisabledAndNfcNormalizationWorks()
    {
        bool isInvariant = AppContext.TryGetSwitch("System.Globalization.Invariant", out bool enabled) && enabled;
        Assert.False(
            isInvariant,
            "InvariantGlobalization must be disabled for SubFloat.Core.Text because Unicode NFC/NFD normalization requires ICU/NLS.");

        string composed = TextUnits.NormalizeNfc("e\u0301");
        Assert.True(
            string.Equals(composed, "\u00E9", StringComparison.Ordinal),
            "Unicode NFC normalization failed to compose 'e' + U+0301 into U+00E9. Verify InvariantGlobalization is disabled and ICU/NLS is active.");
    }

    [Fact]
    public void JoinUnits_JapaneseAndChineseMixedScript_PreservesSpaces()
    {
        var jaUnits = TextUnits.Tokenize("今日は Windows を使う", "ja");
        Assert.Equal("今日は Windows を使う", TextUnits.JoinUnits(jaUnits, "ja"));

        var zhUnits = TextUnits.Tokenize("我在用 Visual Studio Code 写代码", "zh");
        Assert.Equal("我在用 Visual Studio Code 写代码", TextUnits.JoinUnits(zhUnits, "zh"));

        // Also verify HypothesisStabilizer preserves mixed-script spaces as units commit incrementally.
        var stabilizer = new HypothesisStabilizer("ja");
        stabilizer.Update("今日は");
        var r2 = stabilizer.Update("今日は Windows");
        Assert.Equal("今日は", r2.Committed);
        Assert.Equal("Windows", r2.Tail);

        var r3 = stabilizer.Update("今日は Windows を使う");
        Assert.Equal("今日は Windows", r3.Committed);
        Assert.Equal("を使う", r3.Tail);

        var r4 = stabilizer.Update("今日は Windows を使うよ");
        Assert.Equal("今日は Windows を使う", r4.Committed);
        Assert.Equal("よ", r4.Tail);
    }
}
