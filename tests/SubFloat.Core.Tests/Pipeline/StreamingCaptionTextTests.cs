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

    [Theory]
    [InlineData("Um, artificial intelligence works.", "Artificial intelligence works.")]
    [InlineData("Sure, um, uh, we use Docker.", "Sure, we use Docker.")]
    [InlineData("Hello. Er, ah, hmm, mm, next step.", "Hello. Next step.")]
    [InlineData("that's it, um. So", "that's it. So")]
    [InlineData("that's it um. so", "that's it. So")]
    [InlineData("Is that right, uh? yes", "Is that right? Yes")]
    [InlineData("Hello. Um. Next", "Hello. Next")]
    [InlineData("UM UH ER AH HMM MM", "")]
    [InlineData("Um.", "")]
    [InlineData("Take an umbrella to avoid an error with the hammer.", "Take an umbrella to avoid an error with the hammer.")]
    [InlineData("", "")]
    public void RemoveFillers_drops_standalone_fillers_preserves_capitalisation_and_leaves_real_words_untouched(
        string input,
        string expected)
    {
        Assert.Equal(expected, StreamingCaptionText.RemoveFillers(input));
    }

    [Fact]
    public void RemoveFillers_returns_original_instance_when_no_filler_present()
    {
        string clean = "Take an umbrella to avoid an error.";
        Assert.Same(clean, StreamingCaptionText.RemoveFillers(clean));
    }

    [Theory]
    [InlineData("BACK TO THE EIGHTY S AND IN NINETY S", "BACK TO THE 80S AND IN 90S")]
    [InlineData("back to the twenty s, thirty s, and seventy s.", "back to the 20s, 30s, and 70s.")]
    [InlineData("BUT AT AT ITS BASIS", "BUT AT ITS BASIS")]
    [InlineData("YOU, YOU GIVE IT TEXT OF OF WHAT WE, WE NEED", "YOU GIVE IT TEXT OF WHAT WE NEED")]
    [InlineData("LARGE LARGE LANGUAGE MODELS AND AND FINALLY", "LARGE LANGUAGE MODELS AND FINALLY")]
    [InlineData("KIND KIND OF TRANSITIONED OR OR SOFTWARE", "KIND OF TRANSITIONED OR SOFTWARE")]
    [InlineData("WAIT. WAIT A MOMENT", "WAIT. WAIT A MOMENT")]
    [InlineData("I THINK THAT THAT IS RIGHT", "I THINK THAT THAT IS RIGHT")]
    [InlineData("ALL THE FAITH HE HAD HAD WAS REAL", "ALL THE FAITH HE HAD HAD WAS REAL")]
    [InlineData("VERY VERY GOOD AND REALLY REALLY FAST", "VERY VERY GOOD AND REALLY REALLY FAST")]
    [InlineData("CALL FIVE FIVE FIVE ONE ONE ZERO ZERO", "CALL FIVE FIVE FIVE ONE ONE ZERO ZERO")]
    [InlineData("EIGHTY SECONDS LATER", "EIGHTY SECONDS LATER")]
    [InlineData("IT WAS SO SO", "IT WAS SO SO")]
    public void NormalizeEnglishStreamingHypothesis_normalizes_decades_and_stutters_without_corrupting_valid_english(
        string input,
        string expected)
    {
        string normalized = StreamingCaptionText.NormalizeEnglishStreamingHypothesis(input);
        Assert.Equal(expected, normalized);
        // Must be idempotent and return same reference when already normalized.
        Assert.Same(normalized, StreamingCaptionText.NormalizeEnglishStreamingHypothesis(normalized));
    }

    [Fact]
    public void NormalizeEnglishStreamingHypothesis_preserves_all_caps_so_Format_lowercases_decades_cleanly()
    {
        string raw = "BACK TO THE EIGHTY S AND NINETY S";
        string normalized = StreamingCaptionText.NormalizeEnglishStreamingHypothesis(raw);
        Assert.Equal("BACK TO THE 80S AND 90S", normalized);
        Assert.Equal("Back to the 80s and 90s.", StreamingCaptionText.Format(normalized, sentenceStart: true, endSentence: true));
    }

    [Fact]
    public void NormalizeEnglishStreamingHypothesis_returns_original_instance_when_clean()
    {
        string clean = "ARTIFICIAL INTELLIGENCE IS SOFTWARE THAT LEARNS PATTERNS";
        Assert.Same(clean, StreamingCaptionText.NormalizeEnglishStreamingHypothesis(clean));
    }
}
