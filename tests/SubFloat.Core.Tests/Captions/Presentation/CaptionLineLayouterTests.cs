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
}
