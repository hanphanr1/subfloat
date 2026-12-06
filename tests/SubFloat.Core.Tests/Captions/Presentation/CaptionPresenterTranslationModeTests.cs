using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Presentation;

/// <summary>
/// LC-P0-1 regression: real Windows test, <c>captions.mode = Translation</c>, <c>en → vi</c>. Finals were translated
/// 0.5–1.8 s later (history had the Vietnamese) but the overlay stayed empty or showed English only, because the
/// presenter routed a translation to history whenever its segment had scrolled off, or expired from, the source track,
/// which Translation mode never shows. These tests replay the real timing order.
/// </summary>
public sealed class CaptionPresenterTranslationModeTests
{
    private const string Source1 = "Getting started is simple.";
    private const string Translation1 = "Sự khởi đầu đơn giản.";
    private const string LongSource1 = "Getting started is simple, you just open the settings page and pick a model.";
    private const string LongTranslation1 = "Bắt đầu thật đơn giản, bạn chỉ cần mở trang cài đặt và chọn một mô hình.";

    [Fact]
    public void Translation_mode_shows_the_vietnamese_translation_that_arrives_one_second_after_the_final()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Translation, clock);
        var published = Record(presenter);

        presenter.UpdatePartial(new CaptionPartialUpdate(1, string.Empty, "Getting started", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Getting started", " is", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        clock.Advance(TimeSpan.FromSeconds(1));

        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, result.Disposition);
        Assert.Equal(Translation1, Text(presenter.CurrentSnapshot.TranslationLines));
        Assert.Empty(presenter.CurrentSnapshot.SourceLines);
        AssertNoEnglishInTranslationSlots(published);
    }

    [Fact]
    public void Translation_mode_shows_the_translation_while_the_next_utterance_is_already_streaming()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Translation, clock);
        var published = Record(presenter);

        // Continuous speech: the next utterance streams before the translation of the first one returns, so the
        // (hidden) source track scrolls the first segment away.
        presenter.UpdatePartial(new CaptionPartialUpdate(1, string.Empty, "Getting started is simple, you just", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(800));
        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Getting started is simple, you just", " open the settings page and", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(800));
        presenter.ApplyFinal(new CaptionFinalUpdate(1, LongSource1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "en"));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, string.Empty, "Then you press start and the captions", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(700));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, "Then you press start and the captions", " appear right on top of the video you watch", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(700));

        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, LongTranslation1, IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, result.Disposition);
        Assert.Equal(LongTranslation1, Text(presenter.CurrentSnapshot.TranslationLines));
        Assert.All(presenter.CurrentSnapshot.TranslationLines, line => Assert.False(line.IsSourceFallback));
        AssertNoEnglishInTranslationSlots(published);

        // The next utterance's translation continues the same track.
        clock.Advance(TimeSpan.FromMilliseconds(300));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "Then you press start and the captions appear.", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "en"));
        clock.Advance(TimeSpan.FromSeconds(1));
        CaptionTranslationResult next = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "Sau đó bạn bấm bắt đầu và phụ đề xuất hiện.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, next.Disposition);
        Assert.Contains("phụ đề xuất hiện.", Text(presenter.CurrentSnapshot.TranslationLines), StringComparison.Ordinal);
        AssertNoEnglishInTranslationSlots(published);
    }

    [Fact]
    public void Translation_mode_shows_a_translation_that_arrives_after_the_hidden_source_expired()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Translation, clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));

        // A slow CPU translator (SPEC risk 4: finals may trail by 1–3 s) returns after the 2.5 s source expiry.
        clock.Advance(TimeSpan.FromSeconds(3));
        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, result.Disposition);
        Assert.Equal(Translation1, Text(presenter.CurrentSnapshot.TranslationLines));

        // It then expires on its own clock, and the timer is disarmed afterwards.
        clock.Advance(TimeSpan.FromSeconds(2.5));
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public void Translation_mode_routes_a_translation_older_than_the_longest_expiry_to_history_only()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Translation, clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        clock.Advance(TimeSpan.FromSeconds(7.5));

        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, result.Disposition);
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);
    }

    [Fact]
    public void Translation_mode_replaces_the_source_only_fallback_with_the_translation()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Translation, clock);

        // An earlier final failed to translate: the overlay shows the source as a marked fallback meanwhile.
        presenter.SetStatus(CaptionOverlayStatus.TranslationUnavailable, "Timeout");
        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        Assert.Equal(Source1, Text(presenter.CurrentSnapshot.TranslationLines));
        Assert.True(presenter.CurrentSnapshot.TranslationLines[0].IsSourceFallback);

        presenter.UpdatePartial(new CaptionPartialUpdate(2, string.Empty, "Then you press start and the captions appear right on top", "en"));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, "Then you press start and the captions appear right on top", " of the video you are watching now", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(300));

        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));
        presenter.SetStatus(CaptionOverlayStatus.Listening);

        Assert.Equal(CaptionTranslationDisposition.Displayed, result.Disposition);
        Assert.Equal(Translation1, Text(presenter.CurrentSnapshot.TranslationLines));
        Assert.All(presenter.CurrentSnapshot.TranslationLines, line => Assert.False(line.IsSourceFallback));
    }

    [Fact]
    public void Dual_mode_shows_source_and_translation_for_the_real_world_sequence()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Dual, clock);

        presenter.UpdatePartial(new CaptionPartialUpdate(1, string.Empty, "Getting started", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        clock.Advance(TimeSpan.FromMilliseconds(300));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, string.Empty, "So", "en"));
        clock.Advance(TimeSpan.FromMilliseconds(700));

        CaptionTranslationResult result = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, result.Disposition);
        Assert.Contains(Source1, Text(presenter.CurrentSnapshot.SourceLines), StringComparison.Ordinal);
        Assert.Equal(Translation1, Text(presenter.CurrentSnapshot.TranslationLines));
    }

    [Fact]
    public void Source_mode_shows_only_the_english_source()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Source, clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        clock.Advance(TimeSpan.FromSeconds(1));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));

        Assert.Equal(Source1, Text(presenter.CurrentSnapshot.SourceLines));
        Assert.Empty(presenter.CurrentSnapshot.TranslationLines);
    }

    [Fact]
    public void Live_mode_switches_keep_the_vietnamese_translation()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Source, clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        clock.Advance(TimeSpan.FromSeconds(1));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));

        CaptionPresentationSnapshot translation = presenter.SetMode(CaptionMode.Translation);
        Assert.Equal(CaptionMode.Translation, translation.Mode);
        Assert.Equal(Translation1, Text(translation.TranslationLines));
        Assert.Empty(translation.SourceLines);

        CaptionPresentationSnapshot dual = presenter.SetMode(CaptionMode.Dual);
        Assert.Equal(Source1, Text(dual.SourceLines));
        Assert.Equal(Translation1, Text(dual.TranslationLines));

        // Switching to Translation while the next translation is pending, then receiving it after a scroll.
        presenter.SetMode(CaptionMode.Translation);
        presenter.ApplyFinal(new CaptionFinalUpdate(2, LongSource1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "en"));
        clock.Advance(TimeSpan.FromSeconds(1.3));
        presenter.UpdatePartial(new CaptionPartialUpdate(3, "Then you press start and the captions", " appear right on top of the video", "en"));
        clock.Advance(TimeSpan.FromSeconds(0.5));
        CaptionTranslationResult second = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, LongTranslation1, IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, second.Disposition);
        Assert.Contains("Bắt đầu", Text(presenter.CurrentSnapshot.TranslationLines), StringComparison.Ordinal);

        // Its third line scrolls in once the first one had its 1.2 s minimum display.
        clock.Advance(TimeSpan.FromSeconds(1.3));
        Assert.Contains("chọn một mô hình.", Text(presenter.CurrentSnapshot.TranslationLines), StringComparison.Ordinal);
    }

    private static CaptionPresenter Create(CaptionMode mode, ManualTimeProvider clock)
    {
        var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 42, TargetLanguage = "vi" }, clock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);
        return presenter;
    }

    private static List<CaptionPresentationSnapshot> Record(CaptionPresenter presenter)
    {
        var published = new List<CaptionPresentationSnapshot>();
        presenter.SnapshotChanged += (_, snapshot) => published.Add(snapshot);
        return published;
    }

    private static string Text(System.Collections.Immutable.ImmutableArray<CaptionLine> lines) =>
        string.Join(" ", lines.Where(line => !line.IsEmpty).Select(line => line.Text));

    /// <summary>English must never sit in a translation slot unless it is the marked "translation unavailable" fallback.</summary>
    private static void AssertNoEnglishInTranslationSlots(List<CaptionPresentationSnapshot> published)
    {
        foreach (CaptionPresentationSnapshot snapshot in published)
        {
            foreach (CaptionLine line in snapshot.TranslationLines)
            {
                Assert.False(line.IsSourceFallback, "no translation-unavailable fallback without that status");
                Assert.DoesNotContain("Getting", line.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("Then you", line.Text, StringComparison.Ordinal);
            }
        }
    }
}
