using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Presentation;

public sealed class CaptionLineLayouterTests
{
    [Fact]
    public void Greedy_fill_places_words_on_line_1_then_line_2_without_rebalancing()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 12);

        CaptionLayoutResult first = layouter.ApplyPartial(1, "Hello world", string.Empty, "en");
        Assert.Equal(2, first.Lines.Length);
        Assert.Equal("Hello world", first.Lines[0].Text);
        Assert.Equal(11, first.Lines[0].CellWidth);
        Assert.Equal(new CaptionTextSpan(0, 11), first.Lines[0].CommittedSpan);
        Assert.Equal(new CaptionTextSpan(11, 0), first.Lines[0].TailSpan);
        Assert.True(first.Lines[1].IsEmpty);
        Assert.Equal(CaptionTrackTransition.LineAdded, first.Transition);

        CaptionLayoutResult second = layouter.ApplyPartial(1, "Hello world how", "are you", "en");
        Assert.Equal("Hello world", second.Lines[0].Text);
        Assert.Equal(first.Lines[0].LineId, second.Lines[0].LineId);
        Assert.Equal("how are you", second.Lines[1].Text);
        Assert.Equal("how", second.Lines[1].CommittedText.ToString());
        Assert.Equal(" are you", second.Lines[1].TailText.ToString());
        Assert.Equal(CaptionTrackTransition.LineAdded, second.Transition);
    }

    [Fact]
    public void Overflowing_line_2_scrolls_line_2_into_line_1_and_emits_scroll_event()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 12);

        CaptionLayoutResult step1 = layouter.ApplyPartial(1, "one two three", "four", "en");
        Assert.Equal("one two", step1.Lines[0].Text);
        Assert.Equal("three four", step1.Lines[1].Text);
        long line2Id = step1.Lines[1].LineId;

        CaptionLayoutResult step2 = layouter.ApplyPartial(1, "one two three four", "five six", "en");
        Assert.Equal(CaptionTrackTransition.LineScrolled, step2.Transition);
        Assert.Equal(1, step2.ScrollDelta);
        Assert.Equal(line2Id, step2.Lines[0].LineId);
        Assert.Equal("three four", step2.Lines[0].Text);
        Assert.Equal("five six", step2.Lines[1].Text);
        Assert.True(step2.Lines[1].LineId > line2Id);
    }

    [Fact]
    public void Wraps_long_vietnamese_words_with_diacritics_using_nfc_cell_widths()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 18);

        // NFD decomposed Vietnamese input should normalise to NFC and measure 1 cell per Vietnamese letter.
        string nfd = "Chu\u031Bo\u031Bng tri\u0300nh phu\u0323 \u0111e\u0302\u0300 tie\u0302\u0301ng Vie\u0323\u0302t";
        CaptionLayoutResult result = layouter.ApplyFinal(1, nfd, "vi");

        Assert.Equal(2, result.Lines.Length);
        Assert.False(result.Lines[0].IsEmpty);
        Assert.False(result.Lines[1].IsEmpty);
        Assert.True(result.Lines[0].CellWidth <= 18);
        Assert.True(result.Lines[1].CellWidth <= 18);
        Assert.Equal(TextUnits.GetCellWidth(result.Lines[0].Text), result.Lines[0].CellWidth);
        Assert.Equal(TextUnits.GetCellWidth(result.Lines[1].Text), result.Lines[1].CellWidth);
        Assert.Equal("Chương trình phụ", result.Lines[0].Text);
        Assert.Equal("đề tiếng Việt", result.Lines[1].Text);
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
        using var layouter = new CaptionLineLayouter(cellsPerLine);

        CaptionLayoutResult result = layouter.ApplyFinal(1, input, language);

        Assert.Equal(expectedLine1, result.Lines[0].Text);
        Assert.Equal(expectedLine2, result.Lines[1].Text);
        Assert.True(result.Lines[0].CellWidth <= cellsPerLine);
        Assert.True(result.Lines[1].CellWidth <= cellsPerLine);
    }

    [Fact]
    public void Japanese_partial_joins_committed_and_tail_without_extra_space()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 16);

        CaptionLayoutResult result = layouter.ApplyPartial(1, "今日", "は天気です", "ja");

        Assert.Equal("今日は天気です", result.Lines[0].Text);
        Assert.Equal("今日", result.Lines[0].CommittedText.ToString());
        Assert.Equal("は天気です", result.Lines[0].TailText.ToString());
        Assert.Equal(14, result.Lines[0].CellWidth);
    }

    [Fact]
    public void Wraps_korean_by_word_using_two_cell_hangul_width()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 12);

        // "안녕하세요" = 10 cells, "반갑습니다" = 10 cells -> wraps between words.
        CaptionLayoutResult result = layouter.ApplyFinal(1, "안녕하세요 반갑습니다", "ko");

        Assert.Equal("안녕하세요", result.Lines[0].Text);
        Assert.Equal(10, result.Lines[0].CellWidth);
        Assert.Equal("반갑습니다", result.Lines[1].Text);
        Assert.Equal(10, result.Lines[1].CellWidth);
    }

    [Fact]
    public void Hard_splits_unbreakable_ascii_token_longer_than_line_by_cells()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 10);

        CaptionLayoutResult result = layouter.ApplyFinal(1, "abcdefghijklmnopqrstuvwxyz", "en");

        // 26 chars across 10-cell lines -> line 1: "abcdefghij", line 2: "klmnopqrst", scrolls -> "klmnopqrst" / "uvwxyz".
        Assert.Equal("klmnopqrst", result.Lines[0].Text);
        Assert.Equal(10, result.Lines[0].CellWidth);
        Assert.Equal("uvwxyz", result.Lines[1].Text);
        Assert.Equal(6, result.Lines[1].CellWidth);
    }

    [Fact]
    public void Hard_splits_unbreakable_vietnamese_and_cjk_tokens_without_splitting_graphemes_or_surrogates()
    {
        using var viSingleLayouter = new CaptionLineLayouter(cellsPerLine: 6);
        CaptionLayoutResult viSingleResult = viSingleLayouter.ApplyFinal(1, "nghiêng", "vi");
        Assert.Equal("nghiên", viSingleResult.Lines[0].Text);
        Assert.Equal("g", viSingleResult.Lines[1].Text);

        using var viLayouter = new CaptionLineLayouter(cellsPerLine: 6);
        CaptionLayoutResult viResult = viLayouter.ApplyFinal(1, "nghiêngnghiêng", "vi");
        Assert.True(viResult.Lines[0].CellWidth <= 6);
        Assert.True(viResult.Lines[1].CellWidth <= 6);
        Assert.Equal("gnghiê", viResult.Lines[0].Text);
        Assert.Equal("ng", viResult.Lines[1].Text);

        // Odd cell limit (5) with 2-cell CJK characters in non-character language: at most 2 chars (4 cells) per line.
        using var cjkLayouter = new CaptionLineLayouter(cellsPerLine: 5);
        CaptionLayoutResult cjkResult = cjkLayouter.ApplyFinal(1, "日本語字幕", "en");
        Assert.Equal("語字", cjkResult.Lines[0].Text);
        Assert.Equal(4, cjkResult.Lines[0].CellWidth);
        Assert.Equal("幕", cjkResult.Lines[1].Text);
        Assert.Equal(2, cjkResult.Lines[1].CellWidth);

        // Surrogate-pair emoji token must never split a UTF-16 surrogate pair.
        using var emojiLayouter = new CaptionLineLayouter(cellsPerLine: 4);
        CaptionLayoutResult emojiResult = emojiLayouter.ApplyFinal(1, "😀😁😂", "en");
        Assert.Equal("😀😁", emojiResult.Lines[0].Text);
        Assert.Equal("😂", emojiResult.Lines[1].Text);
    }

    [Fact]
    public void Single_cell_width_makes_forward_progress_for_wide_character()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 1);

        CaptionLayoutResult result = layouter.ApplyFinal(1, "日本", "ja");

        Assert.Equal("日", result.Lines[0].Text);
        Assert.Equal("本", result.Lines[1].Text);
    }

    [Fact]
    public void Multi_segment_finals_continue_greedily_without_moving_earlier_segment_words()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 16);

        CaptionLayoutResult seg1 = layouter.ApplyFinal(1, "Hello.", "en");
        Assert.Equal("Hello.", seg1.Lines[0].Text);

        CaptionLayoutResult seg2 = layouter.ApplyPartial(2, "How are", "you?", "en");
        Assert.Equal("Hello. How are", seg2.Lines[0].Text);
        Assert.Equal("Hello. How are", seg2.Lines[0].CommittedText.ToString());
        Assert.Equal("you?", seg2.Lines[1].Text);
        Assert.Equal("you?", seg2.Lines[1].TailText.ToString());
    }

    [Fact]
    public void Rejects_invalid_constructor_arguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptionLineLayouter(cellsPerLine: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptionLineLayouter(cellsPerLine: -5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptionLineLayouter(cellsPerLine: 20, maxLines: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptionLineLayouter(cellsPerLine: 20, maxLines: 3));
    }
}
