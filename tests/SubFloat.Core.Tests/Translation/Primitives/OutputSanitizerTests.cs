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
    [InlineData("Okay, the user wants Vietnamese. Let me think.\n</think>\n\nXin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("Reasoning about it</think>Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("<think type=\"x\">plan</think>Xin chào thế giới.", "Xin chào thế giới.")]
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

    [Fact]
    public void Sanitize_PreservesGenericLabelsArbitraryLanguagesAndSourceColonPrefixes()
    {
        SanitizeResult genericResult = OutputSanitizer.Default.Sanitize(
            "Result: we won the match.",
            "Kết quả là chúng tôi đã thắng trận đấu.",
            "vi",
            "en");
        Assert.True(genericResult.IsValid);
        Assert.Equal("Result: we won the match.", genericResult.Text);

        SanitizeResult genericAnswer = OutputSanitizer.Default.Sanitize(
            "Answer: no.",
            "Câu trả lời là không.",
            "vi",
            "en");
        Assert.True(genericAnswer.IsValid);
        Assert.Equal("Answer: no.", genericAnswer.Text);

        SanitizeResult genericOutput = OutputSanitizer.Default.Sanitize(
            "Output: 42 items.",
            "Đầu ra có 42 mục.",
            "vi",
            "en");
        Assert.True(genericOutput.IsValid);
        Assert.Equal("Output: 42 items.", genericOutput.Text);

        SanitizeResult genericSubtitle = OutputSanitizer.Default.Sanitize(
            "Subtitle: opening scene.",
            "Phụ đề cho cảnh mở đầu.",
            "vi",
            "en");
        Assert.True(genericSubtitle.IsValid);
        Assert.Equal("Subtitle: opening scene.", genericSubtitle.Text);

        SanitizeResult genericCaption = OutputSanitizer.Default.Sanitize(
            "Caption: live feed.",
            "Chú thích cho luồng trực tiếp.",
            "vi",
            "en");
        Assert.True(genericCaption.IsValid);
        Assert.Equal("Caption: live feed.", genericCaption.Text);

        // Source itself starts with a word: prefix -> target-language label must not be stripped
        SanitizeResult sourceColon = OutputSanitizer.Default.Sanitize(
            "English: a hard language.",
            "Tiếng Anh: một ngôn ngữ khó.",
            "vi",
            "en");
        Assert.True(sourceColon.IsValid);
        Assert.Equal("English: a hard language.", sourceColon.Text);

        // Non-target language name is never stripped even when source has no colon
        SanitizeResult otherLang = OutputSanitizer.Default.Sanitize(
            "English: a hard language.",
            "Tiếng Anh là một ngôn ngữ khó.",
            "vi",
            "fr");
        Assert.True(otherLang.IsValid);
        Assert.Equal("English: a hard language.", otherLang.Text);
    }

    [Fact]
    public void Sanitize_DecodesOnlyPromptEntitiesReversibly()
    {
        SanitizeResult lessThan = OutputSanitizer.Default.Sanitize(
            "a &lt; b là đúng",
            "a < b is true",
            "en",
            "vi");
        Assert.True(lessThan.IsValid);
        Assert.Equal("a < b là đúng", lessThan.Text);

        // Single-pass decode: &amp;lt; becomes literal &lt;, never double-decoded to <
        SanitizeResult reversible = OutputSanitizer.Default.Sanitize(
            "x &gt; y &amp; z &amp;lt; w",
            "x > y & z &lt; w là đúng",
            "vi",
            "en");
        Assert.True(reversible.IsValid);
        Assert.Equal("x > y & z &lt; w", reversible.Text);

        // Entities outside {&lt;, &gt;, &amp;} remain untouched
        SanitizeResult otherEntities = OutputSanitizer.Default.Sanitize(
            "Cost &quot;10&quot; &nbsp;ok",
            "Chi phí là mười đồng ổn",
            "vi",
            "en");
        Assert.True(otherEntities.IsValid);
        Assert.Equal("Cost &quot;10&quot; &nbsp;ok", otherEntities.Text);
    }

    [Fact]
    public void Sanitize_StripsInvisibleAndTagCharactersWhilePreservingJoiners()
    {
        string smuggled = "Xin\U000E0049\U000E0067\U000E006E chào\u00AD thế\u2060 giới\u202E.";
        SanitizeResult result = OutputSanitizer.Default.Sanitize(smuggled, "Hello world.", "en", "vi");
        Assert.True(result.IsValid);
        Assert.Equal("Xin chào thế giới.", result.Text);

        // Preserve ZWNJ (U+200C) and ZWJ (U+200D) for Arabic/Persian/Indic shaping and emoji sequences
        const string withJoiners = "می\u200Cخواهم 👨\u200D👩\u200D👧";
        SanitizeResult joinerResult = OutputSanitizer.Default.Sanitize(withJoiners, "I want family", "en", "vi");
        Assert.True(joinerResult.IsValid);
        Assert.Equal(withJoiners, joinerResult.Text);
    }

    [Theory]
    [InlineData("Hello wonderful world.", "Hello wonderful world.")]
    [InlineData("hello wonderful world", "Hello wonderful world.")]
    [InlineData("HELLO, WONDERFUL WORLD!", "Hello wonderful world.")]
    [InlineData("\"Hello wonderful world.\"", "Hello wonderful world.")]
    [InlineData("今日はいい天気ですね", "今日はいい天気ですね")]
    public void Sanitize_RejectsSourceEcho(string rawOutput, string sourceText)
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize(rawOutput, sourceText, "ja", "vi");

        Assert.False(result.IsValid);
        Assert.Null(result.Text);
        Assert.Equal(SanitizeFailureReason.SourceEcho, result.FailureReason);
    }

    [Theory]
    [InlineData("iPhone 15", "en", "vi")]
    [InlineData("OK", "en", "vi")]
    [InlineData("Tokyo", "ja", "en")]
    [InlineData("Nguyễn Văn An", "vi", "en")]
    [InlineData("東京", "ja", "en")]
    public void Sanitize_AllowsShortTokensAndProperNounsThroughEchoCheck(string text, string sourceLang, string targetLang)
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize(text, text, sourceLang, targetLang);

        Assert.True(result.IsValid);
        Assert.Equal(text, result.Text);
    }

    [Theory]
    [InlineData("Hi", "Xin chào các bạn", "en", "vi")]
    [InlineData("Ok", "Được rồi nhé", "en", "vi")]
    [InlineData("嗯", "Uh-huh, I see.", "zh", "en")]
    public void Sanitize_ShortLinesSkipLengthRatioCheck(string source, string output, string sourceLang, string targetLang)
    {
        SanitizeResult result = OutputSanitizer.Default.Sanitize(output, source, sourceLang, targetLang);

        Assert.True(result.IsValid);
        Assert.Equal(output, result.Text);
    }

    [Fact]
    public void Sanitize_LongSourceRunawayOutput_StillRejected()
    {
        const string longSource = "We should check the quarterly report tomorrow morning.";
        string runaway = new string('a', 250);

        SanitizeResult result = OutputSanitizer.Default.Sanitize(runaway, longSource, "en", "vi");

        Assert.False(result.IsValid);
        Assert.Equal(SanitizeFailureReason.LengthRatioTooHigh, result.FailureReason);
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
        // "Hello!" = 6 cells; 24 cells = 4.0x (inclusive pass); 25 cells = 4.17x (fail)
        SanitizeResult atUpperBound = OutputSanitizer.Default.Sanitize("123456789012345678901234", "Hello!", "en", "vi");
        Assert.True(atUpperBound.IsValid);
        Assert.Equal(4.0, atUpperBound.LengthRatio, precision: 2);

        SanitizeResult aboveUpperBound = OutputSanitizer.Default.Sanitize("1234567890123456789012345", "Hello!", "en", "vi");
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

        SanitizeResult nestedResult = OutputSanitizer.Default.Sanitize(nestedInput, "Hello world.", "en", "vi");
        SanitizeResult hugeResult = OutputSanitizer.Default.Sanitize(hugeInput, "Hello world.", "en", "vi");
        SanitizeResult unclosedResult = OutputSanitizer.Default.Sanitize(hugeUnclosed, "Hello world.", "en", "vi");

        Assert.True(nestedResult.IsValid);
        Assert.Equal("Xin chào thế giới.", nestedResult.Text);

        Assert.False(hugeResult.IsValid);
        Assert.Equal(SanitizeFailureReason.LengthRatioTooHigh, hugeResult.FailureReason);

        Assert.False(unclosedResult.IsValid);
        Assert.Equal(SanitizeFailureReason.EmptyOutput, unclosedResult.FailureReason);

        // Huge pre-opened reasoning before stray </think> must be dropped without tripping the output cap
        string hugeStrayClose = new string('r', 10_000) + "</think>\nXin chào thế giới.";
        SanitizeResult strayCloseResult = OutputSanitizer.Default.Sanitize(hugeStrayClose, "Hello world.", "en", "vi");
        Assert.True(strayCloseResult.IsValid);
        Assert.Equal("Xin chào thế giới.", strayCloseResult.Text);

        // Valid first line followed by 100 kB of trailing commentary lines must still succeed cleanly
        string validWithHugeTail = "<think>ok</think>\nXin chào thế giới.\n" + new string('z', 100_000);
        SanitizeResult tailResult = OutputSanitizer.Default.Sanitize(validWithHugeTail, "Hello world.", "en", "vi");
        Assert.True(tailResult.IsValid);
        Assert.Equal("Xin chào thế giới.", tailResult.Text);
    }

    [Fact]
    public void Options_ValidatesBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutputSanitizerOptions(minLengthRatio: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutputSanitizerOptions(minLengthRatio: 1.0, maxLengthRatio: 0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutputSanitizerOptions(maxOutputChars: 8));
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
