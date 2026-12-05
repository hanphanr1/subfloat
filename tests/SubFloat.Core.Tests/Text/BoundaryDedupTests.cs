using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Text;

public sealed class BoundaryDedupTests
{
    [Fact]
    public void RemoveOverlap_RemovesSuffixPrefixOverlapKeepingRemainder()
    {
        string result = BoundaryDedup.RemoveOverlap("…the end", "the end of…", "en");

        Assert.Equal("of…", result);
    }

    [Fact]
    public void RemoveOverlap_CaseAndDiacriticInsensitive_KeepsOriginalNextSurfaceText()
    {
        string result = BoundaryDedup.RemoveOverlap(
            "Chúc mừng năm mới",
            "nam moi Hạnh Phúc An Khang",
            "vi");

        Assert.Equal("Hạnh Phúc An Khang", result);
    }

    [Theory]
    [InlineData("Wait", "no no no")]
    [InlineData("no", "no no no")]
    [InlineData("I said no", "no no no")]
    [InlineData("no no", "no no no")]
    public void RemoveOverlap_KeepsGenuineRepeats(string previousFinal, string nextHypothesis)
    {
        string result = BoundaryDedup.RemoveOverlap(previousFinal, nextHypothesis, "en");

        Assert.Equal("no no no", result);
    }

    [Theory]
    [InlineData("ja", "今日はいい天気", "いい天気ですね", "ですね")]
    [InlineData("zh", "我们一起去看电影", "看电影吧", "吧")]
    public void RemoveOverlap_CjkCharacterOverlap_RemovesMultiCharacterOverlap(
        string language,
        string previousFinal,
        string nextHypothesis,
        string expected)
    {
        string result = BoundaryDedup.RemoveOverlap(previousFinal, nextHypothesis, language);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void RemoveOverlap_CompleteOverlap_ReturnsEmpty()
    {
        string result = BoundaryDedup.RemoveOverlap("Thank you so much", "so much", "en");

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void RemoveOverlap_NoOverlap_ReturnsNormalizedNfcNextHypothesis()
    {
        string result = BoundaryDedup.RemoveOverlap("First sentence.", "Second Tie\u0302\u0301ng sentence.", "vi");

        Assert.Equal("Second Tiếng sentence.", result);
    }
}
