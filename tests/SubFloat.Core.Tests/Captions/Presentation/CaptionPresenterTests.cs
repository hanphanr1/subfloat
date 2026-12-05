using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Presentation;

public sealed class CaptionPresenterTests
{
    [Theory]
    [InlineData(CaptionMode.Source, 2, 0)]
    [InlineData(CaptionMode.Translation, 0, 2)]
    [InlineData(CaptionMode.Dual, 2, 2)]
    public void Slot_count_is_constant_per_mode_across_lifecycle(
        CaptionMode mode,
        int expectedSourceSlots,
        int expectedTranslationSlots)
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 20, TargetLanguage = "vi" },
            clock);

        AssertSlotCounts(presenter.CurrentSnapshot, expectedSourceSlots, expectedTranslationSlots);

        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Hello", "world", "en"));
        AssertSlotCounts(presenter.CurrentSnapshot, expectedSourceSlots, expectedTranslationSlots);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello world from live stream", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        AssertSlotCounts(presenter.CurrentSnapshot, expectedSourceSlots, expectedTranslationSlots);

        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Xin chào thế giới từ buổi phát trực tiếp", IsFinal: true));
        AssertSlotCounts(presenter.CurrentSnapshot, expectedSourceSlots, expectedTranslationSlots);

        clock.Advance(TimeSpan.FromSeconds(10));
        AssertSlotCounts(presenter.CurrentSnapshot, expectedSourceSlots, expectedTranslationSlots);
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);
    }

    [Fact]
    public void Mode_switch_keeps_current_source_and_translation_text()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Good evening everyone", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Chào buổi tối mọi người", IsFinal: true));

        CaptionPresentationSnapshot sourceOnly = presenter.SetMode(CaptionMode.Source);
        Assert.Equal(2, sourceOnly.SourceLines.Length);
        Assert.Empty(sourceOnly.TranslationLines);
        Assert.Equal("Good evening everyone", sourceOnly.SourceLines[0].Text);

        CaptionPresentationSnapshot translationOnly = presenter.SetMode(CaptionMode.Translation);
        Assert.Empty(translationOnly.SourceLines);
        Assert.Equal(2, translationOnly.TranslationLines.Length);
        Assert.Equal("Chào buổi tối mọi người", translationOnly.TranslationLines[0].Text);

        CaptionPresentationSnapshot dualAgain = presenter.SetMode(CaptionMode.Dual);
        Assert.Equal(2, dualAgain.SourceLines.Length);
        Assert.Equal(2, dualAgain.TranslationLines.Length);
        Assert.Equal("Good evening everyone", dualAgain.SourceLines[0].Text);
        Assert.Equal("Chào buổi tối mọi người", dualAgain.TranslationLines[0].Text);
    }

    [Theory]
    [InlineData(5, 2_500)]
    [InlineData(41, 2_500)]
    [InlineData(50, 3_000)]
    [InlineData(100, 6_000)]
    [InlineData(150, 7_000)]
    public void Expiry_honours_clamp_formula_with_injected_clock(int charCount, int expectedExpiryMs)
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 200, TargetLanguage = "vi" },
            clock);

        string text = new('a', charCount);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, text, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));

        Assert.True(presenter.CurrentSnapshot.HasVisibleText);

        clock.Advance(TimeSpan.FromMilliseconds(expectedExpiryMs - 1));
        Assert.True(presenter.CurrentSnapshot.HasVisibleText);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);
        Assert.Equal(CaptionTrackTransition.Expired, presenter.CurrentSnapshot.SourceTransition);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public void Duplicate_update_does_not_extend_expiry_deadline()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Hello", string.Empty, "en"));
        DateTimeOffset? initialExpiry = presenter.CurrentSnapshot.ExpiresAtUtc;

        clock.Advance(TimeSpan.FromSeconds(2));
        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Hello", string.Empty, "en"));

        Assert.Equal(initialExpiry, presenter.CurrentSnapshot.ExpiresAtUtc);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);
    }

    [Fact]
    public void Minimum_display_holds_rapid_scroll_until_1_2_seconds_elapsed()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 10, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "alpha beta", TimeSpan.Zero, TimeSpan.FromMilliseconds(300), "en"));
        Assert.Equal("alpha beta", presenter.CurrentSnapshot.SourceLines[0].Text);

        clock.Advance(TimeSpan.FromMilliseconds(400));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "gamma delta epsilon zeta", TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(700), "en"));

        // Still under 1.2 s: line 1 ("alpha beta") stays visible.
        Assert.Equal("alpha beta", presenter.CurrentSnapshot.SourceLines[0].Text);

        clock.Advance(TimeSpan.FromMilliseconds(799));
        Assert.Equal("alpha beta", presenter.CurrentSnapshot.SourceLines[0].Text);

        // At exactly 1.2 s, the pending scroll commits.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.NotEqual("alpha beta", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal(CaptionTrackTransition.LineScrolled, presenter.CurrentSnapshot.SourceTransition);
        Assert.Contains("epsilon", presenter.CurrentSnapshot.SourceLines[0].Text + " " + presenter.CurrentSnapshot.SourceLines[1].Text);
    }

    [Fact]
    public void Soft_clear_respects_minimum_display_1_2_seconds()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 30, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Short line", TimeSpan.Zero, TimeSpan.FromMilliseconds(200), "en"));
        clock.Advance(TimeSpan.FromMilliseconds(500));

        presenter.RequestClear();
        Assert.True(presenter.CurrentSnapshot.HasVisibleText);

        clock.Advance(TimeSpan.FromMilliseconds(699));
        Assert.True(presenter.CurrentSnapshot.HasVisibleText);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);
        Assert.Equal(CaptionTrackTransition.Cleared, presenter.CurrentSnapshot.SourceTransition);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public void Late_translation_after_source_line_scrolled_away_goes_to_history_only()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 12, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "first line", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        clock.Advance(TimeSpan.FromSeconds(1.5));

        // Segments 2 and 3 scroll segment 1 off screen.
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "second line", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        presenter.ApplyFinal(new CaptionFinalUpdate(3, "third line", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), "en"));

        Assert.DoesNotContain("first", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.DoesNotContain("first", presenter.CurrentSnapshot.SourceLines[1].Text);

        CaptionTranslationResult late = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "dòng đầu tiên", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, late.Disposition);
        Assert.All(late.Snapshot.TranslationLines, line => Assert.True(line.IsEmpty));

        // Segment 3 is visible, so its translation displays normally.
        CaptionTranslationResult live = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(3, "dòng thứ ba", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, live.Disposition);
        Assert.Equal("dòng thứ ba", live.Snapshot.TranslationLines[0].Text);
    }

    [Fact]
    public void Late_translation_after_expiry_goes_to_history_only()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 30, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);

        CaptionTranslationResult late = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin chào", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, late.Disposition);
        Assert.False(late.Snapshot.HasVisibleText);
    }

    [Fact]
    public void Translation_attaches_to_the_right_segment_including_partials_and_out_of_order_delivery()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello.", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "Welcome.", TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), "en"));

        // Partial translation for segment 1 appears as unstable tail.
        CaptionTranslationResult partial1 = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin", IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, partial1.Disposition);
        Assert.Equal("Xin", partial1.Snapshot.TranslationLines[0].TailText.ToString());
        Assert.True(partial1.Snapshot.TranslationLines[0].CommittedSpan.IsEmpty);

        // Segment 2 arrives before segment 1 finalises.
        CaptionTranslationResult final2 = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "Chào mừng.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, final2.Disposition);

        // Segment 1 finalises and updates segment 1 without losing segment 2.
        CaptionTranslationResult final1 = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin chào.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, final1.Disposition);
        Assert.Equal("Xin chào. Chào mừng.", final1.Snapshot.TranslationLines[0].Text);
        Assert.True(final1.Snapshot.TranslationLines[0].TailSpan.IsEmpty);
    }

    [Theory]
    [InlineData("vi", "vi")]
    [InlineData("vi-VN", "vi")]
    [InlineData("EN", "en-US")]
    public void Same_source_and_target_language_renders_source_only_and_skips_translation(
        string sourceLanguage,
        string targetLanguage)
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = targetLanguage },
            clock);

        CaptionSourceUpdateResult sourceResult = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "Xin chào các bạn", TimeSpan.Zero, TimeSpan.FromSeconds(1), sourceLanguage));

        Assert.False(sourceResult.RequiresTranslation);
        Assert.True(sourceResult.Snapshot.IsSameLanguageActive);
        Assert.Equal("Xin chào các bạn", sourceResult.Snapshot.SourceLines[0].Text);
        Assert.Equal(2, sourceResult.Snapshot.TranslationLines.Length);
        Assert.All(sourceResult.Snapshot.TranslationLines, line => Assert.True(line.IsEmpty));

        CaptionTranslationResult ignored = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Should not display", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.SkippedSameLanguage, ignored.Disposition);
        Assert.All(ignored.Snapshot.TranslationLines, line => Assert.True(line.IsEmpty));

        // Switching to Translation mode renders source as fallback in the 2 constant slots so screen is not blank.
        CaptionPresentationSnapshot translationMode = presenter.SetMode(CaptionMode.Translation);
        Assert.Empty(translationMode.SourceLines);
        Assert.Equal(2, translationMode.TranslationLines.Length);
        Assert.Equal("Xin chào các bạn", translationMode.TranslationLines[0].Text);
        Assert.True(translationMode.TranslationLines[0].IsSourceFallback);
    }

    [Fact]
    public void Auto_or_unknown_source_language_does_not_trigger_same_language_skip()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        CaptionSourceUpdateResult autoResult = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "Hello", string.Empty, "auto"));
        Assert.True(autoResult.RequiresTranslation);
        Assert.False(autoResult.Snapshot.IsSameLanguageActive);

        CaptionSourceUpdateResult nullResult = presenter.UpdatePartial(
            new CaptionPartialUpdate(1, "Hello", "world", null));
        Assert.True(nullResult.RequiresTranslation);
        Assert.False(nullResult.Snapshot.IsSameLanguageActive);
    }

    [Fact]
    public void Status_pill_follows_spec_including_three_second_silence_pill()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        CaptionPresentationSnapshot loading = presenter.SetStatus(CaptionOverlayStatus.LoadingModel);
        Assert.Equal(CaptionPillKind.LoadingModel, loading.Pill.Kind);
        Assert.True(loading.Pill.IsVisible);
        Assert.True(loading.IsOverlayVisible);

        CaptionPresentationSnapshot paused = presenter.SetStatus(CaptionOverlayStatus.Paused);
        Assert.Equal(CaptionPillKind.Paused, paused.Pill.Kind);
        Assert.True(paused.Pill.IsVisible);
        Assert.Equal(0, clock.ActiveTimers);

        CaptionPresentationSnapshot silence = presenter.SetStatus(CaptionOverlayStatus.Silence);
        Assert.Equal(CaptionPillKind.Listening, silence.Pill.Kind);
        Assert.True(silence.Pill.IsVisible);

        clock.Advance(TimeSpan.FromMilliseconds(2_999));
        Assert.True(presenter.CurrentSnapshot.Pill.IsVisible);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(presenter.CurrentSnapshot.Pill.IsVisible);
        Assert.Equal(CaptionPillKind.None, presenter.CurrentSnapshot.Pill.Kind);
        Assert.Equal(0, clock.ActiveTimers);

        CaptionPresentationSnapshot error = presenter.SetStatus(CaptionOverlayStatus.Error, "audio_no_device");
        Assert.Equal(CaptionPillKind.Error, error.Pill.Kind);
        Assert.True(error.Pill.IsVisible);
        Assert.Equal("audio_no_device", error.Pill.ReasonCode);

        CaptionPresentationSnapshot hidden = presenter.SetStatus(CaptionOverlayStatus.Hidden);
        Assert.False(hidden.IsOverlayVisible);
        Assert.False(hidden.Pill.IsVisible);
    }

    [Fact]
    public void Snapshots_are_immutable_and_events_fire_outside_lock()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        CaptionPresentationSnapshot? captured = null;
        bool reentered = false;
        presenter.SnapshotChanged += (_, snapshot) =>
        {
            captured = snapshot;
            if (!reentered)
            {
                reentered = true;
                // Re-entering presenter inside event handler must never deadlock.
                _ = presenter.CurrentSnapshot;
            }
        };

        CaptionPresentationSnapshot first = presenter.ApplyFinal(
            new CaptionFinalUpdate(1, "First utterance", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en")).Snapshot;

        Assert.True(reentered);
        Assert.Same(first, captured);

        CaptionPresentationSnapshot second = presenter.ApplyFinal(
            new CaptionFinalUpdate(2, "Second utterance", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en")).Snapshot;

        // First snapshot must remain completely unchanged.
        Assert.Equal("First utterance", first.SourceLines[0].Text);
        Assert.NotEqual(first.SequenceNumber, second.SequenceNumber);
        Assert.Contains("Second utterance", second.SourceLines[0].Text);
    }

    [Fact]
    public void Dispose_stops_timers_and_is_idempotent()
    {
        var clock = new ManualTimeProvider();
        var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Active caption", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        Assert.True(clock.ActiveTimers > 0);

        presenter.Dispose();
        presenter.Dispose();

        Assert.Equal(0, clock.ActiveTimers);
        clock.Advance(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Resize_re_layouts_visible_segments_without_resurrecting_scrolled_off_segments()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 12, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "oldest line", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "second line", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        presenter.ApplyFinal(new CaptionFinalUpdate(3, "third line", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), "en"));

        // Widening the overlay must not bring back segment 1, which already scrolled away.
        CaptionPresentationSnapshot resized = presenter.SetCellsPerLine(60);
        Assert.DoesNotContain("oldest", resized.SourceLines[0].Text);
        Assert.DoesNotContain("oldest", resized.SourceLines[1].Text);
        Assert.Contains("second line", resized.SourceLines[0].Text);
        Assert.Contains("third line", resized.SourceLines[0].Text);
    }

    [Fact]
    public void Same_language_segment_scrolling_off_foreign_segment_clears_stale_translation()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 16, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "English line one", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Dòng tiếng Anh", IsFinal: true));
        Assert.Equal("Dòng tiếng Anh", presenter.CurrentSnapshot.TranslationLines[0].Text);

        clock.Advance(TimeSpan.FromSeconds(1.5));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "Bây giờ nói tiếng Việt nhé", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2.5), "vi"));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        presenter.ApplyFinal(new CaptionFinalUpdate(3, "Tiếp tục nói tiếng Việt luôn", TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(4), "vi"));

        Assert.True(presenter.CurrentSnapshot.IsSameLanguageActive);
        Assert.All(presenter.CurrentSnapshot.TranslationLines, line => Assert.True(line.IsEmpty));
    }

    [Fact]
    public void Translation_unavailable_in_translation_mode_falls_back_to_source_with_badge()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Translation, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        presenter.SetStatus(CaptionOverlayStatus.TranslationUnavailable, "model_missing");
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Source fallback line", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));

        CaptionPresentationSnapshot snapshot = presenter.CurrentSnapshot;
        Assert.Empty(snapshot.SourceLines);
        Assert.Equal(2, snapshot.TranslationLines.Length);
        Assert.Equal("Source fallback line", snapshot.TranslationLines[0].Text);
        Assert.True(snapshot.TranslationLines[0].IsSourceFallback);
        Assert.Equal(CaptionPillKind.TranslationUnavailable, snapshot.Pill.Kind);
        Assert.True(snapshot.Pill.IsVisible);
        Assert.Equal("model_missing", snapshot.Pill.ReasonCode);
    }

    private static void AssertSlotCounts(
        CaptionPresentationSnapshot snapshot,
        int expectedSourceSlots,
        int expectedTranslationSlots)
    {
        Assert.Equal(expectedSourceSlots, snapshot.SourceLines.Length);
        Assert.Equal(expectedTranslationSlots, snapshot.TranslationLines.Length);
        Assert.Equal(expectedSourceSlots + expectedTranslationSlots, snapshot.TotalSlotCount);
    }
}
