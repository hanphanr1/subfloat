using System.Text;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

public sealed class OpusMtTextTests
{
    [Fact]
    public void Normalize_collapses_whitespace_and_strips_nul_and_controls()
    {
        Assert.Equal("Hello world again", OpusMtText.Normalize("  Hello\0 \t world\r\n\u0007again  "));
    }

    [Fact]
    public void Normalize_composes_to_nfc()
    {
        string decomposed = "Vie\u0302\u0323t";
        Assert.Equal("Việt", OpusMtText.Normalize(decomposed));
    }

    [Fact]
    public void Normalize_of_whitespace_only_is_empty()
    {
        Assert.Equal(string.Empty, OpusMtText.Normalize(" \0\t\r\n "));
    }

    [Fact]
    public void Segment_keeps_short_input_as_one_segment()
    {
        Assert.Equal(["Hello there. How are you?"], OpusMtText.Segment("Hello there. How are you?", maxSegmentChars: 400, maxSegments: 32));
    }

    [Fact]
    public void Segment_splits_at_sentence_ends_when_text_exceeds_the_segment_limit()
    {
        string text = "The first sentence is here. The second one follows! Is this the third?";
        IReadOnlyList<string> segments = OpusMtText.Segment(text, maxSegmentChars: 30, maxSegments: 32);
        Assert.Equal(["The first sentence is here.", "The second one follows!", "Is this the third?"], segments);
    }

    [Fact]
    public void Segment_splits_cjk_sentences_without_spaces()
    {
        IReadOnlyList<string> segments = OpusMtText.Segment("今日は晴れです。明日は雨です。", maxSegmentChars: 8, maxSegments: 32);
        Assert.Equal(["今日は晴れです。", "明日は雨です。"], segments);
    }

    [Fact]
    public void Segment_splits_overlong_sentences_at_whitespace_within_the_limit()
    {
        string sentence = string.Join(' ', Enumerable.Repeat("word", 50));
        IReadOnlyList<string> segments = OpusMtText.Segment(sentence, maxSegmentChars: 40, maxSegments: 32);
        Assert.All(segments, s => Assert.InRange(s.Length, 1, 40));
        Assert.Equal(sentence, string.Join(' ', segments));
    }

    [Fact]
    public void Segment_never_splits_a_surrogate_pair()
    {
        string text = string.Concat(Enumerable.Repeat("😀", 30));
        IReadOnlyList<string> segments = OpusMtText.Segment(text, maxSegmentChars: 7, maxSegments: 64);
        Assert.All(segments, s =>
        {
            Assert.False(char.IsLowSurrogate(s[0]));
            Assert.False(char.IsHighSurrogate(s[^1]));
            Assert.True(s.Length <= 7);
        });
        Assert.Equal(text, string.Concat(segments));
    }

    [Fact]
    public void Segment_merges_many_short_sentences_to_stay_within_the_segment_count()
    {
        string text = string.Join(' ', Enumerable.Range(0, 200).Select(i => $"Go {i}."));
        IReadOnlyList<string> segments = OpusMtText.Segment(text, maxSegmentChars: 100, maxSegments: 32);
        Assert.InRange(segments.Count, 1, 32);
        Assert.All(segments, s => Assert.InRange(s.Length, 1, 100));
        Assert.Equal(text, string.Join(' ', segments));
    }

    [Fact]
    public void Join_uses_spaces_for_latin_targets()
    {
        Assert.Equal("Xin chào. Tạm biệt.", OpusMtText.Join(["Xin chào.", " ", "Tạm biệt."], "vi"));
    }

    [Fact]
    public void Utf8_packing_round_trips_mixed_scripts()
    {
        string[] lines = ["Tiếng Việt có dấu", "日本語の文", "한국어 문장", "emoji 😀 ok", string.Empty];
        byte[] packed = OpusMtText.PackUtf8(lines, out int length);
        Assert.Equal(lines.Sum(l => Encoding.UTF8.GetByteCount(l) + 1), length);
        Assert.Equal(lines, OpusMtText.UnpackUtf8(packed, length, lines.Length));
    }

