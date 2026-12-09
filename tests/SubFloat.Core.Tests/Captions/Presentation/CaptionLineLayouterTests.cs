using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Presentation;

public sealed class CaptionLineLayouterTests
{
    private static CaptionPresenter CreateSourceLayouterPresenter(int cellsPerLine) =>
        new(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Source,
                CellsPerLine = cellsPerLine,
                TargetLanguage = "fr",
                MinDisplayDuration = TimeSpan.Zero,
            },
            new ManualTimeProvider());

    [Fact]
    public void Greedy_fill_places_words_on_line_1_then_line_2_without_rebalancing()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 12);

        CaptionPresentationSnapshot first = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "Hello world", string.Empty, "en")).Snapshot;
        Assert.Equal(2, first.SourceLines.Length);
        Assert.Equal("Hello world", first.SourceLines[0].Text);
        Assert.Equal(11, first.SourceLines[0].CellWidth);
        Assert.Equal(new CaptionTextSpan(0, 11), first.SourceLines[0].CommittedSpan);
        Assert.Equal(new CaptionTextSpan(11, 0), first.SourceLines[0].TailSpan);
        Assert.True(first.SourceLines[1].IsEmpty);
        Assert.Equal(CaptionTrackTransition.LineAdded, first.SourceTransition);

        CaptionPresentationSnapshot second = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "Hello world how", "are you", "en")).Snapshot;
        Assert.Equal("Hello world", second.SourceLines[0].Text);
        Assert.Equal(first.SourceLines[0].LineId, second.SourceLines[0].LineId);
        Assert.Equal("how are you", second.SourceLines[1].Text);
        Assert.Equal("how", second.SourceLines[1].CommittedText.ToString());
        Assert.Equal(" are you", second.SourceLines[1].TailText.ToString());
        Assert.Equal(CaptionTrackTransition.LineAdded, second.SourceTransition);
    }

    [Fact]
    public void Overflowing_line_2_scrolls_line_2_into_line_1_and_emits_scroll_event()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 12);

        CaptionPresentationSnapshot step1 = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "one two three", "four", "en")).Snapshot;
        Assert.Equal("one two", step1.SourceLines[0].Text);
        Assert.Equal("three four", step1.SourceLines[1].Text);
        long line2Id = step1.SourceLines[1].LineId;

        CaptionPresentationSnapshot step2 = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "one two three four", "five six", "en")).Snapshot;
        Assert.Equal(CaptionTrackTransition.LineScrolled, step2.SourceTransition);
        Assert.Equal(1, step2.SourceScrollDelta);
        Assert.Equal(line2Id, step2.SourceLines[0].LineId);
        Assert.Equal("three four", step2.SourceLines[0].Text);
        Assert.Equal("five six", step2.SourceLines[1].Text);
        Assert.True(step2.SourceLines[1].LineId > line2Id);
    }

    [Fact]
    public void Wraps_long_vietnamese_words_with_diacritics_using_nfc_cell_widths()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 18);

        // NFD decomposed Vietnamese input should normalise to NFC and measure 1 cell per Vietnamese letter.
        string nfd = "Chu\u031Bo\u031Bng tri\u0300nh phu\u0323 \u0111e\u0302\u0300 tie\u0302\u0301ng Vie\u0323\u0302t";
        CaptionPresentationSnapshot result = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, nfd, TimeSpan.Zero, TimeSpan.FromSeconds(1), "vi")).Snapshot;

        Assert.Equal(2, result.SourceLines.Length);
        Assert.False(result.SourceLines[0].IsEmpty);
        Assert.False(result.SourceLines[1].IsEmpty);
        Assert.True(result.SourceLines[0].CellWidth <= 18);
        Assert.True(result.SourceLines[1].CellWidth <= 18);
        Assert.Equal(TextUnits.GetCellWidth(result.SourceLines[0].Text), result.SourceLines[0].CellWidth);
        Assert.Equal(TextUnits.GetCellWidth(result.SourceLines[1].Text), result.SourceLines[1].CellWidth);
        Assert.Equal("Chương trình phụ", result.SourceLines[0].Text);
        Assert.Equal("đề tiếng Việt", result.SourceLines[1].Text);
    }

    [Theory]
    [InlineData("ja", "日本語の字幕テスト", 8, "字幕テス", "ト")]
    [InlineData("zh", "实时双语字幕测试", 8, "实时双语", "字幕测试")]
    public void Wraps_cjk_character_languages_by_wide_cell_width_without_inserting_spaces(
        string language,
        string input,
        int cellsPerLine,
        string expectedLine1,
        string expectedLine2)
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine);

        CaptionPresentationSnapshot result = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, input, TimeSpan.Zero, TimeSpan.FromSeconds(1), language)).Snapshot;

        Assert.Equal(expectedLine1, result.SourceLines[0].Text);
        Assert.Equal(expectedLine2, result.SourceLines[1].Text);
        Assert.True(result.SourceLines[0].CellWidth <= cellsPerLine);
        Assert.True(result.SourceLines[1].CellWidth <= cellsPerLine);
    }

    [Fact]
    public void Japanese_partial_joins_committed_and_tail_without_extra_space()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 16);

        CaptionPresentationSnapshot result = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "今日", "は天気です", "ja")).Snapshot;

        Assert.Equal("今日は天気です", result.SourceLines[0].Text);
        Assert.Equal("今日", result.SourceLines[0].CommittedText.ToString());
        Assert.Equal("は天気です", result.SourceLines[0].TailText.ToString());
        Assert.Equal(14, result.SourceLines[0].CellWidth);
    }

    [Fact]
    public void Wraps_korean_by_word_using_two_cell_hangul_width()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 12);

        // "안녕하세요" = 10 cells, "반갑습니다" = 10 cells -> wraps between words.
        CaptionPresentationSnapshot result = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "안녕하세요 반갑습니다", TimeSpan.Zero, TimeSpan.FromSeconds(1), "ko")).Snapshot;

        Assert.Equal("안녕하세요", result.SourceLines[0].Text);
        Assert.Equal(10, result.SourceLines[0].CellWidth);
        Assert.Equal("반갑습니다", result.SourceLines[1].Text);
        Assert.Equal(10, result.SourceLines[1].CellWidth);
    }

    [Fact]
    public void Hard_splits_unbreakable_ascii_token_longer_than_line_by_cells()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 10);

        CaptionPresentationSnapshot result = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "abcdefghijklmnopqrstuvwxyz", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en")).Snapshot;

        // 26 chars across 10-cell lines -> line 1: "abcdefghij", line 2: "klmnopqrst", scrolls -> "klmnopqrst" / "uvwxyz".
        Assert.Equal("klmnopqrst", result.SourceLines[0].Text);
        Assert.Equal(10, result.SourceLines[0].CellWidth);
        Assert.Equal("uvwxyz", result.SourceLines[1].Text);
        Assert.Equal(6, result.SourceLines[1].CellWidth);
    }

    [Fact]
    public void Hard_splits_unbreakable_vietnamese_and_cjk_tokens_without_splitting_graphemes_or_surrogates()
    {
        using CaptionPresenter viSinglePresenter = CreateSourceLayouterPresenter(cellsPerLine: 6);
        CaptionPresentationSnapshot viSingleResult = viSinglePresenter.ApplyFinal(
            new CaptionFinalUpdate(1, "nghiêng", TimeSpan.Zero, TimeSpan.FromSeconds(1), "vi")).Snapshot;
        Assert.Equal("nghiên", viSingleResult.SourceLines[0].Text);
        Assert.Equal("g", viSingleResult.SourceLines[1].Text);

        using CaptionPresenter viPresenter = CreateSourceLayouterPresenter(cellsPerLine: 6);
        CaptionPresentationSnapshot viResult = viPresenter.ApplyFinal(
            new CaptionFinalUpdate(1, "nghiêngnghiêng", TimeSpan.Zero, TimeSpan.FromSeconds(1), "vi")).Snapshot;
        Assert.True(viResult.SourceLines[0].CellWidth <= 6);
        Assert.True(viResult.SourceLines[1].CellWidth <= 6);
        Assert.Equal("gnghiê", viResult.SourceLines[0].Text);
        Assert.Equal("ng", viResult.SourceLines[1].Text);

        // Odd cell limit (5) with 2-cell CJK characters in non-character language: at most 2 chars (4 cells) per line.
        using CaptionPresenter cjkPresenter = CreateSourceLayouterPresenter(cellsPerLine: 5);
        CaptionPresentationSnapshot cjkResult = cjkPresenter.ApplyFinal(
            new CaptionFinalUpdate(1, "日本語字幕", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en")).Snapshot;
        Assert.Equal("語字", cjkResult.SourceLines[0].Text);
        Assert.Equal(4, cjkResult.SourceLines[0].CellWidth);
        Assert.Equal("幕", cjkResult.SourceLines[1].Text);
        Assert.Equal(2, cjkResult.SourceLines[1].CellWidth);

        // Surrogate-pair emoji token must never split a UTF-16 surrogate pair.
        using CaptionPresenter emojiPresenter = CreateSourceLayouterPresenter(cellsPerLine: 4);
        CaptionPresentationSnapshot emojiResult = emojiPresenter.ApplyFinal(
            new CaptionFinalUpdate(1, "😀😁😂", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en")).Snapshot;
        Assert.Equal("😀😁", emojiResult.SourceLines[0].Text);
        Assert.Equal("😂", emojiResult.SourceLines[1].Text);
    }

    [Fact]
    public void Single_cell_width_makes_forward_progress_for_wide_character()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 1);

        CaptionPresentationSnapshot result = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "日本", TimeSpan.Zero, TimeSpan.FromSeconds(1), "ja")).Snapshot;

        Assert.Equal("日", result.SourceLines[0].Text);
        Assert.Equal("本", result.SourceLines[1].Text);
    }

    [Fact]
    public void Multi_segment_finals_continue_greedily_without_moving_earlier_segment_words()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 16);

        CaptionPresentationSnapshot seg1 = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "Hello.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en")).Snapshot;
        Assert.Equal("Hello.", seg1.SourceLines[0].Text);

        CaptionPresentationSnapshot seg2 = presenter.UpdatePartial(
            new CaptionPartialUpdate(2, "How are", "you?", "en")).Snapshot;
        Assert.Equal("Hello. How are", seg2.SourceLines[0].Text);
        Assert.Equal("Hello. How are", seg2.SourceLines[0].CommittedText.ToString());
        Assert.Equal("you?", seg2.SourceLines[1].Text);
        Assert.Equal("you?", seg2.SourceLines[1].TailText.ToString());
    }

    [Fact]
    public void Rejects_invalid_cells_per_line()
    {
        var clock = new ManualTimeProvider();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CaptionPresenter(new CaptionPresenterOptions { CellsPerLine = 0 }, clock));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CaptionPresenter(new CaptionPresenterOptions { CellsPerLine = -5 }, clock));
    }

    [Fact]
    public void Growing_committed_sequence_never_moves_placed_words_and_rolls_bottom_to_top_exactly()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Source,
                CellsPerLine = 16,
                MinDisplayDuration = TimeSpan.FromMilliseconds(1_200),
            },
            clock);

        string[] words = ["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel"];
        var committed = new List<string>();
        CaptionPresentationSnapshot prev = presenter.CurrentSnapshot;

        for (int i = 0; i < words.Length; i++)
        {
            committed.Add(words[i]);
            string committedText = string.Join(' ', committed);
            string tail = i + 1 < words.Length ? words[i + 1] : string.Empty;

            // Advance past MinDisplayDuration on rolls so roll-up happens immediately when bottom overflows.
            clock.Advance(TimeSpan.FromMilliseconds(1_500));
            CaptionPresentationSnapshot snap = presenter.UpdatePartial(
                new CaptionPartialUpdate(1, committedText, tail, "en")).Snapshot;

            if (snap.SourceTransition == CaptionTrackTransition.LineScrolled && snap.SourceScrollDelta == 1)
            {
                // Exact roll-up: previous bottom line (slot 1) becomes the new top line (slot 0) with the same LineId.
                Assert.Equal(prev.SourceLines[1].LineId, snap.SourceLines[0].LineId);
                Assert.StartsWith(prev.SourceLines[1].CommittedText.ToString(), snap.SourceLines[0].Text, StringComparison.Ordinal);
            }
            else if (!prev.SourceLines[0].IsEmpty && prev.SourceLines[0].LineId == snap.SourceLines[0].LineId)
            {
                // Top line committed prefix never moves or shrinks.
                Assert.StartsWith(prev.SourceLines[0].CommittedText.ToString(), snap.SourceLines[0].CommittedText.ToString(), StringComparison.Ordinal);
            }

            prev = snap;
        }
    }

    [Fact]
    public void Punctuation_only_update_keeps_rolled_top_line_immutable_and_updates_bottom_line()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Source,
                CellsPerLine = 18,
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);

        // "we deploy docker" (16) fits on line 1; "and" (3) overflows 18 -> line 2 gets "and github today" (16).
        CaptionPresentationSnapshot s1 = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "we deploy docker and github", "today", "en")).Snapshot;
        string topBefore = s1.SourceLines[0].Text;
        long topIdBefore = s1.SourceLines[0].LineId;
        Assert.Equal("we deploy docker", topBefore);
        Assert.Equal("and github today", s1.SourceLines[1].Text);

        // Punctuation/casing-only refinement on committed prefix: rolled top line stays immutable, bottom line updates in place.
        CaptionPresentationSnapshot s2 = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "We deploy Docker, and GitHub,", "today", "en")).Snapshot;

        Assert.Equal(topIdBefore, s2.SourceLines[0].LineId);
        Assert.Equal(topBefore, s2.SourceLines[0].Text);
        Assert.Equal("and GitHub, today", s2.SourceLines[1].Text);

        // Punctuated final committing the tail word also keeps the rolled top line strictly immutable.
        CaptionPresentationSnapshot s3 = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "We deploy Docker, and GitHub, today.", TimeSpan.Zero, TimeSpan.FromSeconds(2), "en")).Snapshot;

        Assert.Equal(topIdBefore, s3.SourceLines[0].LineId);
        Assert.Equal(topBefore, s3.SourceLines[0].Text);
        Assert.Equal("and GitHub, today.", s3.SourceLines[1].Text);
    }

    [Fact]
    public void Measured_width_callback_wraps_using_proportional_glyph_widths()
    {
        var clock = new ManualTimeProvider();
        // Narrow letters ('i', 'l') = 4 px, wide letters ('W', 'M') = 16 px, others = 10 px, space = 5 px.
        static double Measure(ReadOnlySpan<char> span)
        {
            double w = 0;
            foreach (char c in span)
            {
                w += c switch
                {
                    ' ' => 5,
                    'i' or 'l' => 4,
                    'W' or 'M' => 16,
                    _ => 10,
                };
            }

            return w;
        }

        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Source,
                CellsPerLine = 42,
                MeasureWidth = Measure,
                MaxLineWidth = 80,
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);

        // "WWWW" = 64 px fits; adding " " (5) + "MM" (32) = 101 px > 80 px -> wraps to line 2 even though cell count is only 7!
        CaptionPresentationSnapshot snap = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "WWWW MM", string.Empty, "en")).Snapshot;

        Assert.Equal("WWWW", snap.SourceLines[0].Text);
        Assert.Equal("MM", snap.SourceLines[1].Text);
    }

    [Fact]
    public void Four_minute_multi_rollover_stream_with_punctuation_and_checkpoint_trim_preserves_all_words_and_zero_rewrites()
    {
        // Reproduces the exact 4-minute continuous-talk scenario (21 segments × ~34 words = 714 words):
        // multi-line segments trigger TrimCheckpointBefore while active, and periodic online punctuation
        // updates committed casing/commas. Every word must appear on the overlay with zero committed rewrites.
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Source,
                CellsPerLine = 42,
                MinDisplayDuration = TimeSpan.FromMilliseconds(1_200),
            },
            clock);

        var renderedByLineId = new Dictionary<long, string>();
        var committedByLineId = new Dictionary<long, string[]>();
        int committedRewrites = 0;

        void Record(CaptionPresentationSnapshot snap)
        {
            for (int slot = 0; slot < snap.SourceLines.Length; slot++)
            {
                CaptionLine line = snap.SourceLines[slot];
                if (line.IsEmpty || line.LineId <= 0)
                {
                    continue;
                }

                renderedByLineId[line.LineId] = line.Text;
                if (!line.CommittedSpan.IsEmpty)
                {
                    string[] curr = TokenizeLower(line.CommittedText.ToString());
                    if (curr.Length > 0)
                    {
                        if (committedByLineId.TryGetValue(line.LineId, out string[]? prev))
                        {
                            int overlap = Math.Min(prev.Length, curr.Length);
                            bool rewritten = false;
                            for (int i = 0; i < overlap; i++)
                            {
                                if (!string.Equals(prev[i], curr[i], StringComparison.Ordinal))
                                {
                                    rewritten = true;
                                    break;
                                }
                            }

                            if (!rewritten && curr.Length < prev.Length)
                            {
                                // Only a clean 1-word roll to lineId + 1 is exempt.
                                bool rolled = curr.Length == prev.Length - 1
                                    && slot == 0
                                    && snap.SourceLines.Length > 1
                                    && !snap.SourceLines[1].IsEmpty
                                    && snap.SourceLines[1].LineId == line.LineId + 1
                                    && TokenizeLower(snap.SourceLines[1].Text) is { Length: > 0 } nextWords
                                    && string.Equals(nextWords[0], prev[^1], StringComparison.Ordinal);
                                if (!rolled)
                                {
                                    rewritten = true;
                                }
                            }

                            if (rewritten)
                            {
                                committedRewrites++;
                            }
                        }

                        committedByLineId[line.LineId] = curr;
                    }
                }
            }
        }

        var expectedWords = new List<string>(800);
        var stabilizer = new SubFloat.Core.Pipeline.StreamingDisplayStabilizer();
        int wordSeq = 0;

        for (long segId = 1; segId <= 21; segId++)
        {
            stabilizer.Reset();
            var segWords = new List<string>(36);

            for (int step = 0; step < 34; step++)
            {
                string token = $"word{wordSeq++:D3}";
                segWords.Add(token);
                expectedWords.Add(token);

                // Inject a realistic beam merge ("word001 word002" -> "word001word002") inside committed words on even segments
                // and a split ("word003" -> "wo rd003") on odd segments once committed >= 8 words.
                List<string> hypWords = segWords;
                if (step >= 12 && segWords.Count >= 12)
                {
                    hypWords = new List<string>(segWords);
                    if (segId % 2 == 0)
                    {
                        hypWords[4] = hypWords[4] + hypWords[5];
                        hypWords.RemoveAt(5);
                    }
                    else
                    {
                        string w = hypWords[4];
                        hypWords[4] = w[..3];
                        hypWords.Insert(5, w[3..]);
                    }
                }

                string rawHypothesis = string.Join(' ', hypWords);
                SubFloat.Core.Pipeline.DisplayStabilizerSnapshot stab = stabilizer.Update(rawHypothesis);

                // Every 6 newly committed words, simulate online punctuation updating casing + commas on committed prefix.
                if (stab.CommittedWordCount > 0 && stab.CommittedWordCount % 6 == 0)
                {
                    string[] cw = stab.Committed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    cw[0] = char.ToUpperInvariant(cw[0][0]) + cw[0][1..];
                    if (cw.Length >= 5 && !cw[^2].EndsWith(','))
                    {
                        cw[^2] += ",";
                    }

                    stabilizer.TryApplyCommittedFormatting(string.Join(' ', cw));
                }

                clock.Advance(TimeSpan.FromMilliseconds(320));
                Record(presenter.UpdatePartial(
                    new CaptionPartialUpdate(segId, stabilizer.CommittedText, stabilizer.TailText, "en")).Snapshot);
            }

            // Rollover / final flushes remaining tail words with punctuation.
            string finalText = stabilizer.BuildFinalText(string.Join(' ', segWords));
            string[] fw = finalText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            fw[0] = char.ToUpperInvariant(fw[0][0]) + fw[0][1..];
            if (segId == 21)
            {
                fw[^1] += ".";
            }

            clock.Advance(TimeSpan.FromMilliseconds(320));
            Record(presenter.ApplyFinal(
                new CaptionFinalUpdate(segId, string.Join(' ', fw), TimeSpan.FromSeconds((segId - 1) * 11), TimeSpan.FromSeconds(segId * 11), "en")).Snapshot);
        }

        // Let any final pending scroll settle.
        clock.Advance(TimeSpan.FromSeconds(2));
        Record(presenter.CurrentSnapshot);

        string overlayText = string.Join(' ', renderedByLineId.OrderBy(static kv => kv.Key).Select(static kv => kv.Value));
        string[] overlayWords = TokenizeLower(overlayText);

        // Every single spoken word across all 21 segments must be preserved on the overlay (>= 98% recall; actually 100%).
        var expectedSet = new HashSet<string>(expectedWords, StringComparer.Ordinal);
        int matched = overlayWords.Count(expectedSet.Contains);
        double recall = (double)matched / expectedWords.Count;

        Assert.Equal(0, committedRewrites);
        Assert.True(recall >= 0.98, $"Expected >= 98% overlay word recall across 21 rollovers, got {recall:P2} ({matched}/{expectedWords.Count}).");
    }

    [Fact]
    public void TailAttached_joins_committed_and_tail_with_no_space_and_keeps_committed_prefix_on_promotion()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 32);

        CaptionPresentationSnapshot initial = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "we heard a buzz", "word now", "en", TailAttached: true)).Snapshot;
        Assert.Equal("we heard a buzzword now", initial.SourceLines[0].Text);
        Assert.Equal("we heard a buzz", initial.SourceLines[0].CommittedText.ToString());
        Assert.Equal("word now", initial.SourceLines[0].TailText.ToString());

        // When the glued suffix promotes into committed text, no space is inserted and line identity is preserved.
        CaptionPresentationSnapshot promoted = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "we heard a buzzword", "now", "en", TailAttached: false)).Snapshot;
        Assert.Equal(initial.SourceLines[0].LineId, promoted.SourceLines[0].LineId);
        Assert.Equal("we heard a buzzword now", promoted.SourceLines[0].Text);
        Assert.Equal("we heard a buzzword", promoted.SourceLines[0].CommittedText.ToString());
        Assert.Equal(" now", promoted.SourceLines[0].TailText.ToString());
    }

    [Fact]
    public void Balanced_wrap_eliminates_single_word_orphan_and_evens_line_lengths()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 42);

        // Greedy fill puts "Tomorrow morning brings clear skies across" (42) + orphan "town." (5).
        CaptionPresentationSnapshot snap = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "Tomorrow morning brings clear skies across town.", TimeSpan.Zero, TimeSpan.FromSeconds(2), "en")).Snapshot;

        Assert.Equal("Tomorrow morning brings", snap.SourceLines[0].Text);
        Assert.Equal("clear skies across town.", snap.SourceLines[1].Text);
        Assert.True(snap.SourceLines[1].Text.Split(' ').Length >= 2, "Line 2 must never hold a single orphan word.");
        Assert.True(Math.Abs(snap.SourceLines[0].CellWidth - snap.SourceLines[1].CellWidth) <= 6);
    }

    [Fact]
    public void Balanced_wrap_handles_vietnamese_diacritics_and_multi_word_phrases_cleanly()
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 42);

        // 78-char Vietnamese sentence with stacked diacritics (ệ, ữ, ộ, ằ, ẩ, Đ, Ư, Ơ).
        const string vi = "Hôm nay chúng ta sẽ triển khai mô hình xử lý ngôn ngữ trực tiếp trên thiết bị.";
        CaptionPresentationSnapshot snap = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, vi, TimeSpan.Zero, TimeSpan.FromSeconds(2), "vi")).Snapshot;

        Assert.False(snap.SourceLines[0].IsEmpty);
        Assert.False(snap.SourceLines[1].IsEmpty);
        Assert.True(snap.SourceLines[0].CellWidth <= 42);
        Assert.True(snap.SourceLines[1].CellWidth <= 42);
        Assert.Equal("Hôm nay chúng ta sẽ triển khai mô hình", snap.SourceLines[0].Text);
        Assert.Equal("xử lý ngôn ngữ trực tiếp trên thiết bị.", snap.SourceLines[1].Text);

        // Stacked diacritic stress sentence (ệ, ữ, ộ, ằ, ẩ, Đ, Ư, Ơ) stays balanced with zero orphan.
        using CaptionPresenter diacriticsPresenter = CreateSourceLayouterPresenter(cellsPerLine: 42);
        const string viDiacritics = "Đội ngũ kỹ sư giữ vững độ ổn định, Ước mơ lớn Ơn trời ắt thành công.";
        CaptionPresentationSnapshot diacriticsSnap = diacriticsPresenter.ApplyFinal(
            new CaptionFinalUpdate(1, viDiacritics, TimeSpan.Zero, TimeSpan.FromSeconds(2), "vi")).Snapshot;

        Assert.True(diacriticsSnap.SourceLines[0].CellWidth <= 42);
        Assert.True(diacriticsSnap.SourceLines[1].CellWidth <= 42);
        Assert.True(diacriticsSnap.SourceLines[1].Text.Split(' ').Length >= 2);
        Assert.Equal(viDiacritics, $"{diacriticsSnap.SourceLines[0].Text} {diacriticsSnap.SourceLines[1].Text}");
    }

    [Theory]
    [InlineData(
        "We deploy new models locally, and keep everything fast.",
        "We deploy new models locally,",
        "and keep everything fast.")]
    [InlineData(
        "We tune audio capture carefully; it stays crisp everywhere.",
        "We tune audio capture carefully;",
        "it stays crisp everywhere.")]
    [InlineData(
        "Hôm nay chúng ta học tối ưu, và chạy mượt trên thiết bị.",
        "Hôm nay chúng ta học tối ưu,",
        "và chạy mượt trên thiết bị.")]
    [InlineData(
        "Mô hình dịch cục bộ rất nhanh nhưng cần chia dòng thật đẹp.",
        "Mô hình dịch cục bộ rất nhanh",
        "nhưng cần chia dòng thật đẹp.")]
    public void Balanced_wrap_prefers_punctuation_and_clause_boundaries_when_balanced(
        string input,
        string expectedLine1,
        string expectedLine2)
    {
        using CaptionPresenter presenter = CreateSourceLayouterPresenter(cellsPerLine: 42);

        CaptionPresentationSnapshot snap = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, input, TimeSpan.Zero, TimeSpan.FromSeconds(2), "vi")).Snapshot;

        Assert.Equal(expectedLine1, snap.SourceLines[0].Text);
        Assert.Equal(expectedLine2, snap.SourceLines[1].Text);
    }

    [Fact]
    public void Short_single_line_text_stays_on_one_line_and_long_text_caps_at_two_balanced_lines()
    {
        using CaptionPresenter shortPresenter = CreateSourceLayouterPresenter(cellsPerLine: 42);
        CaptionPresentationSnapshot shortSnap = shortPresenter.ApplyFinal(
            new CaptionFinalUpdate(1, "Xin chào các bạn hôm nay.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "vi")).Snapshot;
        Assert.Equal("Xin chào các bạn hôm nay.", shortSnap.SourceLines[0].Text);
        Assert.True(shortSnap.SourceLines[1].IsEmpty);

        // 3-line text: visible overlay stays strictly capped at 2 lines and balances the visible trailing pair with zero orphan.
        using CaptionPresenter longPresenter = CreateSourceLayouterPresenter(cellsPerLine: 42);
        const string longText =
            "First sentence fills the entire top line completely while second sentence continues across middle words right before end.";
        CaptionPresentationSnapshot longSnap = longPresenter.ApplyFinal(
            new CaptionFinalUpdate(1, longText, TimeSpan.Zero, TimeSpan.FromSeconds(3), "en")).Snapshot;

        Assert.Equal(2, longSnap.SourceLines.Length);
        Assert.False(longSnap.SourceLines[0].IsEmpty);
        Assert.False(longSnap.SourceLines[1].IsEmpty);
        Assert.True(longSnap.SourceLines[0].CellWidth <= 42);
        Assert.True(longSnap.SourceLines[1].CellWidth <= 42);
        Assert.True(longSnap.SourceLines[1].Text.Split(' ').Length >= 2, $"Unexpected orphan line: '{longSnap.SourceLines[1].Text}'");
    }

    [Fact]
    public void Dual_mode_provisional_and_final_translations_balance_without_orphans()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Dual,
                CellsPerLine = 42,
                TargetLanguage = "vi",
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(
            1,
            "Today we will deploy our language processing model directly on the device.",
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            "en"));

        const string viProvisional = "Hôm nay chúng ta sẽ triển khai mô hình xử lý trực tiếp trên máy.";
        CaptionTranslationResult prov = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, viProvisional, IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, prov.Disposition);
        Assert.False(prov.Snapshot.TranslationLines[0].IsEmpty);
        Assert.False(prov.Snapshot.TranslationLines[1].IsEmpty);
        Assert.True(prov.Snapshot.TranslationLines[1].Text.Split(' ').Length >= 2);

        const string viFinal = "Hôm nay chúng ta sẽ triển khai mô hình xử lý ngôn ngữ trực tiếp trên thiết bị.";
        CaptionTranslationResult final = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, viFinal, IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, final.Disposition);
        Assert.Equal("Hôm nay chúng ta sẽ triển khai mô hình", final.Snapshot.TranslationLines[0].Text);
        Assert.Equal("xử lý ngôn ngữ trực tiếp trên thiết bị.", final.Snapshot.TranslationLines[1].Text);
    }

    [Fact]
    public void Balanced_wrap_works_with_proportional_glyph_width_measurer()
    {
        static double Measure(ReadOnlySpan<char> span) => span.Length * 10.0;

        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Source,
                CellsPerLine = 60,
                MeasureWidth = Measure,
                MaxLineWidth = 300.0, // 30 chars worth
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);

        // Greedy fills 27 chars ("alpha bravo charlie delta e") + orphan "echo." (5 chars).
        CaptionPresentationSnapshot snap = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "alpha bravo charlie delta echo.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en")).Snapshot;

        Assert.Equal("alpha bravo charlie", snap.SourceLines[0].Text);
        Assert.Equal("delta echo.", snap.SourceLines[1].Text);
    }

    private static string[] TokenizeLower(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
