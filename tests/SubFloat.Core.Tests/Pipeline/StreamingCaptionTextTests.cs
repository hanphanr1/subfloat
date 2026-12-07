using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class StreamingCaptionTextTests
{
    [Theory]
    [InlineData("GOOD EVENING EVERYONE", true, false, "Good evening everyone")]
    [InlineData(" GOOD  EVENING ", false, false, "good evening")]
    [InlineData("I THINK I'M READY AND I'LL GO", true, true, "I think I'm ready and I'll go.")]
    [InlineData("IT IS MINE", true, true, "It is mine.")]
    [InlineData("Already cased, thanks", false, true, "Already cased, thanks.")]
    [InlineData("ends with a question?", true, true, "Ends with a question?")]
    [InlineData("   ", true, true, "")]
    [InlineData("", true, false, "")]
    public void Formats_model_text_as_caption_text(string raw, bool sentenceStart, bool endSentence, string expected) =>
        Assert.Equal(expected, StreamingCaptionText.Format(raw, sentenceStart, endSentence));

    [Fact]
    public void Formats_from_an_offset_without_the_committed_prefix()
    {
        Assert.Equal("weather today.", StreamingCaptionText.Format("THE WEATHER TODAY", 4, sentenceStart: false, endSentence: true));
        Assert.Equal(string.Empty, StreamingCaptionText.Format("THE", 3, sentenceStart: true, endSentence: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => StreamingCaptionText.Format("A", 2, true, true));
    }

    [Fact]
    public void Formats_a_range_without_copying_the_text_around_it()
    {
        const string raw = "THE WEATHER TODAY IS FINE";
        Assert.Equal("weather today", StreamingCaptionText.Format(raw, 4, 13, sentenceStart: false, endSentence: false));
        Assert.Equal("The.", StreamingCaptionText.Format(raw, 0, 3, sentenceStart: true, endSentence: true));
        Assert.Equal(string.Empty, StreamingCaptionText.Format(raw, 3, 1, sentenceStart: true, endSentence: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => StreamingCaptionText.Format(raw, 20, 6, true, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => StreamingCaptionText.Format(raw, 0, -1, true, true));
    }

    [Theory]
    [InlineData("Good evening every", "Good evening", "every")]
    [InlineData("Good", "", "Good")]
    public void Splits_a_partial_into_stable_words_and_the_growing_last_word(string text, string committed, string tail) =>
        Assert.Equal((committed, tail), StreamingCaptionText.SplitPartial(text));

    [Fact]
    public void Formatting_keeps_the_stable_prefix_identical_as_the_text_grows()
    {
        string shorter = StreamingCaptionText.Format("I SAW THE", sentenceStart: true, endSentence: false);
        string longer = StreamingCaptionText.Format("I SAW THE WEATHER", sentenceStart: true, endSentence: false);

        Assert.StartsWith(StreamingCaptionText.SplitPartial(shorter).Committed, longer, StringComparison.Ordinal);
    }
}
