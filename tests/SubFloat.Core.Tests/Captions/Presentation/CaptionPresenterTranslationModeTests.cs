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

    /// <summary>
    /// Acceptance 7: a source partial without translation for 600 ms is shown dimmed on the translation track, then
    /// replaced in place by the first prefix translation, with no empty snapshot in between.
    /// </summary>
    [Fact]
    public void Translation_mode_shows_the_live_source_tail_until_the_first_translation_replaces_it_in_place()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Translation, clock);
        var published = Record(presenter);

        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Getting started", " is", "en"));
        Assert.All(presenter.CurrentSnapshot.TranslationLines, static line => Assert.True(line.IsEmpty));

        clock.Advance(TimeSpan.FromMilliseconds(599));
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);
        Assert.Equal(1, clock.ActiveTimers);

        // At 600 ms the presenter's own deadline shows the dimmed source, without waiting for another update.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaptionPresentationSnapshot tail = presenter.CurrentSnapshot;
        Assert.Equal("Getting started is", Text(tail.TranslationLines));
        Assert.All(tail.TranslationLines.Where(static line => !line.IsEmpty), static line => Assert.True(line.IsSourceFallback));
        Assert.Empty(tail.SourceLines);

        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Getting started is", " simple", "en"));
        Assert.Equal("Getting started is simple", Text(presenter.CurrentSnapshot.TranslationLines));

        CaptionTranslationResult first = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Bắt đầu", IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, first.Disposition);
        Assert.Equal("Bắt đầu", Text(first.Snapshot.TranslationLines));
        Assert.All(first.Snapshot.TranslationLines, static line => Assert.False(line.IsSourceFallback));
        AssertNeverBlankAfterFirstCaption(published);
        AssertNoEnglishInTranslationSlots(published);
    }

    [Fact]
    public void Translation_mode_keeps_the_last_translation_and_adds_the_new_segments_tail_below_it()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Translation, clock);
        var published = Record(presenter);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, Source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, Translation1, IsFinal: true));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, "Then you press", " start", "en"));

        // The fresh translation keeps both lines for its 1.2 s minimum display time first.
        clock.Advance(TimeSpan.FromMilliseconds(900));
        Assert.Equal(Translation1, Text(presenter.CurrentSnapshot.TranslationLines));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        CaptionPresentationSnapshot withTail = presenter.CurrentSnapshot;
        Assert.Equal(Translation1, withTail.TranslationLines[0].Text);
        Assert.False(withTail.TranslationLines[0].IsSourceFallback);
        Assert.Contains("start", withTail.TranslationLines[1].Text, StringComparison.Ordinal);
        Assert.True(withTail.TranslationLines[1].IsSourceFallback);

        presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "Sau đó bạn bấm", IsFinal: false));
        Assert.All(presenter.CurrentSnapshot.TranslationLines, static line => Assert.False(line.IsSourceFallback));
        Assert.Contains("Sau đó bạn bấm", Text(presenter.CurrentSnapshot.TranslationLines), StringComparison.Ordinal);
        AssertNeverBlankAfterFirstCaption(published);
        AssertNoEnglishInTranslationSlots(published);
    }

    [Fact]
    public void Dual_mode_never_shows_the_source_tail_on_the_translation_track()
    {
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = Create(CaptionMode.Dual, clock);

        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Getting started", " is", "en"));
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.All(presenter.CurrentSnapshot.TranslationLines, static line => Assert.True(line.IsEmpty));
        Assert.Equal("Getting started is", Text(presenter.CurrentSnapshot.SourceLines));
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

    /// <summary>English sits in a translation slot only as the marked (dimmed) source fallback or live tail.</summary>
    private static void AssertNoEnglishInTranslationSlots(List<CaptionPresentationSnapshot> published)
    {
        foreach (CaptionPresentationSnapshot snapshot in published)
        {
            foreach (CaptionLine line in snapshot.TranslationLines)
            {
                if (line.IsSourceFallback)
                {
                    continue;
                }

                Assert.DoesNotContain("Getting", line.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("Then you", line.Text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>While speech plays in Translation mode, no snapshot after the first caption is ever blank.</summary>
    private static void AssertNeverBlankAfterFirstCaption(List<CaptionPresentationSnapshot> published)
    {
        bool started = false;
        foreach (CaptionPresentationSnapshot snapshot in published)
        {
            started |= snapshot.HasVisibleText;
            if (started)
            {
                Assert.True(snapshot.HasVisibleText, $"snapshot {snapshot.SequenceNumber} is blank");
            }
        }
    }
}
