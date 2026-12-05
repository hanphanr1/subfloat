using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Text;

public sealed class TextNormalizerTests
{
    [Fact]
    public void Normalize_CollapsesWhitespaceAndNormalizesNfc()
    {
        const string raw = "  \t Hello\u00A0\u00A0   world \r\n\n  Tie\u0302\u0301ng\u3000Vie\u0323\u0302t \u200B ";
        string normalized = TextNormalizer.Normalize(raw);

        Assert.Equal("Hello world Tiếng Việt", normalized);
    }

    [Theory]
    [InlineData("[Music]", "")]
    [InlineData("[BLANK_AUDIO]", "")]
    [InlineData("(applause)", "")]
    [InlineData("(upbeat music) Hello world", "Hello world")]
    [InlineData("[Music] Xin chào các bạn [Applause]", "Xin chào các bạn")]
    [InlineData("*laughter* Okay let's start", "Okay let's start")]
    [InlineData("♪ la la la ♪ Good morning", "Good morning")]
    [InlineData("<|startoftranscript|> <|en|> Testing one two <|endoftext|>", "Testing one two")]
    [InlineData("【音楽】 こんにちは （拍手）", "こんにちは")]
    [InlineData("[Nhạc] Hôm nay trời đẹp (vỗ tay)", "Hôm nay trời đẹp")]
    public void Normalize_StripsNonSpeechTagsWhilePreservingSpeech(string input, string expected)
    {
        string actual = TextNormalizer.Normalize(input);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Normalize_PreservesMeaningfulParentheticalOrBracketlessText()
    {
        const string input = "Call me (John) tomorrow at 5";
        string actual = TextNormalizer.Normalize(input);

        Assert.Equal("Call me (John) tomorrow at 5", actual);
    }

    [Fact]
    public void NormalizeWhitespace_PreservesTagsButCollapsesWhitespace()
    {
        const string input = "  [Music]   Hello   world  ";
        string actual = TextNormalizer.NormalizeWhitespace(input);

        Assert.Equal("[Music] Hello world", actual);
    }
}
