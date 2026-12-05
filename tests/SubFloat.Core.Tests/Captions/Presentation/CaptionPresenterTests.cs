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

        // Still under 1.2 s: line 1 ("alpha beta") stays visible while line 2 ("gamma") fills immediately.
        Assert.Equal("alpha beta", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("gamma", presenter.CurrentSnapshot.SourceLines[1].Text);

        clock.Advance(TimeSpan.FromMilliseconds(799));
        Assert.Equal("alpha beta", presenter.CurrentSnapshot.SourceLines[0].Text);

        // At exactly 1.2 s, slot 0 evicts by 1 line without skipping "gamma" or "delta".
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(CaptionTrackTransition.LineScrolled, presenter.CurrentSnapshot.SourceTransition);
        Assert.Equal(1, presenter.CurrentSnapshot.SourceScrollDelta);
        Assert.Equal("gamma", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("delta", presenter.CurrentSnapshot.SourceLines[1].Text);

        // Advancing through each 1.2 s display hold shows "epsilon" and "zeta" in order.
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal("delta", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("epsilon", presenter.CurrentSnapshot.SourceLines[1].Text);

        clock.Advance(TimeSpan.FromMilliseconds(800));
        Assert.Equal("epsilon", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("zeta", presenter.CurrentSnapshot.SourceLines[1].Text);
    }

    [Fact]
    public void Constructor_requires_non_null_time_provider()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new CaptionPresenter(new CaptionPresenterOptions(), null!));
    }

    [Fact]
    public async Task Concurrent_updates_never_deadlock_and_sequence_filtering_converges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 24, TargetLanguage = "vi" },
            clock);

        var consumerLock = new Lock();
        long lastAppliedSeq = 0;
        CaptionPresentationSnapshot? appliedSnapshot = null;

        presenter.SnapshotChanged += (_, snapshot) =>
        {
            lock (consumerLock)
            {
                if (snapshot.SequenceNumber > lastAppliedSeq)
                {
                    lastAppliedSeq = snapshot.SequenceNumber;
                    appliedSnapshot = snapshot;
                }
            }
        };

        Task[] workers =
        [
            Task.Run(
                () =>
                {
                    for (int i = 1; i <= 150; i++)
                    {
                        presenter.UpdatePartial(new CaptionPartialUpdate(i, $"segment {i}", "tail", "en"));
                        presenter.ApplyFinal(new CaptionFinalUpdate(i, $"segment {i} final", TimeSpan.Zero, TimeSpan.FromMilliseconds(100), "en"));
                    }
                },
                ct),
            Task.Run(
                () =>
                {
                    for (int i = 1; i <= 150; i++)
                    {
                        presenter.UpdateTranslation(new CaptionTranslationUpdate(i, $"bản dịch {i}", IsFinal: true));
                    }
                },
                ct),
            Task.Run(
                () =>
                {
                    CaptionMode[] modes = [CaptionMode.Dual, CaptionMode.Source, CaptionMode.Translation];
                    for (int i = 0; i < 60; i++)
                    {
                        presenter.SetMode(modes[i % modes.Length]);
                        presenter.SetCellsPerLine(20 + (i % 15));
                    }
                },
                ct),
        ];

        await Task.WhenAll(workers);

        CaptionPresentationSnapshot finalSnapshot = presenter.CurrentSnapshot;
        Assert.NotNull(appliedSnapshot);
        Assert.Equal(finalSnapshot.SequenceNumber, lastAppliedSeq);
        Assert.Same(finalSnapshot, appliedSnapshot);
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

    [Fact]
    public void Shorter_partial_after_speculative_scroll_never_blanks_source_or_translation()
    {
        var clock = new ManualTimeProvider();
        using var sourcePresenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Source,
                CellsPerLine = 10,
                TargetLanguage = "vi",
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);

        CaptionPresentationSnapshot expanded = sourcePresenter.UpdatePartial(
            new CaptionPartialUpdate(1, "aaaa", "bbbb cccc dddd eeee", "en")).Snapshot;
        Assert.Equal("cccc dddd", expanded.SourceLines[0].Text);
        Assert.Equal("eeee", expanded.SourceLines[1].Text);

        // Retracting tail to empty after speculative scroll must never blank output.
        CaptionPresentationSnapshot retracted = sourcePresenter.UpdatePartial(
            new CaptionPartialUpdate(1, "aaaa", string.Empty, "en")).Snapshot;
        Assert.True(retracted.HasVisibleText);
        Assert.Equal("aaaa", retracted.SourceLines[0].Text);
        Assert.NotNull(retracted.ExpiresAtUtc);

        CaptionPresentationSnapshot committedOnly = sourcePresenter.UpdatePartial(
            new CaptionPartialUpdate(1, "aaaa bbbb", string.Empty, "en")).Snapshot;
        Assert.True(committedOnly.HasVisibleText);
        Assert.Equal("aaaa bbbb", committedOnly.SourceLines[0].Text);
        Assert.NotNull(committedOnly.ExpiresAtUtc);

        // An empty hypothesis mid-speech keeps the previous visible text until replaced.
        CaptionPresentationSnapshot emptyHypothesis = sourcePresenter.UpdatePartial(
            new CaptionPartialUpdate(1, string.Empty, string.Empty, "en")).Snapshot;
        Assert.True(emptyHypothesis.HasVisibleText);
        Assert.Equal("aaaa bbbb", emptyHypothesis.SourceLines[0].Text);

        // Translation track: shortening a partial translation after a speculative scroll must not blank either.
        using var dualPresenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Dual,
                CellsPerLine = 10,
                TargetLanguage = "vi",
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);

        dualPresenter.ApplyFinal(new CaptionFinalUpdate(1, "hello", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        CaptionTranslationResult longPartial = dualPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "xxxx yyyy zzzz wwww vvvv", IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, longPartial.Disposition);
        Assert.False(longPartial.Snapshot.TranslationLines[0].IsEmpty);

        CaptionTranslationResult shortPartial = dualPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "xin chao", IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, shortPartial.Disposition);
        Assert.Equal("xin chao", shortPartial.Snapshot.TranslationLines[0].Text);
    }

    [Fact]
    public void Late_timer_deadline_during_update_raises_snapshot_changed_for_expiry_and_scroll()
    {
        // Case 1: Expiry due before timer fires, caller invokes UpdateTranslation which returns HistoryOnly.
        var deferredClock = new DeferredTimerTimeProvider();
        using var expiryPresenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 30, TargetLanguage = "vi" },
            deferredClock);

        CaptionPresentationSnapshot? lastEvent = null;
        expiryPresenter.SnapshotChanged += (_, snapshot) => lastEvent = snapshot;

        expiryPresenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        Assert.NotNull(lastEvent);
        Assert.True(lastEvent.HasVisibleText);

        deferredClock.AdvanceWithoutFiringTimers(TimeSpan.FromSeconds(3));
        CaptionTranslationResult late = expiryPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin chào", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, late.Disposition);
        Assert.False(expiryPresenter.CurrentSnapshot.HasVisibleText);
        Assert.NotNull(lastEvent);
        Assert.False(lastEvent.HasVisibleText);
        Assert.Equal(CaptionTrackTransition.Expired, lastEvent.SourceTransition);
        Assert.Equal(expiryPresenter.CurrentSnapshot.SequenceNumber, lastEvent.SequenceNumber);

        deferredClock.FireDueTimers();
        Assert.Equal(0, deferredClock.ActiveTimers);

        // Case 2: Scroll due before timer fires, caller sends a duplicate partial.
        var scrollClock = new DeferredTimerTimeProvider();
        using var scrollPresenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 12, TargetLanguage = "vi" },
            scrollClock);

        CaptionPresentationSnapshot? lastScrollEvent = null;
        scrollPresenter.SnapshotChanged += (_, snapshot) => lastScrollEvent = snapshot;

        scrollPresenter.ApplyFinal(new CaptionFinalUpdate(1, "alpha beta", TimeSpan.Zero, TimeSpan.FromMilliseconds(200), "en"));
        scrollClock.AdvanceWithoutFiringTimers(TimeSpan.FromMilliseconds(100));
        var partial = new CaptionPartialUpdate(2, "gamma delta", "epsilon zeta", "en");
        scrollPresenter.UpdatePartial(partial);

        scrollClock.AdvanceWithoutFiringTimers(TimeSpan.FromMilliseconds(1_150));
        scrollPresenter.UpdatePartial(partial);

        Assert.NotNull(lastScrollEvent);
        Assert.Equal(scrollPresenter.CurrentSnapshot.SequenceNumber, lastScrollEvent.SequenceNumber);
        Assert.Equal(scrollPresenter.CurrentSnapshot.SourceLines, lastScrollEvent.SourceLines);
        Assert.NotEqual("alpha beta", lastScrollEvent.SourceLines[0].Text);
    }

    [Fact]
    public void Out_of_order_translation_does_not_reflow_placed_lines_and_reports_honest_disposition()
    {
        // Multi-line case from review repro: seg 2 occupies multiple lines, then seg 1 arrives out of order.
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 12, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "one", TimeSpan.Zero, TimeSpan.FromMilliseconds(400), "en"));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "two", TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(800), "en"));

        CaptionTranslationResult seg2 = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "xxxx yyyy zzzz wwww vvvv", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, seg2.Disposition);

        clock.Advance(TimeSpan.FromMilliseconds(1_300));
        CaptionLine before0 = presenter.CurrentSnapshot.TranslationLines[0];
        CaptionLine before1 = presenter.CurrentSnapshot.TranslationLines[1];
        Assert.Equal("zzzz wwww", before0.Text);
        Assert.Equal("vvvv", before1.Text);

        CaptionTranslationResult seg1 = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "mot", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, seg1.Disposition);
        Assert.Equal(before0, seg1.Snapshot.TranslationLines[0]);
        Assert.Equal(before1, seg1.Snapshot.TranslationLines[1]);

        // Single-line overflow case: prepending seg 1 would push seg 2 onto line 2 (reflow), so must go to HistoryOnly.
        using var singleLinePresenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 15, TargetLanguage = "vi" },
            clock);

        singleLinePresenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello.", TimeSpan.Zero, TimeSpan.FromMilliseconds(400), "en"));
        singleLinePresenter.ApplyFinal(new CaptionFinalUpdate(2, "Welcome.", TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(800), "en"));
        CaptionTranslationResult placed2 = singleLinePresenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "Chào mừng.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, placed2.Disposition);

        CaptionTranslationResult late1 = singleLinePresenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin chào.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, late1.Disposition);
        Assert.Equal("Chào mừng.", late1.Snapshot.TranslationLines[0].Text);
        Assert.True(late1.Snapshot.TranslationLines[1].IsEmpty);
    }

    [Fact]
    public void Minimum_display_hold_fills_slot_two_without_freezing_or_skipping_lines()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 12, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "one two", TimeSpan.Zero, TimeSpan.FromMilliseconds(200), "en"));
        Assert.Equal("one two", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.True(presenter.CurrentSnapshot.SourceLines[1].IsEmpty);

        // At 100 ms, slot 0 ("one two") is still within 1.2 s hold, but slot 1 must fill immediately.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        presenter.UpdatePartial(new CaptionPartialUpdate(2, "three four five", "six", "en"));
        Assert.Equal("one two", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("three four", presenter.CurrentSnapshot.SourceLines[1].Text);

        // Further partials during the hold must keep slot 0 and slot 1 populated without freezing slot 1 empty.
        for (int i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(200));
            presenter.UpdatePartial(new CaptionPartialUpdate(2, "three four five six seven", $"eight{i}", "en"));
            Assert.Equal("one two", presenter.CurrentSnapshot.SourceLines[0].Text);
            Assert.Equal("three four", presenter.CurrentSnapshot.SourceLines[1].Text);
        }

        // At 1.2 s (100 ms later), slot 0 evicts by 1 line: "three four" moves to slot 0 and is NEVER skipped.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(CaptionTrackTransition.LineScrolled, presenter.CurrentSnapshot.SourceTransition);
        Assert.Equal(1, presenter.CurrentSnapshot.SourceScrollDelta);
        Assert.Equal("three four", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("five six", presenter.CurrentSnapshot.SourceLines[1].Text);

        // "three four" appeared at t=100 ms, so it meets 1.2 s at t=1300 ms (+100 ms).
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(CaptionTrackTransition.LineScrolled, presenter.CurrentSnapshot.SourceTransition);
        Assert.Equal("five six", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("seven eight4", presenter.CurrentSnapshot.SourceLines[1].Text);
    }

    [Fact]
    public void Mode_switch_re_derives_expiry_from_active_mode_character_count()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 200, TargetLanguage = "vi" },
            clock);

        DateTimeOffset t0 = clock.GetUtcNow();
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, new string('a', 100), IsFinal: true));

        Assert.Equal(t0 + TimeSpan.FromSeconds(6), presenter.CurrentSnapshot.ExpiresAtUtc);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        CaptionPresentationSnapshot sourceMode = presenter.SetMode(CaptionMode.Source);
        Assert.Equal(t0 + TimeSpan.FromMilliseconds(2_500), sourceMode.ExpiresAtUtc);

        CaptionPresentationSnapshot dualAgain = presenter.SetMode(CaptionMode.Dual);
        Assert.Equal(t0 + TimeSpan.FromSeconds(6), dualAgain.ExpiresAtUtc);
    }

    private sealed class DeferredTimerTimeProvider : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<DeferredTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

        public int ActiveTimers
        {
            get
            {
                lock (_gate)
                {
                    return _timers.Count(t => t.DueAt is not null);
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new DeferredTimer(this, callback, state);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public void AdvanceWithoutFiringTimers(TimeSpan duration)
        {
            lock (_gate)
            {
                _now += duration;
            }
        }

        public void FireDueTimers()
        {
            while (true)
            {
                DeferredTimer? due;
                lock (_gate)
                {
                    due = _timers.Where(t => t.DueAt <= _now).MinBy(t => t.DueAt);
                    if (due is null)
                    {
                        return;
                    }

                    due.DueAt = null;
                }

                due.Fire();
            }
        }

        private sealed class DeferredTimer(DeferredTimerTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                }

                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._gate)
                {
                    DueAt = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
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
