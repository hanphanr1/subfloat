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
    public void Late_translation_after_source_line_scrolled_away_is_still_shown_in_dual_mode()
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

        // Continuous speech scrolls the source on before translations arrive: a recent segment still gets its line.
        CaptionTranslationResult late = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "dòng đầu tiên", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, late.Disposition);
        Assert.Equal(
            "dòng đầu tiên",
            string.Join(" ", late.Snapshot.TranslationLines.Where(static line => !line.IsEmpty).Select(static line => line.Text)));

        CaptionTranslationResult live = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(3, "dòng thứ ba", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.Displayed, live.Disposition);
        clock.Advance(TimeSpan.FromSeconds(1.3));
        Assert.Contains(presenter.CurrentSnapshot.TranslationLines, line => line.Text.Contains("thứ ba", StringComparison.Ordinal));
    }

    [Fact]
    public void Late_translation_after_expiry_is_shown_and_one_beyond_the_longest_expiry_goes_to_history_only()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 30, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);

        // A slow translator (finals may trail by seconds) still reaches the screen within the longest expiry.
        CaptionTranslationResult late = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin chào", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, late.Disposition);
        Assert.Equal("Xin chào", late.Snapshot.TranslationLines[0].Text);

        presenter.ApplyFinal(new CaptionFinalUpdate(2, "World", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));
        clock.Advance(TimeSpan.FromSeconds(7.5));
        CaptionTranslationResult tooLate = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "Thế giới", IsFinal: true));

        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, tooLate.Disposition);
        Assert.False(tooLate.Snapshot.HasVisibleText);
    }

    [Fact]
    public void Translation_attaches_to_the_right_segment_including_partials_and_out_of_order_delivery()
    {
        var clock = new ManualTimeProvider();
        using var inOrderPresenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        inOrderPresenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello.", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        inOrderPresenter.ApplyFinal(new CaptionFinalUpdate(2, "Welcome.", TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), "en"));

        // Partial translation for segment 1 appears as unstable tail.
        CaptionTranslationResult partial1 = inOrderPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin", IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, partial1.Disposition);
        Assert.Equal("Xin", partial1.Snapshot.TranslationLines[0].TailText.ToString());
        Assert.True(partial1.Snapshot.TranslationLines[0].CommittedSpan.IsEmpty);

        // Segment 1 finalises while still the tail of the translation track.
        CaptionTranslationResult inOrderFinal1 = inOrderPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin chào.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, inOrderFinal1.Disposition);
        Assert.Equal("Xin chào.", inOrderFinal1.Snapshot.TranslationLines[0].Text);
        Assert.True(inOrderFinal1.Snapshot.TranslationLines[0].TailSpan.IsEmpty);

        // Segment 2 appends cleanly after segment 1.
        CaptionTranslationResult inOrderFinal2 = inOrderPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "Chào mừng.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, inOrderFinal2.Disposition);
        Assert.Equal("Xin chào. Chào mừng.", inOrderFinal2.Snapshot.TranslationLines[0].Text);
        Assert.True(inOrderFinal2.Snapshot.TranslationLines[0].TailSpan.IsEmpty);

        // Out-of-order: once segment 2 is placed on the translation track, an earlier segment 1 update routes to HistoryOnly without mutating display state.
        using var outOfOrderPresenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        outOfOrderPresenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello.", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        outOfOrderPresenter.ApplyFinal(new CaptionFinalUpdate(2, "Welcome.", TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), "en"));

        Assert.Equal(
            CaptionTranslationDisposition.Displayed,
            outOfOrderPresenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Xin", IsFinal: false)).Disposition);

        CaptionTranslationResult final2 = outOfOrderPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "Chào mừng.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, final2.Disposition);
        Assert.Equal("Xin Chào mừng.", final2.Snapshot.TranslationLines[0].Text);

        CaptionTranslationResult lateFinal1 = outOfOrderPresenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Xin chào.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, lateFinal1.Disposition);
        Assert.Equal("Xin Chào mừng.", lateFinal1.Snapshot.TranslationLines[0].Text);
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

    [Theory]
    [InlineData(CaptionMode.Translation, CaptionMode.Dual, true)]
    [InlineData(CaptionMode.Dual, CaptionMode.Translation, false)]
    public void Live_translation_hold_follows_the_mode_set_at_runtime(
        CaptionMode initial, CaptionMode switchedTo, bool scrollsImmediately)
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = initial,
                CellsPerLine = 20,
                TargetLanguage = "vi",
                MinDisplayDuration = TimeSpan.FromMilliseconds(1_200),
            },
            clock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);
        presenter.SetMode(switchedTo);

        for (int id = 1; id <= 3; id++)
        {
            presenter.ApplyFinal(new CaptionFinalUpdate(
                id, $"Line {id}.", TimeSpan.FromSeconds(id - 1), TimeSpan.FromSeconds(id), "en"));
            presenter.UpdateTranslation(new CaptionTranslationUpdate(id, $"Dòng số {id} đã dịch.", IsFinal: true),
                replaceOlderProvisional: true);
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        bool shown = presenter.CurrentSnapshot.TranslationLines.Any(static line => line.Text == "Dòng số 3 đã dịch.");
        Assert.Equal(scrollsImmediately, shown);

        clock.Advance(TimeSpan.FromMilliseconds(1_200));
        Assert.Contains(presenter.CurrentSnapshot.TranslationLines, static line => line.Text == "Dòng số 3 đã dịch.");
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

        deferredClock.AdvanceWithoutFiringTimers(TimeSpan.FromSeconds(8));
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

    [Fact]
    public void Out_of_order_and_stale_translations_never_drop_duplicate_or_truncate_visible_text()
    {
        var clock = new ManualTimeProvider();

        // Repro 1 (dropped translation): seg 2 partial, then a late seg 1 final fills its line before seg 2's.
        using (var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 42, TargetLanguage = "vi" },
            clock))
        {
            presenter.ApplyFinal(new CaptionFinalUpdate(1, "one", TimeSpan.Zero, TimeSpan.FromMilliseconds(300), "en"));
            presenter.UpdatePartial(new CaptionPartialUpdate(2, "two", string.Empty, "en"));

            CaptionTranslationResult tr2Partial = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "hai", IsFinal: false));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr2Partial.Disposition);
            Assert.Equal("hai", tr2Partial.Snapshot.TranslationLines[0].Text);

            CaptionTranslationResult tr1Late = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "mot", IsFinal: true));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr1Late.Disposition);
            Assert.Equal("mot hai", tr1Late.Snapshot.TranslationLines[0].Text);

            CaptionTranslationResult tr2Next = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "hai ba", IsFinal: false));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr2Next.Disposition);
            Assert.Equal("mot hai ba", tr2Next.Snapshot.TranslationLines[0].Text);

            // A late provisional translation of an earlier segment never displays.
            CaptionTranslationResult tr1Stale = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "mot nua", IsFinal: false));
            Assert.Equal(CaptionTranslationDisposition.HistoryOnly, tr1Stale.Disposition);
        }

        // Repro 2 (duplicated words): seg 1 shown, seg 3 partial, late seg 2 final fills its line, then seg 3 updates must not duplicate words.
        using (var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 42, TargetLanguage = "vi" },
            clock))
        {
            presenter.ApplyFinal(new CaptionFinalUpdate(1, "zero", TimeSpan.Zero, TimeSpan.FromMilliseconds(200), "en"));
            Assert.Equal(
                CaptionTranslationDisposition.Displayed,
                presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "khong", IsFinal: true)).Disposition);

            presenter.ApplyFinal(new CaptionFinalUpdate(2, "one", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400), "en"));
            presenter.UpdatePartial(new CaptionPartialUpdate(3, "two", string.Empty, "en"));

            CaptionTranslationResult tr3First = presenter.UpdateTranslation(new CaptionTranslationUpdate(3, "hai", IsFinal: false));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr3First.Disposition);
            Assert.Equal("khong hai", tr3First.Snapshot.TranslationLines[0].Text);

            CaptionTranslationResult tr2Late = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "mot", IsFinal: true));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr2Late.Disposition);
            Assert.Equal("khong mot hai", tr2Late.Snapshot.TranslationLines[0].Text);

            CaptionTranslationResult tr3Second = presenter.UpdateTranslation(new CaptionTranslationUpdate(3, "hai ba", IsFinal: false));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr3Second.Disposition);
            Assert.Equal("khong mot hai ba", tr3Second.Snapshot.TranslationLines[0].Text);

            CaptionTranslationResult tr3Final = presenter.UpdateTranslation(new CaptionTranslationUpdate(3, "hai ba bon", IsFinal: true));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr3Final.Disposition);
            Assert.Equal("khong mot hai ba bon", tr3Final.Snapshot.TranslationLines[0].Text);
        }

        // Repro 3 (truncated final): stale partial after final must be ignored (not stored, not Displayed), including across resize.
        using (var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 42, TargetLanguage = "vi" },
            clock))
        {
            presenter.ApplyFinal(new CaptionFinalUpdate(1, "zero", TimeSpan.Zero, TimeSpan.FromMilliseconds(200), "en"));
            presenter.ApplyFinal(new CaptionFinalUpdate(2, "hello world", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500), "en"));

            CaptionTranslationResult tr2Final = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "xin chao the gioi", IsFinal: true));
            Assert.Equal(CaptionTranslationDisposition.Displayed, tr2Final.Disposition);
            Assert.Equal("xin chao the gioi", tr2Final.Snapshot.TranslationLines[0].Text);

            CaptionTranslationResult tr2StalePartial = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "xin", IsFinal: false));
            Assert.Equal(CaptionTranslationDisposition.HistoryOnly, tr2StalePartial.Disposition);
            Assert.Equal("xin chao the gioi", tr2StalePartial.Snapshot.TranslationLines[0].Text);

            CaptionTranslationResult tr1Late = presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "khong", IsFinal: true));
            Assert.Equal(CaptionTranslationDisposition.HistoryOnly, tr1Late.Disposition);
            Assert.Equal("xin chao the gioi", tr1Late.Snapshot.TranslationLines[0].Text);

            CaptionPresentationSnapshot resized = presenter.SetCellsPerLine(30);
            Assert.Equal("xin chao the gioi", resized.TranslationLines[0].Text);
        }
    }

    [Fact]
    public void Long_final_at_narrow_width_and_40_line_burst_display_every_line_in_order()
    {
        // Width 20: single 185-char final spanning 11 lines — fresh display starts at line 1 and all 11 lines appear in order.
        string[] expectedLines11 = Enumerable.Range(1, 11)
            .Select(i => $"word{i:D2}a word{i:D2}b")
            .ToArray();
        string longFinal185 = string.Join(' ', expectedLines11); // 11 * 15 + 10 = 175 chars; pad to >= 185 chars on 11 lines.
        expectedLines11 = Enumerable.Range(1, 11)
            .Select(i => $"token{i:D2}a token{i:D2}b")
            .ToArray();
        longFinal185 = string.Join(' ', expectedLines11); // 11 * 17 + 10 = 197 chars, each line 17 cells <= 20.
        Assert.True(longFinal185.Length >= 185);

        var clock20 = new ManualTimeProvider();
        using (var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 20, TargetLanguage = "vi" },
            clock20))
        {
            var seenLines = new List<string>();
            void RecordVisible(CaptionPresentationSnapshot snap)
            {
                foreach (CaptionLine line in snap.SourceLines)
                {
                    if (!line.IsEmpty && (seenLines.Count == 0 || seenLines[^1] != line.Text) && !seenLines.Contains(line.Text))
                    {
                        seenLines.Add(line.Text);
                    }
                }
            }

            presenter.SnapshotChanged += (_, snap) => RecordVisible(snap);
            presenter.ApplyFinal(new CaptionFinalUpdate(1, longFinal185, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));

            Assert.Equal(expectedLines11[0], presenter.CurrentSnapshot.SourceLines[0].Text);
            Assert.Equal(expectedLines11[1], presenter.CurrentSnapshot.SourceLines[1].Text);

            for (int step = 0; step < 12; step++)
            {
                clock20.Advance(TimeSpan.FromMilliseconds(1_200));
            }

            Assert.Equal(expectedLines11, seenLines);
        }

        // Width 8: 40-line burst during a 1.2 s hold — all 40 lines displayed in exact order.
        string[] burst40 = Enumerable.Range(1, 40)
            .Select(i => $"ln{i:D2}xx")
            .ToArray(); // 6 cells each; two words = 13 > 8, so exactly 1 line per word = 40 lines.

        var clock8 = new ManualTimeProvider();
        using (var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 8, TargetLanguage = "vi" },
            clock8))
        {
            var seenLines = new List<string>();
            presenter.SnapshotChanged += (_, snap) =>
            {
                foreach (CaptionLine line in snap.SourceLines)
                {
                    if (!line.IsEmpty && !seenLines.Contains(line.Text))
                    {
                        seenLines.Add(line.Text);
                    }
                }
            };

            for (int i = 0; i < burst40.Length; i++)
            {
                presenter.ApplyFinal(new CaptionFinalUpdate(i + 1, burst40[i], TimeSpan.Zero, TimeSpan.FromMilliseconds(50), "en"));
            }

            Assert.Equal(burst40[0], presenter.CurrentSnapshot.SourceLines[0].Text);
            Assert.Equal(burst40[1], presenter.CurrentSnapshot.SourceLines[1].Text);

            for (int step = 0; step < 40; step++)
            {
                clock8.Advance(TimeSpan.FromMilliseconds(1_200));
            }

            Assert.Equal(burst40, seenLines);
        }

        // Widths 28 and 42 remain unchanged: every line of a multi-line final is displayed in order.
        foreach (int width in new[] { 28, 42 })
        {
            var clock = new ManualTimeProvider();
            using var presenter = new CaptionPresenter(
                new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = width, TargetLanguage = "vi" },
                clock);

            string unit = new('w', width - 4);
            string[] expected = Enumerable.Range(1, 6).Select(i => $"{unit}{i:D2}").ToArray();
            var seen = new List<string>();
            presenter.SnapshotChanged += (_, snap) =>
            {
                foreach (CaptionLine line in snap.SourceLines)
                {
                    if (!line.IsEmpty && !seen.Contains(line.Text))
                    {
                        seen.Add(line.Text);
                    }
                }
            };

            presenter.ApplyFinal(new CaptionFinalUpdate(1, string.Join(' ', expected), TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
            for (int step = 0; step < 8; step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1_200));
            }

            Assert.Equal(expected, seen);
        }
    }

    [Fact]
    public void Stale_partial_for_older_segment_after_expiry_or_reset_is_ignored_without_translation_request()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 30, TargetLanguage = "vi" },
            clock);

        CaptionSourceUpdateResult seg5 = presenter.ApplyFinal(
            new CaptionFinalUpdate(5, "newest", TimeSpan.Zero, TimeSpan.FromMilliseconds(500), "en"));
        Assert.True(seg5.RequiresTranslation);
        Assert.Equal("newest", seg5.Snapshot.SourceLines[0].Text);

        // Advance past expiry (+3 s), then send a late partial for older segment 3.
        clock.Advance(TimeSpan.FromSeconds(3));
        CaptionSourceUpdateResult late3 = presenter.UpdatePartial(
            new CaptionPartialUpdate(3, "old", string.Empty, "en"));
        Assert.False(late3.Snapshot.HasVisibleText);
        Assert.False(late3.RequiresTranslation);

        // A stale partial for already-finalised segment 5 after expiry is also ignored.
        CaptionSourceUpdateResult late5 = presenter.UpdatePartial(
            new CaptionPartialUpdate(5, "old five", string.Empty, "en"));
        Assert.False(late5.Snapshot.HasVisibleText);
        Assert.False(late5.RequiresTranslation);

        // New segment 8 displays normally; after explicit Reset, older segment 6 is still ignored while segment 9 works.
        CaptionSourceUpdateResult seg8 = presenter.ApplyFinal(
            new CaptionFinalUpdate(8, "segment eight", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4), "en"));
        Assert.True(seg8.RequiresTranslation);
        Assert.Equal("segment eight", seg8.Snapshot.SourceLines[0].Text);

        presenter.Reset();
        Assert.False(presenter.CurrentSnapshot.HasVisibleText);

        CaptionSourceUpdateResult late6 = presenter.UpdatePartial(
            new CaptionPartialUpdate(6, "stale after reset", string.Empty, "en"));
        Assert.False(late6.Snapshot.HasVisibleText);
        Assert.False(late6.RequiresTranslation);

        CaptionSourceUpdateResult seg9 = presenter.UpdatePartial(
            new CaptionPartialUpdate(9, "fresh", string.Empty, "en"));
        Assert.True(seg9.RequiresTranslation);
        Assert.Equal("fresh", seg9.Snapshot.SourceLines[0].Text);
    }

    [Fact]
    public void Resize_during_hold_reanchors_to_newest_visible_words_without_jumping_ahead()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 10, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "aaaa bbbb", TimeSpan.Zero, TimeSpan.FromMilliseconds(100), "en"));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "cccc dddd", TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), "en"));
        presenter.ApplyFinal(new CaptionFinalUpdate(3, "eeee ffff", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300), "en"));

        Assert.Equal("aaaa bbbb", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("cccc dddd", presenter.CurrentSnapshot.SourceLines[1].Text);

        // Resize narrower during the 1.2 s hold: anchor to the newest visible words ['cccc' | 'dddd']
        // without jumping ahead to pending ['eeee' | 'ffff'] and without moving backwards to ['aaaa' | 'bbbb'].
        clock.Advance(TimeSpan.FromMilliseconds(200));
        CaptionPresentationSnapshot resized = presenter.SetCellsPerLine(7);
        Assert.Equal("cccc", resized.SourceLines[0].Text);
        Assert.Equal("dddd", resized.SourceLines[1].Text);

        // Pending lines stay held until the 1.2 s display duration elapses, then reveal in order.
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal("cccc", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("dddd", presenter.CurrentSnapshot.SourceLines[1].Text);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("eeee", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("ffff", presenter.CurrentSnapshot.SourceLines[1].Text);
    }

    [Fact]
    public void Finals_only_stream_at_width_20_displays_all_2040_characters_without_skipping_appended_words()
    {
        var clock = new ManualTimeProvider();
        var options = new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 20, TargetLanguage = "vi" };
        using var presenter = new CaptionPresenter(options, clock);

        DateTimeOffset lastTime = clock.GetUtcNow();
        var visibleNow = new HashSet<string>(StringComparer.Ordinal);
        var visibleDuration = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        var displayedTokens = new HashSet<string>(StringComparer.Ordinal);

        void RecordSnapshot(CaptionPresentationSnapshot snap)
        {
            DateTimeOffset now = clock.GetUtcNow();
            TimeSpan elapsed = now - lastTime;
            if (elapsed > TimeSpan.Zero)
            {
                foreach (string word in visibleNow)
                {
                    visibleDuration[word] = visibleDuration.GetValueOrDefault(word) + elapsed;
                }
            }

            visibleNow.Clear();
            foreach (CaptionLine line in snap.SourceLines)
            {
                if (!line.IsEmpty)
                {
                    foreach (string word in line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        visibleNow.Add(word);
                        displayedTokens.Add(word);
                    }
                }
            }

            lastTime = now;
        }

        presenter.SnapshotChanged += (_, snap) => RecordSnapshot(snap);

        // 34 finals of 60 characters each = 2,040 characters at 18 chars/s, no partials.
        const int segmentCount = 34;
        TimeSpan interval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond * 60 / 18);
        var expectedTokens = new List<string>(segmentCount * 10);
        int totalChars = 0;

        for (int s = 1; s <= segmentCount; s++)
        {
            string[] tokens =
            [
                $"r{s:D2}01", $"r{s:D2}02", $"r{s:D2}03", $"r{s:D2}04", $"r{s:D2}05",
                $"r{s:D2}06", $"r{s:D2}07", $"r{s:D2}08", $"r{s:D2}09", $"r{s:D2}10x",
            ];
            string text = string.Join(' ', tokens);
            Assert.Equal(60, text.Length);
            totalChars += text.Length;
            expectedTokens.AddRange(tokens);

            presenter.ApplyFinal(new CaptionFinalUpdate(s, text, interval * (s - 1), interval * s, "en"));
            clock.Advance(interval);
        }

        // Drain all remaining pending scrolls and final expiry.
        clock.Advance(TimeSpan.FromSeconds(15));
        RecordSnapshot(presenter.CurrentSnapshot);

        Assert.Equal(2_040, totalChars);
        Assert.Equal(expectedTokens.Count, displayedTokens.Count);
        foreach (string token in expectedTokens)
        {
            Assert.True(
                visibleDuration.TryGetValue(token, out TimeSpan shown) && shown >= options.MinDisplayDuration,
                $"Token '{token}' was displayed for {shown.TotalMilliseconds:F0} ms (expected >= {options.MinDisplayDuration.TotalMilliseconds:F0} ms).");
        }
    }

    [Fact]
    public void Resize_after_long_segment_scroll_keeps_newest_word_visible_without_bringing_back_scrolled_off_words()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 20, TargetLanguage = "vi" },
            clock);

        string[] words = Enumerable.Range(1, 37).Select(i => $"wd{i:D2}").ToArray();
        string longFinal = string.Join(' ', words);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, longFinal, TimeSpan.Zero, TimeSpan.FromSeconds(2), "en"));

        // Scroll through the long segment until it reaches the live tip: ['wd33 wd34 wd35 wd36' | 'wd37'].
        for (int step = 0; step < 8 && !presenter.CurrentSnapshot.SourceLines[1].Text.Contains("wd37", StringComparison.Ordinal); step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1_200));
        }

        Assert.Equal("wd33 wd34 wd35 wd36", presenter.CurrentSnapshot.SourceLines[0].Text);
        Assert.Equal("wd37", presenter.CurrentSnapshot.SourceLines[1].Text);

        string[] scrolledOff = words[..32];

        // Narrowing from width 20 to 19 must not resurrect any scrolled-off word and must keep wd37 visible.
        CaptionPresentationSnapshot resized19 = presenter.SetCellsPerLine(19);
        string visible19 = $"{resized19.SourceLines[0].Text} {resized19.SourceLines[1].Text}";
        Assert.Contains("wd37", visible19, StringComparison.Ordinal);
        foreach (string oldWord in scrolledOff)
        {
            Assert.DoesNotContain(oldWord, visible19, StringComparison.Ordinal);
        }

        // Narrowing further to width 15 must still keep wd37 visible without resurrecting scrolled-off words.
        CaptionPresentationSnapshot resized15 = presenter.SetCellsPerLine(15);
        string visible15 = $"{resized15.SourceLines[0].Text} {resized15.SourceLines[1].Text}";
        Assert.Contains("wd37", visible15, StringComparison.Ordinal);
        foreach (string oldWord in scrolledOff)
        {
            Assert.DoesNotContain(oldWord, visible15, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Resize_drag_from_width_30_to_21_every_40ms_keeps_following_live_text()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 30, TargetLanguage = "vi" },
            clock);

        string[] seedWords = Enumerable.Range(1, 36).Select(i => $"wd{i:D2}").ToArray();
        presenter.ApplyFinal(new CaptionFinalUpdate(1, string.Join(' ', seedWords), TimeSpan.Zero, TimeSpan.FromSeconds(2), "en"));

        for (int step = 0; step < 8 && !presenter.CurrentSnapshot.SourceLines[0].Text.Contains("wd36", StringComparison.Ordinal)
            && !presenter.CurrentSnapshot.SourceLines[1].Text.Contains("wd36", StringComparison.Ordinal); step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1_200));
        }

        // Wait until the live tip lines have satisfied the 1.2 s display hold (< 2.5 s expiry).
        clock.Advance(TimeSpan.FromMilliseconds(1_300));
        Assert.Contains("wd36", $"{presenter.CurrentSnapshot.SourceLines[0].Text} {presenter.CurrentSnapshot.SourceLines[1].Text}", StringComparison.Ordinal);

        // Phase 1: drag width from 30 down to 21 (one call every 40 ms) — must keep wd36 visible and never snap back to wd01.
        for (int width = 29; width >= 21; width--)
        {
            clock.Advance(TimeSpan.FromMilliseconds(40));
            CaptionPresentationSnapshot snap = presenter.SetCellsPerLine(width);
            string visible = $"{snap.SourceLines[0].Text} {snap.SourceLines[1].Text}";
            Assert.Contains("wd36", visible, StringComparison.Ordinal);
            Assert.DoesNotContain("wd01", visible, StringComparison.Ordinal);
        }

        // Phase 2: continue dragging from 30 down to 21 while live words stream in — must keep following live text.
        presenter.SetCellsPerLine(30);
        var liveCommitted = new List<string>();
        int liveIndex = 0;
        for (int width = 29; width >= 21; width--)
        {
            clock.Advance(TimeSpan.FromMilliseconds(40));
            if (width is 29 or 27 or 25 or 23)
            {
                string nextLive = $"lv{++liveIndex:D2}";
                liveCommitted.Add(nextLive);
                presenter.UpdatePartial(new CaptionPartialUpdate(2, string.Join(' ', liveCommitted), string.Empty, "en"));
            }

            CaptionPresentationSnapshot snap = presenter.SetCellsPerLine(width);
            string visible = $"{snap.SourceLines[0].Text} {snap.SourceLines[1].Text}";
            Assert.Contains($"lv{liveIndex:D2}", visible, StringComparison.Ordinal);
            Assert.DoesNotContain("wd01", visible, StringComparison.Ordinal);
        }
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

    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public void Empty_non_final_translation_retracts_provisional_translation_in_dual_and_translation_modes(CaptionMode mode)
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);
        var published = new List<CaptionPresentationSnapshot>();
        presenter.SnapshotChanged += (_, snapshot) => published.Add(snapshot);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello everyone.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        CaptionTranslationResult partial = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Đây là một câu dịch bị cắt", IsFinal: false));

        Assert.Equal(CaptionTranslationDisposition.Displayed, partial.Disposition);
        Assert.Equal("Đây là một câu dịch bị cắt", presenter.CurrentSnapshot.TranslationLines[0].Text);

        CaptionTranslationResult retract = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, string.Empty, IsFinal: false));

        Assert.Equal(CaptionTranslationDisposition.Displayed, retract.Disposition);
        Assert.Equal(CaptionTrackTransition.Cleared, retract.Snapshot.TranslationTransition);
        Assert.All(retract.Snapshot.TranslationLines, line => Assert.True(line.IsEmpty));
        Assert.Equal(2, retract.Snapshot.TranslationLines.Length);
        Assert.Equal(retract.Snapshot.SequenceNumber, published[^1].SequenceNumber);

        if (mode == CaptionMode.Dual)
        {
            Assert.Equal("Hello everyone.", retract.Snapshot.SourceLines[0].Text);
        }
        else
        {
            Assert.Empty(retract.Snapshot.SourceLines);
            CaptionPresentationSnapshot unavailable = presenter.SetStatus(CaptionOverlayStatus.TranslationUnavailable, "InvalidOutput");
            Assert.Equal("Hello everyone.", unavailable.TranslationLines[0].Text);
            Assert.True(unavailable.TranslationLines[0].IsSourceFallback);
            Assert.True(unavailable.TranslationLines[1].IsEmpty);
        }
    }

    [Fact]
    public void Empty_translation_update_never_erases_finalized_translation_or_blank_track()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Hello everyone.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));

        // No provisional translation displayed yet -> IgnoredEmpty.
        CaptionTranslationResult beforePartial = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, string.Empty, IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.IgnoredEmpty, beforePartial.Disposition);

        // Provisional partial displayed -> empty IsFinal:true must NOT retract.
        Assert.Equal(
            CaptionTranslationDisposition.Displayed,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Xin chào", IsFinal: false)).Disposition);
        CaptionTranslationResult emptyFinal = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "   ", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.IgnoredEmpty, emptyFinal.Disposition);
        Assert.Equal("Xin chào", presenter.CurrentSnapshot.TranslationLines[0].Text);

        // Finalized translation -> neither empty non-final nor empty final may erase it.
        Assert.Equal(
            CaptionTranslationDisposition.Displayed,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Xin chào mọi người.", IsFinal: true)).Disposition);
        Assert.Equal(
            CaptionTranslationDisposition.IgnoredEmpty,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, string.Empty, IsFinal: false)).Disposition);
        Assert.Equal(
            CaptionTranslationDisposition.IgnoredEmpty,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, string.Empty, IsFinal: true)).Disposition);
        Assert.Equal("Xin chào mọi người.", presenter.CurrentSnapshot.TranslationLines[0].Text);
    }

    [Fact]
    public void Retracted_provisional_translation_followed_by_final_translation_displays_cleanly()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Please check your microphone.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        Assert.Equal(
            CaptionTranslationDisposition.Displayed,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Nháp bị cắt giữa chừng", IsFinal: false)).Disposition);

        CaptionTranslationResult retracted = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, string.Empty, IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, retracted.Disposition);
        Assert.All(retracted.Snapshot.TranslationLines, line => Assert.True(line.IsEmpty));

        CaptionTranslationResult final = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(1, "Hãy kiểm tra micro của bạn.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, final.Disposition);
        Assert.Equal("Hãy kiểm tra micro của bạn.", final.Snapshot.TranslationLines[0].Text);
        Assert.True(final.Snapshot.TranslationLines[0].TailSpan.IsEmpty);
        Assert.True(final.Snapshot.TranslationLines[1].IsEmpty);
    }

    [Fact]
    public void Retracting_second_segment_provisional_translation_preserves_first_finalized_segment()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 26, TargetLanguage = "vi" },
            clock);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, "First sentence here.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        Assert.Equal(
            CaptionTranslationDisposition.Displayed,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Câu đầu tiên ở đây.", IsFinal: true)).Disposition);
        Assert.Equal("Câu đầu tiên ở đây.", presenter.CurrentSnapshot.TranslationLines[0].Text);

        presenter.ApplyFinal(new CaptionFinalUpdate(2, "Second sentence streaming now.", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));
        Assert.Equal(
            CaptionTranslationDisposition.Displayed,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "Câu thứ hai đang bị cắt", IsFinal: false)).Disposition);
        string provisionalCombined = string.Join(" ", presenter.CurrentSnapshot.TranslationLines.Where(l => !l.IsEmpty).Select(l => l.Text));
        Assert.Contains("Câu đầu tiên ở đây.", provisionalCombined, StringComparison.Ordinal);
        Assert.Contains("Câu thứ hai đang bị cắt", provisionalCombined, StringComparison.Ordinal);

        CaptionTranslationResult retracted = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, string.Empty, IsFinal: false));
        Assert.Equal(CaptionTranslationDisposition.Displayed, retracted.Disposition);
        Assert.Equal("Câu đầu tiên ở đây.", retracted.Snapshot.TranslationLines[0].Text);
        Assert.True(retracted.Snapshot.TranslationLines[1].IsEmpty);

        CaptionTranslationResult final = presenter.UpdateTranslation(
            new CaptionTranslationUpdate(2, "Câu thứ hai hoàn chỉnh.", IsFinal: true));
        Assert.Equal(CaptionTranslationDisposition.Displayed, final.Disposition);
        string combined = string.Join(" ", final.Snapshot.TranslationLines.Where(l => !l.IsEmpty).Select(l => l.Text));
        Assert.Contains("Câu đầu tiên ở đây.", combined, StringComparison.Ordinal);
        Assert.Contains("Câu thứ hai hoàn chỉnh.", combined, StringComparison.Ordinal);
    }

    [Fact]
    public void SetLineWidthMeasurer_reflows_displayed_lines_and_emits_snapshot_when_glyphs_widen()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 40, TargetLanguage = "vi" },
            clock);

        int emitted = 0;
        presenter.SnapshotChanged += (_, _) => emitted++;

        // Empty presenter: updating the measurer is a no-op with zero snapshot emissions.
        long initialSeq = presenter.CurrentSnapshot.SequenceNumber;
        CaptionPresentationSnapshot emptyResult = presenter.SetLineWidthMeasurer(text => text.Length * 4.0, maxLineWidth: 100.0);
        Assert.Equal(initialSeq, emptyResult.SequenceNumber);
        Assert.Equal(0, emitted);

        // Display a 22-char Vietnamese sentence (88 px <= 100 px -> fits on 1 line at SemiBold width).
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "Keep clear pronunciation", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Giữ nhịp phát âm tiếng", IsFinal: true));
        Assert.Equal("Giữ nhịp phát âm tiếng", presenter.CurrentSnapshot.TranslationLines[0].Text);
        Assert.True(presenter.CurrentSnapshot.TranslationLines[1].IsEmpty);

        emitted = 0;

        // Simulate switching to Cinematic Bold where wider glyphs exceed 100 px (22 * 6 = 132 px -> must reflow to 2 lines).
        CaptionPresentationSnapshot reflowed = presenter.SetLineWidthMeasurer(text => text.Length * 6.0, maxLineWidth: 100.0);
        Assert.Equal(1, emitted);
        Assert.False(reflowed.TranslationLines[0].IsEmpty);
        Assert.False(reflowed.TranslationLines[1].IsEmpty);
        Assert.Equal(
            "Giữ nhịp phát âm tiếng",
            $"{reflowed.TranslationLines[0].Text} {reflowed.TranslationLines[1].Text}");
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
