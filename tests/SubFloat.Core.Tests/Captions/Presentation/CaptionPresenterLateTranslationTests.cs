using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Presentation;

/// <summary>
/// Late translations in Dual and Translation mode: continuous speech scrolls the source on before translations can
/// arrive, and translations may complete out of order. None may leave a hole or a duplicate on screen.
/// </summary>
public sealed class CaptionPresenterLateTranslationTests
{
    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public void An_older_final_translation_fills_its_line_before_the_newer_provisional_one(CaptionMode mode)
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(mode, clock, cellsPerLine: 80);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "First sentence.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "Second sentence.", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));

        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Câu một đang dịch", IsFinal: false));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, string.Empty, IsFinal: false));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "Câu hai đang dịch", IsFinal: false));
        CaptionTranslationResult late = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Câu một xong.", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, late.Disposition);
        Assert.Equal("Câu một xong. Câu hai đang dịch", Text(presenter.CurrentSnapshot.TranslationLines));

        presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "Câu hai xong.", IsFinal: true));
        Assert.Equal("Câu một xong. Câu hai xong.", Text(presenter.CurrentSnapshot.TranslationLines));
    }

    [Fact]
    public void Dual_mode_shows_a_translation_whose_source_line_already_scrolled_away()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Dual, clock, cellsPerLine: 20);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "One two three four five six", TimeSpan.Zero, TimeSpan.FromSeconds(2), "en"));
        clock.Advance(TimeSpan.FromSeconds(1.3));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, "Seven eight nine ten eleven twelve thirteen", "fourteen", "en"));
        clock.Advance(TimeSpan.FromSeconds(1.3));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, "Seven eight nine ten eleven twelve thirteen fourteen fifteen", "sixteen", "en"));
        Assert.DoesNotContain("One", Text(presenter.CurrentSnapshot.SourceLines), StringComparison.Ordinal);

        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Một hai ba", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, result.Disposition);
        Assert.Contains("Một hai ba", Text(presenter.CurrentSnapshot.TranslationLines), StringComparison.Ordinal);
    }

    [Fact]
    public void Dual_mode_routes_a_translation_beyond_the_recent_segments_to_history_only()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Dual, clock, cellsPerLine: 20);
        for (int id = 1; id <= CaptionPresenter.RecentTranslationSegments + 2; id++)
        {
            presenter.ApplyFinal(new CaptionFinalUpdate(id, $"Sentence number {id} here.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
            clock.Advance(TimeSpan.FromSeconds(1.3));
        }

        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Câu số một.", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, result.Disposition);
    }

    [Fact]
    public void A_provisional_translation_never_replaces_the_final_one_of_its_segment()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Dual, clock, cellsPerLine: 80);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "First sentence.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Câu một xong.", IsFinal: true));

        CaptionTranslationResult late = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Câu một", IsFinal: false));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, late.Disposition);
        Assert.Equal("Câu một xong.", Text(presenter.CurrentSnapshot.TranslationLines));
    }

    [Fact]
    public void A_shorter_refinement_keeps_the_first_slot_and_clears_the_second_without_scrolling()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Dual, clock, cellsPerLine: 20);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "First sentence.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Chúng tôi đang thử một bản dịch dài.", IsFinal: true));
        var before = presenter.CurrentSnapshot.TranslationLines;
        Assert.All(before, line => Assert.False(line.IsEmpty));

        var result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Đang thử bản dịch.", IsFinal: true, IsRefinement: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, result.Disposition);
        var after = presenter.CurrentSnapshot;
        Assert.Equal(before[0].LineId, after.TranslationLines[0].LineId);
        Assert.Equal("Đang thử bản dịch.", after.TranslationLines[0].Text);
        Assert.True(after.TranslationLines[1].IsEmpty);
        Assert.Equal(0, after.TranslationScrollDelta);
    }

    private static CaptionPresenter Create(CaptionMode mode, ManualTimeProvider clock, int cellsPerLine)
    {
        var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = cellsPerLine, TargetLanguage = "vi" }, clock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);
        return presenter;
    }

    private static string Text(System.Collections.Immutable.ImmutableArray<CaptionLine> lines) =>
        string.Join(" ", lines.Where(line => !line.IsEmpty && !line.IsSourceFallback).Select(line => line.Text));
}