    [Fact]
    public void Unpack_rejects_missing_terminators()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("abc");
        Assert.Throws<OpusMtException>(() => OpusMtText.UnpackUtf8(bytes, bytes.Length, 1));
    }

    [Theory]
    [InlineData("working with T3 code", "en", "Working with T3 code.", true, null)]
    [InlineData("This is T3 code", "en", "This is T3 code.", true, null)]
    [InlineData("...T3 code", "en", "T3 code.", true, "...")]
    [InlineData("… T3 code", "en", "T3 code.", true, "… ")]
    [InlineData("multi-agent orchestration, and", "en", "Multi-agent orchestration, and.", true, null)]
    [InlineData("iPhone 16 Pro", "en", "iPhone 16 Pro.", true, null)]
    [InlineData("Hello world.", "en", "Hello world.", false, null)]
    [InlineData("Are you ready?", "en", "Are you ready?", false, null)]
    [InlineData("おはようございます", "ja", "おはようございます", false, null)]
    public void Shape_segment_frames_latin_asr_fragments_without_distorting_sentences_or_cjk(
        string input,
        string sourceLanguage,
        string expectedShaped,
        bool expectedAddedPeriod,
        string? expectedEllipsis)
    {
        OpusMtSegmentShape shape = OpusMtText.ShapeSegment(input, sourceLanguage);
        Assert.Equal(expectedShaped, shape.ShapedText);
        Assert.Equal(expectedAddedPeriod, shape.AddedTerminalPeriod);
        Assert.Equal(expectedEllipsis, shape.StrippedLeadingEllipsis);
    }

    [Theory]
    [InlineData("working with T3 code", "Làm việc với T3 code.", "Làm việc với T3 code")]
    [InlineData("...T3 code", "T3 mã.", "...T3 mã")]
    [InlineData("This is T3 code", "Đây là T3.", "Đây là T3")]
    [InlineData("Hello world.", "Xin chào thế giới.", "Xin chào thế giới.")]
    [InlineData("The price is 3.5", "Giá là 3.5.", "Giá là 3.5")]
    [InlineData("Upgrade to 2.0", "Nâng cấp lên 2.0.", "Nâng cấp lên 2.0")]
    [InlineData("Open example.com", "Mở example.com.", "Mở example.com")]
    [InlineData("Visit the U.S", "Thăm U.S.", "Thăm U.S.")]
    [InlineData("Use e.g", "Ví dụ e.g.", "Ví dụ e.g.")]
    [InlineData("Meet at 9 a.m", "Gặp lúc 9 a.m.", "Gặp lúc 9 a.m.")]
    [InlineData("Waiting", "Đang chờ...", "Đang chờ...")]
    public void Restore_shaped_output_strips_only_synthetic_period_and_restores_ellipsis(
        string source,
        string rawOutput,
        string expected)
    {
        OpusMtSegmentShape shape = OpusMtText.ShapeSegment(source, "en");
        Assert.Equal(expected, OpusMtText.RestoreShapedOutput(rawOutput, shape));
    }

    [Theory]
    [InlineData("learning things at scale", "Học mọi thứ ở quy mô", "học mọi thứ ở quy mô")] // real NASA replay join
    [InlineData("went outside of those controls", "Đi bên ngoài", "đi bên ngoài")]
    [InlineData("in one realm", "Ở một lĩnh vực", "ở một lĩnh vực")]
    [InlineData("nasa generates data", "NASA tạo ra dữ liệu", "NASA tạo ra dữ liệu")] // acronym kept
    [InlineData("AI techniques", "Các kỹ thuật AI", "Các kỹ thuật AI")] // source starts with a name
    [InlineData("I think so", "Tôi nghĩ vậy", "tôi nghĩ vậy")]
    [InlineData("so you know", "\"Vì vậy\" bạn biết", "\"vì vậy\" bạn biết")]
    public void Continuation_clause_output_starts_lowercase_only_when_its_source_continued_a_sentence(
        string sourceClause, string output, string expected) =>
        Assert.Equal(expected, OpusMtText.LowercaseContinuation(output, sourceClause));

    [Fact]
    public void SanitizePunctuation_does_not_double_comma_before_mid_sentence_ellipsis()
    {
        Assert.Equal("word, next", OpusMtText.SanitizePunctuation("word, ... next"));
        Assert.Equal("word; next", OpusMtText.SanitizePunctuation("word; ... next"));
    }

    [Theory]
    [InlineData("machine learning. things at scale.", "machine learning, things at scale.")]
    [InlineData("artificial intelligence. because people are here", "artificial intelligence, because people are here")]
    [InlineData("expert logic. if you feed it", "expert logic, if you feed it")]
    [InlineData("Okay. So today we test.", "Okay. So today we test.")]
    [InlineData("Use a cache, e.g. redis", "Use a cache, e.g. redis")]
    [InlineData("we, we need to use those techniques and and more", "we need to use those techniques and more")]
    [InlineData("back to the eighty s and ninety s", "back to the 80s and 90s")]
    [InlineData("I think that that is right.", "I think that that is right.")]
    public void CleanEnglishForTranslation_joins_spurious_lowercase_periods_and_cleans_stutters(string input, string expected)
    {
        string cleaned = OpusMtText.CleanEnglishForTranslation(input);
        Assert.Equal(expected, cleaned);
        Assert.Same(cleaned, OpusMtText.CleanEnglishForTranslation(cleaned));
    }

    [Theory]
    [InlineData("feed data into these neural networks", "cung cấp dữ liệu vào các mạng lưới thần kinh này", "cung cấp dữ liệu vào các mạng nơ-ron này")]
    [InlineData("feed data into these neural networks", "cung cấp dữ liệu vào các mạng thần kinh này", "cung cấp dữ liệu vào các mạng nơ-ron này")]
    [InlineData("see you in the next deep dive", "gặp bạn trong lặn sâu tiếp theo", "gặp bạn trong phân tích sâu tiếp theo")]
    [InlineData("so educate me a little bit", "Hãy dạy con một chút.", "Hãy giải thích cho tôi một chút.")]
    [InlineData("the human nervous system", "hệ mạng thần kinh con người", "hệ mạng thần kinh con người")] // source lacks "neural network"
    [InlineData("scuba diving in the ocean", "lặn sâu dưới biển", "lặn sâu dưới biển")] // source lacks "deep dive"
    public void RepairLiteralCalques_repairs_only_when_both_source_phrase_and_calque_match(string source, string output, string expected) =>
        Assert.Equal(expected, OpusMtText.RepairLiteralCalques(source, output));

    [Fact]
    public void TrySplitLongClauses_leaves_short_text_intact_and_splits_long_run_on_at_clause_or_word_boundaries()
    {
        // Under threshold (<= 140 chars): returns null so clean single sentences are untouched.
        Assert.Null(OpusMtText.TrySplitLongClauses("Look at the profiler trace: ninety percent of the latency spike came from allocating temporary UTF-8 strings inside the hot loop."));

        // Long forced segment (~205 chars) with comma around ~120 chars: prefers clause boundary cleanly.
        const string nasaSeg10 = "But if you go back to the eighty s and in ninety s, we had expert systems where, like you hand coded all of the rules by hand, and like, let's say the machine or software went outside of those controls,";
        string[]? commaParts = OpusMtText.TrySplitLongClauses(nasaSeg10);
        Assert.NotNull(commaParts);
        Assert.Equal(2, commaParts!.Length);
        Assert.EndsWith(",", commaParts[0], StringComparison.Ordinal);
        Assert.All(commaParts, static p => Assert.True(p.Length <= OpusMtText.LongClauseMaxChars + 20, $"Clause too long ({p.Length}): {p}"));
        Assert.Equal(nasaSeg10, string.Join(' ', commaParts));

        // Long unpunctuated forced segment (~200 chars): splits at balanced word boundary without cutting mid-word.
        const string unpunctuated = "and there are many different kinds of systems in modern computing that process vast amounts of scientific telemetry data every single day across multiple distributed clusters using advanced artificial intelligence";
        string[]? wordParts = OpusMtText.TrySplitLongClauses(unpunctuated);
        Assert.NotNull(wordParts);
        Assert.Equal(2, wordParts!.Length);
        Assert.All(wordParts, static p => Assert.InRange(p.Length, 25, OpusMtText.LongClauseMaxChars));
        Assert.Equal(unpunctuated, string.Join(' ', wordParts));

        // Single unbreakable token > threshold is never cut mid-word.
        string unbreakable = new('x', 180);
        Assert.Null(OpusMtText.TrySplitLongClauses(unbreakable));
    }
    [Fact]
    public void TrySplitLongClauses_fixed_seed_sweep_rejoins_losslessly_and_never_cuts_inside_a_word()
    {
        string[] vocabulary =
        [
            "artificial", "intelligence", "we", "had", "expert", "systems,", "where", "you", "hand", "coded", "rules;",
            "machine", "learning", "is", "a", "subset", "of", "transformer", "architectures", "NASA", "telemetry,",
            "and", "the", "software", "went", "outside", "those", "controls", "supercalifragilisticexpialidocious",
        ];
        var random = new Random(424);
        var words = new List<string>(64);
        for (int run = 0; run < 500; run++)
        {
            words.Clear();
            int targetLength = random.Next(OpusMtText.LongClauseSplitThresholdChars - 20, OpusMtTranslatorOptions.DefaultMaxSegmentChars);
            int length = 0;
            while (length < targetLength)
            {
                string word = vocabulary[random.Next(vocabulary.Length)];
                words.Add(word);
                length += word.Length + 1;
            }

            string text = string.Join(' ', words);
            string[]? parts = OpusMtText.TrySplitLongClauses(text);
            if (text.Length <= OpusMtText.LongClauseSplitThresholdChars)
            {
                Assert.Null(parts);
                continue;
            }

            Assert.NotNull(parts);
            Assert.True(parts!.Length >= 2, text);
            Assert.Equal(text, string.Join(' ', parts));
            var wordSet = new HashSet<string>(vocabulary, StringComparer.Ordinal);
            foreach (string part in parts)
            {
                Assert.All(part.Split(' '), w => Assert.Contains(w, wordSet));
            }
        }
    }
}
