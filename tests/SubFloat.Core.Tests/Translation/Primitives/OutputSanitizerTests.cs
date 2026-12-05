using System.Diagnostics;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Primitives;

public sealed class OutputSanitizerTests
{
    [Theory]
    [InlineData("<think>Let me translate this carefully.</think>Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("<THINK>Internal plan</THINK>\nXin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("<thought>step 1</thought><reasoning>step 2</reasoning>Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("<think>outer <think>inner</think> still outer</think>Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("</think>Xin chào thế giới.", "Xin chào thế giới.")]
    public void Sanitize_StripsReasoningBlocksIncludingNestedAndStrayTags(string rawOutput, string expected)
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize(rawOutput, "Hello world.", "en", "vi");

        Assert.True(result.IsValid);
        Assert.Equal(expected, result.Text);
        Assert.Equal(SanitizeFailureReason.None, result.FailureReason);
    }

    [Fact]
    public void Sanitize_UnclosedReasoningBlock_RejectsAsEmptyOutput()
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize(
            "<think>I am still thinking and never finished...",
            "Hello world.",
            "en",
            "vi");

        Assert.False(result.IsValid);
        Assert.Null(result.Text);
        Assert.Equal(SanitizeFailureReason.EmptyOutput, result.FailureReason);
    }

    [Theory]
    [InlineData("Translation: Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("Vietnamese: Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("Vietnamese translation: Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("Bản dịch: Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("Output: Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("Translation:\nXin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("\"Xin chào thế giới.\"", "Xin chào thế giới.")]
    [InlineData("“Xin chào thế giới.”", "Xin chào thế giới.")]
    [InlineData("'Xin chào thế giới.'", "Xin chào thế giới.")]
    [InlineData("«Xin chào thế giới.»", "Xin chào thế giới.")]
    [InlineData("\"Translation: Xin chào thế giới.\"", "Xin chào thế giới.")]
    [InlineData("```\nXin chào thế giới.\n```", "Xin chào thế giới.")]
    public void Sanitize_StripsLabelsQuotesAndCodeFences(string rawOutput, string expected)
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize(rawOutput, "Hello world.", "en", "vi");

        Assert.True(result.IsValid);
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void Sanitize_PreservesInternalApostrophesAndTwoSeparateQuotedPhrases()
    {
        SanitizeResult apostrophe = OutputSanitizer.Default.Sanitize("Don't worry about it.", "Đừng lo lắng về điều đó.", "vi", "en");
        Assert.True(apostrophe.IsValid);
        Assert.Equal("Don't worry about it.", apostrophe.Text);

        SanitizeResult twoQuotes = OutputSanitizer.Default.Sanitize("\"Yes\" and \"No\"", "\"Có\" và \"Không\"", "vi", "en");
        Assert.True(twoQuotes.IsValid);
        Assert.Equal("\"Yes\" and \"No\"", twoQuotes.Text);
    }

    [Fact]
    public void Sanitize_StripsExtraTrailingLines()
    {
        string raw = "Xin chào thế giới.\nNote: This is a friendly greeting.\nAlternative: Chào thế giới.";
        SanitizeResult result = OutputSanitizer.Default.Sanitize(raw, "Hello world.", "en", "vi");

        Assert.True(result.IsValid);
        Assert.Equal("Xin chào thế giới.", result.Text);
    }

    [Theory]
    [InlineData("Hello world.", "Hello world.")]
    [InlineData("hello world", "Hello world.")]
    [InlineData("HELLO, WORLD!", "Hello world.")]
    [InlineData("\"Hello world.\"", "Hello world.")]
    public void Sanitize_RejectsSourceEcho(string rawOutput, string sourceText)
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize(rawOutput, sourceText, "en", "vi");

        Assert.False(result.IsValid);
        Assert.Null(result.Text);
        Assert.Equal(SanitizeFailureReason.SourceEcho, result.FailureReason);
    }

    [Fact]
    public void Sanitize_AllowsPureNumericTextThatHasNoLetters()
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize("2026", "2026", "en", "vi");

        Assert.True(result.IsValid);
        Assert.Equal("2026", result.Text);
    }

    [Fact]
    public void Sanitize_ValidatesLengthRatioInCellsIncludingEastAsianWide()
    {
        // "Hello" = 5 cells; 20 cells = 4.0x (inclusive pass); 21 cells = 4.2x (fail)
        SanitizeResult atUpperBound = OutputSanitizer.Default.Sanitize("12345678901234567890", "Hello", "en", "vi");
        Assert.True(atUpperBound.IsValid);
        Assert.Equal(4.0, atUpperBound.LengthRatio, precision: 2);

        SanitizeResult aboveUpperBound = OutputSanitizer.Default.Sanitize("123456789012345678901", "Hello", "en", "vi");
        Assert.False(aboveUpperBound.IsValid);
        Assert.Equal(SanitizeFailureReason.LengthRatioTooHigh, aboveUpperBound.FailureReason);

        // Source = 20 cells; 4 cells = 0.2x (inclusive pass); 3 cells = 0.15x (fail)
        const string source20 = "Good morning friends";
        SanitizeResult atLowerBound = OutputSanitizer.Default.Sanitize("Chào", source20, "en", "vi");
        Assert.True(atLowerBound.IsValid);
        Assert.Equal(0.2, atLowerBound.LengthRatio, precision: 2);

        SanitizeResult belowLowerBound = OutputSanitizer.Default.Sanitize("Vui", source20, "en", "vi");
        Assert.False(belowLowerBound.IsValid);
        Assert.Equal(SanitizeFailureReason.LengthRatioTooLow, belowLowerBound.FailureReason);

        // Japanese wide characters: "こんにちは世界" = 7 * 2 = 14 cells; "Hello world" = 11 cells => 11/14 ≈ 0.79
        SanitizeResult cjk = OutputSanitizer.Default.Sanitize("Hello world", "こんにちは世界", "ja", "en");
        Assert.True(cjk.IsValid);
        Assert.InRange(cjk.LengthRatio, 0.78, 0.80);

        // Japanese wide output: "東京" = 4 cells against "Today is a very sunny day in town" (33 cells) => 4/33 ≈ 0.12 < 0.2
        SanitizeResult cjkTooShort = OutputSanitizer.Default.Sanitize("東京", "Today is a very sunny day in town", "en", "ja");
        Assert.False(cjkTooShort.IsValid);
        Assert.Equal(SanitizeFailureReason.LengthRatioTooLow, cjkTooShort.FailureReason);
    }

    [Fact]
    public void Pathological_100KbAndDeeplyNestedThinkTags_CompletesFastAndBounded()
    {
        // 5,000 nested <think> ... </think> (~75 kB) followed by valid translation
        string nestedOpen = string.Concat(Enumerable.Repeat("<think>", 5_000));
        string nestedClose = string.Concat(Enumerable.Repeat("</think>", 5_000));
        string nestedInput = nestedOpen + "inner thoughts" + nestedClose + "Xin chào thế giới.";

        // 100 kB runaway output without think tags
        string hugeInput = new string('x', 100_000);

        // 100 kB unclosed think block
        string hugeUnclosed = "<think>" + new string('a', 100_000);

        var sw = Stopwatch.StartNew();
        SanitizeResult nestedResult = OutputSanitizer.Default.Sanitize(nestedInput, "Hello world.", "en", "vi");
        SanitizeResult hugeResult = OutputSanitizer.Default.Sanitize(hugeInput, "Hello world.", "en", "vi");
        SanitizeResult unclosedResult = OutputSanitizer.Default.Sanitize(hugeUnclosed, "Hello world.", "en", "vi");
        sw.Stop();

        Assert.True(nestedResult.IsValid);
        Assert.Equal("Xin chào thế giới.", nestedResult.Text);

        Assert.False(hugeResult.IsValid);
        Assert.Equal(SanitizeFailureReason.LengthRatioTooHigh, hugeResult.FailureReason);

        Assert.False(unclosedResult.IsValid);
        Assert.Equal(SanitizeFailureReason.EmptyOutput, unclosedResult.FailureReason);

        // Valid first line followed by 100 kB of trailing commentary lines must still succeed cleanly
        string validWithHugeTail = "<think>ok</think>\nXin chào thế giới.\n" + new string('z', 100_000);
        SanitizeResult tailResult = OutputSanitizer.Default.Sanitize(validWithHugeTail, "Hello world.", "en", "vi");
        Assert.True(tailResult.IsValid);
        Assert.Equal("Xin chào thế giới.", tailResult.Text);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected linear-time scan, took {sw.Elapsed}.");
    }

    [Fact]
    public void SanitizeResult_ToStringAndToTranslationResult_DoNotLeakText()
    {
        SanitizeResult valid = OutputSanitizer.Default.Sanitize("Bản dịch bí mật 991", "Secret line 991", "en", "vi");
        Assert.True(valid.IsValid);
        Assert.DoesNotContain("991", valid.ToString(), StringComparison.Ordinal);

        TranslationResult ok = valid.ToTranslationResult();
        Assert.True(ok.IsSuccess);
        Assert.Equal("Bản dịch bí mật 991", ok.Text);

        SanitizeResult echo = OutputSanitizer.Default.Sanitize("Secret line 991", "Secret line 991", "en", "vi");
        TranslationResult failed = echo.ToTranslationResult();
        Assert.Equal(TranslationStatus.ValidationFailed, failed.Status);
        Assert.Null(failed.Text);
        Assert.DoesNotContain("Secret", failed.Reason ?? string.Empty, StringComparison.Ordinal);
    }
}
