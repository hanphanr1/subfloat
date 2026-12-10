using System.Threading.Channels;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Pipeline;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class TranslationSchedulerStreamingTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Rolling_context_keeps_only_three_completed_source_and_target_pairs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var captured = new List<TranslationRequest>();
        var translator = new ScriptedStreamingTranslator((request, _, _) =>
        {
            captured.Add(request);
            return ValueTask.FromResult(TranslationResult.Succeeded("vi:" + request.SourceText));
        });

        var done = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        await using var scheduler = new TranslationScheduler(translator, "vi", maxContextFinals: 3);
        scheduler.TranslationUpdated += e => done.Writer.TryWrite(e);

        for (int i = 1; i <= 5; i++)
        {
            scheduler.OnFinal(i, $"segment {i}", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");
            TranslationUpdatedEvent evt = await done.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
            Assert.True(evt.IsFinal);
        }

        Assert.Equal(5, captured.Count);
        Assert.Empty(captured[0].ContextFinals);
        Assert.Equal(["segment 1"], captured[1].ContextFinals);
        Assert.Equal(["segment 1", "segment 2"], captured[2].ContextFinals);
        Assert.Equal(["segment 1", "segment 2", "segment 3"], captured[3].ContextFinals);
        Assert.Empty(captured[0].ContextPairs);
        Assert.Equal([new TranslationContextPair("segment 1", "vi:segment 1")], captured[1].ContextPairs);
        Assert.Equal(
            [new("segment 2", "vi:segment 2"), new("segment 3", "vi:segment 3"), new("segment 4", "vi:segment 4")],
            captured[4].ContextPairs);
    }

    [Fact]
    public async Task Streaming_translator_emits_live_deltas_before_final_and_respects_stop()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var releaseSecondDelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new ScriptedStreamingTranslator(async (_, onDelta, token) =>
        {
            onDelta?.Invoke(new TranslationStreamChunk("Xin ", "Xin", IsCompleted: false));
            await releaseSecondDelta.Task.WaitAsync(token).ConfigureAwait(false);
            onDelta?.Invoke(new TranslationStreamChunk("chào.", "Xin chào.", IsCompleted: false));
            onDelta?.Invoke(new TranslationStreamChunk(string.Empty, "Xin chào.", IsCompleted: true));
            return TranslationResult.Succeeded("Xin chào.");
        });

        var events = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        await using var scheduler = new TranslationScheduler(translator, "vi");
        scheduler.TranslationUpdated += e => events.Writer.TryWrite(e);

        scheduler.OnFinal(1, "Hello.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");

        TranslationUpdatedEvent first = await events.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal(1, first.SegmentId);
        Assert.False(first.IsFinal);
        Assert.Equal("Xin", first.Text);

        releaseSecondDelta.SetResult();

        TranslationUpdatedEvent last = first;
        while (!last.IsFinal)
        {
            last = await events.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        }

        Assert.Equal(1, last.SegmentId);
        Assert.True(last.IsFinal);
        Assert.Equal("Xin chào.", last.Text);
    }

    [Fact]
    public async Task Streaming_retraction_and_failed_final_clear_previously_published_streaming_text()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var releaseFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new ScriptedStreamingTranslator(async (_, onDelta, token) =>
        {
            onDelta?.Invoke(new TranslationStreamChunk("Translation: Xin chào", "Translation: Xin chào", IsCompleted: false));
            await releaseFail.Task.WaitAsync(token).ConfigureAwait(false);
            return TranslationResult.FailedValidation("Truncated or invalid final.");
        });

        var updated = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        var unavailable = Channel.CreateUnbounded<TranslationUnavailableEvent>();
        await using var scheduler = new TranslationScheduler(translator, "vi");
        scheduler.TranslationUpdated += e => updated.Writer.TryWrite(e);
        scheduler.TranslationUnavailable += e => unavailable.Writer.TryWrite(e);

        scheduler.OnFinal(1, "Hello everyone.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");

        // Label prefix "Translation: " is stripped before publishing non-final streaming preview.
        TranslationUpdatedEvent preview = await updated.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal(1, preview.SegmentId);
        Assert.False(preview.IsFinal);
        Assert.Equal("Xin chào", preview.Text);

        releaseFail.SetResult();

        // Failed final must retract/clear the non-final streaming text and emit TranslationUnavailable.
        TranslationUpdatedEvent clear = await updated.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal(1, clear.SegmentId);
        Assert.False(clear.IsFinal);
        Assert.Equal(string.Empty, clear.Text);

        TranslationUnavailableEvent failed = await unavailable.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal(1, failed.SegmentId);
        Assert.True(failed.IsFinal);
        Assert.Equal(TranslationUnavailableReason.InvalidOutput, failed.Reason);
    }

    [Fact]
    public async Task Streaming_source_echo_preview_is_suppressed_and_orphan_retraction_clears_buffer()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var releaseRetract = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var translator = new ScriptedStreamingTranslator(async (_, onDelta, token) =>
        {
            // Echoing source English must not be published as Vietnamese preview.
            onDelta?.Invoke(new TranslationStreamChunk("Please check your", "Please check your", IsCompleted: false));
            // Then a pre-tag thought gets emitted and subsequently retracted by </think>.
            onDelta?.Invoke(new TranslationStreamChunk("Nháp suy luận", "Nháp suy luận", IsCompleted: false));
            await releaseRetract.Task.WaitAsync(token).ConfigureAwait(false);
            onDelta?.Invoke(new TranslationStreamChunk(string.Empty, string.Empty, IsCompleted: false, IsRetraction: true));
            await releaseFinal.Task.WaitAsync(token).ConfigureAwait(false);
            return TranslationResult.Succeeded("Hãy kiểm tra micro của bạn.");
        });

        var updated = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        await using var scheduler = new TranslationScheduler(translator, "vi");
        scheduler.TranslationUpdated += e => updated.Writer.TryWrite(e);

        scheduler.OnFinal(1, "Please check your microphone level.", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");

        TranslationUpdatedEvent first = await updated.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal("Nháp suy luận", first.Text);
        Assert.False(first.IsFinal);

        releaseRetract.SetResult();
        TranslationUpdatedEvent cleared = await updated.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal(string.Empty, cleared.Text);
        Assert.False(cleared.IsFinal);

        releaseFinal.SetResult();
        TranslationUpdatedEvent final = await updated.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.True(final.IsFinal);
        Assert.Equal("Hãy kiểm tra micro của bạn.", final.Text);
    }

    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public async Task Scheduler_and_presenter_retract_streamed_partial_off_screen_when_final_fails_without_fallback(CaptionMode mode)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new PipelineClock();
        var releaseFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partialShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retractedAndUnavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var primary = new ScriptedStreamingTranslator(async (_, onDelta, token) =>
        {
            onDelta?.Invoke(new TranslationStreamChunk("Đây là câu dịch bị cắt", "Đây là câu dịch bị cắt", IsCompleted: false));
            await releaseFail.Task.WaitAsync(token).ConfigureAwait(false);
            return TranslationResult.FailedValidation("Remote response truncated (finish_reason: length).");
        });
        using var fallbackWrapper = new FallbackTranslator(primary, fallback: null, timeProvider: clock);
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 42, TargetLanguage = "vi" },
            clock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);

        presenter.SnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.TranslationLines.Any(line => !line.IsEmpty && line.Text.Contains("Đây là câu dịch bị cắt", StringComparison.Ordinal)))
            {
                partialShown.TrySetResult();
            }

            if (snapshot.Pill.Kind == CaptionPillKind.TranslationUnavailable
                && snapshot.TranslationLines.All(line => !line.Text.Contains("Đây là câu dịch bị cắt", StringComparison.Ordinal)))
            {
                retractedAndUnavailable.TrySetResult();
            }
        };

        await using var scheduler = new TranslationScheduler(fallbackWrapper, "vi", timeProvider: clock);
        scheduler.TranslationUpdated += e =>
        {
            if (!e.HistoryOnly)
            {
                presenter.UpdateTranslation(new CaptionTranslationUpdate(e.SegmentId, e.Text, e.IsFinal),
                    replaceOlderProvisional: true);
            }
        };
        scheduler.TranslationUnavailable += e =>
        {
            if (e.IsFinal)
            {
                presenter.SetStatus(CaptionOverlayStatus.TranslationUnavailable, e.Reason.ToString());
            }
        };

        const string sourceText = "Please check your microphone level before recording.";
        presenter.ApplyFinal(new CaptionFinalUpdate(1, sourceText, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        scheduler.OnFinal(1, sourceText, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");

        // Confirm the streamed partial actually appeared on the presenter overlay snapshot.
        await partialShown.Task.WaitAsync(Bound, ct);
        Assert.Contains(
            presenter.CurrentSnapshot.TranslationLines,
            line => line.Text.Contains("Đây là câu dịch bị cắt", StringComparison.Ordinal));

        // Fail the final with no offline fallback installed: the overlay must retract the partial off screen.
        releaseFail.SetResult();
        await retractedAndUnavailable.Task.WaitAsync(Bound, ct);

        CaptionPresentationSnapshot finalSnapshot = presenter.CurrentSnapshot;
        Assert.All(finalSnapshot.TranslationLines, line => Assert.DoesNotContain("Đây là câu dịch bị cắt", line.Text, StringComparison.Ordinal));
        if (mode == CaptionMode.Dual)
        {
            Assert.All(finalSnapshot.TranslationLines, line => Assert.True(line.IsEmpty));
            Assert.Contains("Please check your microphone", PipelineProbe.SourceText(finalSnapshot), StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(finalSnapshot.SourceLines);
            Assert.All(finalSnapshot.TranslationLines.Where(l => !l.IsEmpty), line => Assert.True(line.IsSourceFallback));
            Assert.Contains("Please check your microphone", PipelineProbe.TranslationText(finalSnapshot), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(CaptionMode.Dual, false)]
    [InlineData(CaptionMode.Dual, true)]
    [InlineData(CaptionMode.Translation, false)]
    [InlineData(CaptionMode.Translation, true)]
    public async Task Two_concurrent_flights_replace_preview_atomically_and_keep_late_final_history_only(
        CaptionMode mode,
        bool firstSucceeds)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new PipelineClock();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPreviewShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPreviewShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFinalShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retractionCountBySegment = new Dictionary<int, int>();

        const string source1 = "First technical sentence streaming slowly.";
        const string source2 = "Second technical sentence streaming faster.";

        var translator = new ScriptedStreamingTranslator(
            async (request, onDelta, token) =>
            {
                if (request.SourceText == source1)
                {
                    onDelta?.Invoke(new TranslationStreamChunk("Câu thứ nhất đang được dịch", "Câu thứ nhất đang được dịch", IsCompleted: false));
                    await releaseFirst.Task.WaitAsync(token).ConfigureAwait(false);
                    return firstSucceeds
                        ? TranslationResult.Succeeded("Câu thứ nhất hoàn chỉnh.")
                        : TranslationResult.FailedValidation("Remote response truncated (finish_reason: length).");
                }

                onDelta?.Invoke(new TranslationStreamChunk("Câu thứ hai đang được dịch", "Câu thứ hai đang được dịch", IsCompleted: false));
                await releaseSecond.Task.WaitAsync(token).ConfigureAwait(false);
                return TranslationResult.Succeeded("Câu thứ hai hoàn chỉnh.");
            },
            canAffordPartials: false,
            maxConcurrency: 2);

        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 80, TargetLanguage = "vi" },
            clock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);

        presenter.SnapshotChanged += (_, snapshot) =>
        {
            string shown = PipelineProbe.TranslationText(snapshot);
            if (shown.Contains("Câu thứ nhất đang được dịch", StringComparison.Ordinal))
            {
                firstPreviewShown.TrySetResult();
            }

            if (shown.Contains("Câu thứ hai đang được dịch", StringComparison.Ordinal))
            {
                secondPreviewShown.TrySetResult();
            }

            if (shown.Contains("Câu thứ hai hoàn chỉnh.", StringComparison.Ordinal))
            {
                secondFinalShown.TrySetResult();
            }
        };

        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: clock);
        scheduler.TranslationUpdated += e =>
        {
            if (!e.IsFinal && e.Text.Length == 0)
            {
                lock (retractionCountBySegment)
                {
                    retractionCountBySegment[e.SegmentId] = retractionCountBySegment.GetValueOrDefault(e.SegmentId) + 1;
                }
            }

            if (!e.HistoryOnly)
            {
                presenter.UpdateTranslation(new CaptionTranslationUpdate(e.SegmentId, e.Text, e.IsFinal),
                    replaceOlderProvisional: true);
            }
            if (e.SegmentId == 1 && e.IsFinal)
            {
                firstSettled.TrySetResult();
            }
        };
        scheduler.TranslationUnavailable += e =>
        {
            if (e.SegmentId == 1 && e.IsFinal)
            {
                firstSettled.TrySetResult();
            }
        };

        // 1. Segment 1 streams a provisional preview onto the overlay.
        presenter.ApplyFinal(new CaptionFinalUpdate(1, source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        scheduler.OnFinal(1, source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");
        await firstPreviewShown.Task.WaitAsync(Bound, ct);

        // 2. Segment 2 arrives while segment 1 is still running and publishes its own streamed preview.
        //    The new preview replaces the previous one in a single presenter update.
        presenter.ApplyFinal(new CaptionFinalUpdate(2, source2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));
        scheduler.OnFinal(2, source2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en");
        await secondPreviewShown.Task.WaitAsync(Bound, ct);

        string afterSecondPreview = PipelineProbe.TranslationText(presenter.CurrentSnapshot);
        Assert.Equal("Câu thứ hai đang được dịch", afterSecondPreview);
        Assert.DoesNotContain("Câu thứ nhất", afterSecondPreview, StringComparison.Ordinal);

        // 3. Segment 1 settles for history while segment 2 stays intact.
        releaseFirst.SetResult();
        await firstSettled.Task.WaitAsync(Bound, ct);
        Assert.Equal(
            "Câu thứ hai đang được dịch",
            PipelineProbe.TranslationText(presenter.CurrentSnapshot));
        lock (retractionCountBySegment)
        {
            Assert.Equal(0, retractionCountBySegment.GetValueOrDefault(1));
        }

        // 4. Segment 2 completes final: its final translation replaces its preview in place.
        releaseSecond.SetResult();
        await secondFinalShown.Task.WaitAsync(Bound, ct);

        CaptionPresentationSnapshot finalSnapshot = presenter.CurrentSnapshot;
        Assert.Equal(
            "Câu thứ hai hoàn chỉnh.",
            PipelineProbe.TranslationText(finalSnapshot));
        Assert.All(finalSnapshot.TranslationLines, line => Assert.DoesNotContain("đang được dịch", line.Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Newer_final_replaces_older_preview_atomically()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new PipelineClock();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPreviewShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFinalShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int seg1Retractions = 0;

        const string source1 = "First sentence still streaming.";
        const string source2 = "Second sentence finishes directly.";

        var translator = new ScriptedStreamingTranslator(
            async (request, onDelta, token) =>
            {
                if (request.SourceText == source1)
                {
                    onDelta?.Invoke(new TranslationStreamChunk("Câu thứ nhất bị cắt nửa chừng", "Câu thứ nhất bị cắt nửa chừng", IsCompleted: false));
                    await releaseFirst.Task.WaitAsync(token).ConfigureAwait(false);
                    return TranslationResult.FailedValidation("Remote response truncated (finish_reason: length).");
                }

                // Segment 2 returns its final result directly without streaming any preview delta first.
                return TranslationResult.Succeeded("Câu thứ hai hoàn chỉnh ngay lập tức.");
            },
            canAffordPartials: false,
            maxConcurrency: 2);

        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 80, TargetLanguage = "vi" },
            clock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);

        presenter.SnapshotChanged += (_, snapshot) =>
        {
            string shown = PipelineProbe.TranslationText(snapshot);
            if (shown.Contains("Câu thứ nhất bị cắt nửa chừng", StringComparison.Ordinal))
            {
                firstPreviewShown.TrySetResult();
            }

            if (shown.Contains("Câu thứ hai hoàn chỉnh ngay lập tức.", StringComparison.Ordinal))
            {
                secondFinalShown.TrySetResult();
            }
        };

        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: clock);
        scheduler.TranslationUpdated += e =>
        {
            if (e.SegmentId == 1 && !e.IsFinal && e.Text.Length == 0)
            {
                Interlocked.Increment(ref seg1Retractions);
            }

            if (!e.HistoryOnly)
            {
                presenter.UpdateTranslation(new CaptionTranslationUpdate(e.SegmentId, e.Text, e.IsFinal),
                    replaceOlderProvisional: true);
            }
        };
        scheduler.TranslationUnavailable += e =>
        {
            if (e.SegmentId == 1 && e.IsFinal)
            {
                firstFailed.TrySetResult();
            }
        };

        presenter.ApplyFinal(new CaptionFinalUpdate(1, source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        scheduler.OnFinal(1, source1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");
        await firstPreviewShown.Task.WaitAsync(Bound, ct);

        presenter.ApplyFinal(new CaptionFinalUpdate(2, source2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));
        scheduler.OnFinal(2, source2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en");
        await secondFinalShown.Task.WaitAsync(Bound, ct);

        Assert.Equal("Câu thứ hai hoàn chỉnh ngay lập tức.", PipelineProbe.TranslationText(presenter.CurrentSnapshot));
        Assert.Equal(0, Volatile.Read(ref seg1Retractions));

        // Late failure of segment 1 must not emit a duplicate retraction or disturb segment 2.
        releaseFirst.SetResult();
        await firstFailed.Task.WaitAsync(Bound, ct);

        Assert.Equal(0, Volatile.Read(ref seg1Retractions));
        Assert.Equal("Câu thứ hai hoàn chỉnh ngay lập tức.", PipelineProbe.TranslationText(presenter.CurrentSnapshot));
    }

    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public async Task Pipeline_leaves_no_stranded_translation_when_remote_final_fails_without_fallback(CaptionMode mode)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new PipelineClock();
        var previewShownOnScreen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new ScriptedStreamingTranslator(async (_, onDelta, token) =>
        {
            onDelta?.Invoke(new TranslationStreamChunk("Đây là câu dịch bị cắt", "Đây là câu dịch bị cắt", IsCompleted: false));
            await previewShownOnScreen.Task.WaitAsync(token).ConfigureAwait(false);
            return TranslationResult.FailedValidation("Remote response truncated (finish_reason: length).");
        });

        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(
            new ScriptedTranscriber(),
            clock,
            remoteTranslator: translator,
            options: new CaptionPipelineOptions { Mode = mode, Translator = TranslatorKind.Remote, TargetLanguage = "vi" });
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source, Speech.Quiet);

        // Genuinely verify the streamed delta rendered on the presenter overlay before the final fails.
        await probe.SnapshotAsync(snapshot =>
            snapshot.TranslationLines.Any(line => !line.IsEmpty && line.Text.Contains("Đây là câu dịch bị cắt", StringComparison.Ordinal)));
        previewShownOnScreen.TrySetResult();

        await probe.SnapshotAsync(snapshot =>
            snapshot.Pill.Kind == CaptionPillKind.TranslationUnavailable
            && snapshot.TranslationLines.All(line => !line.Text.Contains("Đây là câu dịch bị cắt", StringComparison.Ordinal)));

        CaptionPresentationSnapshot finalSnapshot = pipeline.Presenter.CurrentSnapshot;
        Assert.All(finalSnapshot.TranslationLines, line => Assert.DoesNotContain("Đây là câu dịch bị cắt", line.Text, StringComparison.Ordinal));
        if (mode == CaptionMode.Dual)
        {
            Assert.All(finalSnapshot.TranslationLines, line => Assert.True(line.IsEmpty));
            Assert.Equal(ScriptedTranscriber.QuietText, PipelineProbe.SourceText(finalSnapshot));
        }
        else
        {
            Assert.Empty(finalSnapshot.SourceLines);
            Assert.Equal(ScriptedTranscriber.QuietText, finalSnapshot.TranslationLines[0].Text);
            Assert.True(finalSnapshot.TranslationLines[0].IsSourceFallback);
            Assert.True(finalSnapshot.TranslationLines[1].IsEmpty);
        }

        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(Bound, ct);
    }

    [Fact]
    public async Task GatedTranslator_preserves_SupportsStreaming_and_gates_streaming_concurrency_and_drain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var calls = new ProviderCalls();

        // Non-streaming inner translator reports SupportsStreaming == false.
        var nonStreamingInner = new FakeTranslator(new TranslatorCapabilities(TranslatorKind.Local, canAffordPartials: false, maxConcurrency: 1));
        var gatedLocal = new GatedTranslator(nonStreamingInner, calls);
        Assert.False(gatedLocal.SupportsStreaming);

        // Streaming inner translator reports SupportsStreaming == true, forwards deltas, and enforces slot cap (max 3).
        int active = 0;
        int peak = 0;
        var startedThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deltas = Channel.CreateUnbounded<string>();

        var streamingInner = new ScriptedStreamingTranslator(
            async (req, onDelta, token) =>
            {
                int current = Interlocked.Increment(ref active);
                int seen = Volatile.Read(ref peak);
                while (current > seen && Interlocked.CompareExchange(ref peak, current, seen) != seen)
                {
                    seen = Volatile.Read(ref peak);
                }

                onDelta?.Invoke(new TranslationStreamChunk("vi:" + req.SourceText, "vi:" + req.SourceText, IsCompleted: false));
                if (current == 3)
                {
                    startedThree.TrySetResult();
                }

                try
                {
                    await releaseAll.Task.WaitAsync(token).ConfigureAwait(false);
                    return TranslationResult.Succeeded("vi:" + req.SourceText);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
            maxConcurrency: 4);

        var gatedRemote = new GatedTranslator(streamingInner, calls);
        Assert.True(gatedRemote.SupportsStreaming);

        Task<TranslationResult> t1 = gatedRemote.TranslateStreamingAsync(
            new TranslationRequest("one", "en", "vi"),
            chunk => deltas.Writer.TryWrite(chunk.AccumulatedText),
            ct).AsTask();
        Task<TranslationResult> t2 = gatedRemote.TranslateStreamingAsync(
            new TranslationRequest("two", "en", "vi"),
            chunk => deltas.Writer.TryWrite(chunk.AccumulatedText),
            ct).AsTask();
        Task<TranslationResult> t3 = gatedRemote.TranslateStreamingAsync(
            new TranslationRequest("three", "en", "vi"),
            chunk => deltas.Writer.TryWrite(chunk.AccumulatedText),
            ct).AsTask();

        Task<TranslationResult> t4 = gatedRemote.TranslateStreamingAsync(
            new TranslationRequest("four", "en", "vi"),
            chunk => deltas.Writer.TryWrite(chunk.AccumulatedText),
            ct).AsTask();

        await startedThree.Task.WaitAsync(Bound, ct);
        Assert.False(calls.WhenDrained().IsCompleted);
        Assert.Equal(3, Volatile.Read(ref peak));

        releaseAll.SetResult();
        TranslationResult[] results = await Task.WhenAll(t1, t2, t3, t4).WaitAsync(Bound, ct);
        await calls.WhenDrained().WaitAsync(Bound, ct);

        Assert.Equal(3, Volatile.Read(ref peak));
        Assert.All(results, r => Assert.True(r.IsSuccess));
        Assert.Equal(4, deltas.Reader.Count);
    }

    [Fact]
    public void FallbackTranslator_SupportsStreaming_mirrors_primary_translator()
    {
        var nonStreaming = new FakeTranslator(new TranslatorCapabilities(TranslatorKind.Local, false, 1));
        var streaming = new ScriptedStreamingTranslator((_, _, _) => ValueTask.FromResult(TranslationResult.Succeeded("Xin chào.")));

        using var nonStreamingFallback = new FallbackTranslator(nonStreaming, fallback: null);
        using var streamingFallback = new FallbackTranslator(streaming, fallback: nonStreaming);

        Assert.False(nonStreamingFallback.SupportsStreaming);
        Assert.True(streamingFallback.SupportsStreaming);
    }

    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public async Task Simultaneous_prefix_streams_tokens_before_final_within_two_seconds_and_cleanly_replaces_with_final(CaptionMode mode)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var schedulerClock = new SchedulerProbe.ClockForScheduler();
        var presenterClock = new PipelineClock();
        var prefixStarted = new TaskCompletionSource<TranslationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrefixToken2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefixShownOnScreen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalShownOnScreen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var translator = new ScriptedStreamingTranslator(
            async (request, onDelta, token) =>
            {
                if (request.IsPartial)
                {
                    prefixStarted.TrySetResult(request);
                    // Simulate 350 ms remote LLM TTFT on fake clock.
                    onDelta?.Invoke(new TranslationStreamChunk("Đầu tiên, ", "Đầu tiên,", IsCompleted: false));
                    await releasePrefixToken2.Task.WaitAsync(token).ConfigureAwait(false);
                    onDelta?.Invoke(new TranslationStreamChunk("hãy khởi chạy PostgreSQL.", "Đầu tiên, hãy khởi chạy PostgreSQL.", IsCompleted: false));
                    return TranslationResult.Succeeded("Đầu tiên, hãy khởi chạy PostgreSQL.");
                }

                onDelta?.Invoke(new TranslationStreamChunk("Đầu tiên, hãy khởi chạy PostgreSQL và Redis.", "Đầu tiên, hãy khởi chạy PostgreSQL và Redis.", IsCompleted: false));
                return TranslationResult.Succeeded("Đầu tiên, hãy khởi chạy PostgreSQL và Redis bằng Docker.");
            },
            maxConcurrency: 2);

        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 80, TargetLanguage = "vi" },
            presenterClock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);

        presenter.SnapshotChanged += (_, snapshot) =>
        {
            string shown = PipelineProbe.TranslationText(snapshot);
            if (shown.Contains("Đầu tiên,", StringComparison.Ordinal))
            {
                prefixShownOnScreen.TrySetResult();
            }

            if (shown.Contains("Đầu tiên, hãy khởi chạy PostgreSQL và Redis bằng Docker.", StringComparison.Ordinal))
            {
                finalShownOnScreen.TrySetResult();
            }
        };

        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: schedulerClock);
        scheduler.TranslationUpdated += e =>
        {
            if (!e.HistoryOnly)
            {
                presenter.UpdateTranslation(new CaptionTranslationUpdate(e.SegmentId, e.Text, e.IsFinal),
                    replaceOlderProvisional: true);
            }
        };

        DateTimeOffset speechPartialAt = schedulerClock.GetUtcNow();
        const string prefix1 = "First, we spin up PostgreSQL and";
        presenter.UpdatePartial(new CaptionPartialUpdate(1, prefix1, "Redi", "en"));
        scheduler.OnPartial(1, prefix1, "en");

        // The engine's committed prefix starts at once, with zero clock advance (no debounce).
        TranslationRequest prefixReq = await prefixStarted.Task.WaitAsync(Bound, ct);
        Assert.Equal(speechPartialAt, schedulerClock.GetUtcNow());
        Assert.True(prefixReq.IsPartial);
        Assert.Equal("First, we spin up PostgreSQL and", prefixReq.SourceText);

        // First streamed token reaches the presenter without waiting for any debounce timer or OnFinal.
        await prefixShownOnScreen.Task.WaitAsync(Bound, ct);
        Assert.Equal(speechPartialAt, schedulerClock.GetUtcNow());

        // Finish streaming prefix while still speaking.
        releasePrefixToken2.SetResult();

        // Now OnFinal arrives: must cleanly replace provisional prefix in both Dual and Translation modes.
        const string finalSource = "First, spin up PostgreSQL and Redis in Docker.";
        presenter.ApplyFinal(new CaptionFinalUpdate(1, finalSource, TimeSpan.Zero, TimeSpan.FromSeconds(3), "en"));
        scheduler.OnFinal(1, finalSource, TimeSpan.Zero, TimeSpan.FromSeconds(3), "en");

        await finalShownOnScreen.Task.WaitAsync(Bound, ct);
        await scheduler.WhenProviderCallsDrained().WaitAsync(Bound, ct);
        await schedulerClock.WaitForDisarmedAsync().WaitAsync(Bound, ct);

        CaptionPresentationSnapshot finalSnapshot = presenter.CurrentSnapshot;
        Assert.Equal("Đầu tiên, hãy khởi chạy PostgreSQL và Redis bằng Docker.", PipelineProbe.TranslationText(finalSnapshot));
        Assert.Equal(0, schedulerClock.ActiveTimers);

        if (mode == CaptionMode.Dual)
        {
            Assert.Equal(finalSource, PipelineProbe.SourceText(finalSnapshot));
        }
        else
        {
            Assert.Empty(finalSnapshot.SourceLines);
        }
    }

    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public async Task Simultaneous_prefix_does_not_rewind_displayed_preview_when_superseding_prefix_streams_shorter_deltas(CaptionMode mode)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var schedulerClock = new SchedulerProbe.ClockForScheduler();
        var presenterClock = new PipelineClock();
        var prefix1Shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefix2ShortEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrefix2Long = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefix2Shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalShortEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinalComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        const string prefix1Text = "Đầu tiên, hãy khởi chạy PostgreSQL và";
        const string prefix2Short1 = "Đầu";
        const string prefix2Short2 = "Đầu tiên, hãy khởi chạy";
        const string prefix2Long = "Đầu tiên, hãy khởi chạy PostgreSQL và Redis bằng Docker";
        const string finalShort = "Đầu tiên,";
        const string finalText = "Đầu tiên, khởi chạy PostgreSQL và Redis bằng Docker Compose.";

        var observedLengths = new List<int>();
        var translator = new ScriptedStreamingTranslator(
            async (request, onDelta, token) =>
            {
                if (request.IsPartial && !request.SourceText.Contains("Docker", StringComparison.Ordinal))
                {
                    onDelta?.Invoke(new TranslationStreamChunk(prefix1Text, prefix1Text, IsCompleted: false));
                    return TranslationResult.Succeeded(prefix1Text);
                }

                if (request.IsPartial)
                {
                    // Short initial deltas from the superseding prefix must NOT rewind the longer prefix1 preview.
                    onDelta?.Invoke(new TranslationStreamChunk(prefix2Short1, prefix2Short1, IsCompleted: false));
                    onDelta?.Invoke(new TranslationStreamChunk(" tiên, hãy khởi chạy", prefix2Short2, IsCompleted: false));
                    prefix2ShortEmitted.TrySetResult();

                    await releasePrefix2Long.Task.WaitAsync(token).ConfigureAwait(false);
                    onDelta?.Invoke(new TranslationStreamChunk(" PostgreSQL và Redis bằng Docker", prefix2Long, IsCompleted: false));
                    return TranslationResult.Succeeded(prefix2Long);
                }

                // Short initial delta from OnFinal must also NOT rewind the displayed provisional translation.
                onDelta?.Invoke(new TranslationStreamChunk(finalShort, finalShort, IsCompleted: false));
                finalShortEmitted.TrySetResult();

                await releaseFinalComplete.Task.WaitAsync(token).ConfigureAwait(false);
                return TranslationResult.Succeeded(finalText);
            },
            maxConcurrency: 2);

        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 80, TargetLanguage = "vi" },
            presenterClock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);

        presenter.SnapshotChanged += (_, snapshot) =>
        {
            string shown = PipelineProbe.TranslationText(snapshot);
            if (!string.IsNullOrEmpty(shown) && snapshot.TranslationLines.All(line => !line.IsSourceFallback))
            {
                lock (observedLengths)
                {
                    observedLengths.Add(shown.Length);
                }
            }

            if (shown == prefix1Text)
            {
                prefix1Shown.TrySetResult();
            }

            if (shown == prefix2Long)
            {
                prefix2Shown.TrySetResult();
            }

            if (shown == finalText)
            {
                finalShown.TrySetResult();
            }
        };

        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: schedulerClock);
        scheduler.TranslationUpdated += e =>
        {
            if (!e.HistoryOnly)
            {
                presenter.UpdateTranslation(new CaptionTranslationUpdate(e.SegmentId, e.Text, e.IsFinal),
                    replaceOlderProvisional: true);
            }
        };

        // 1. Prefix 1 displays its 37-char provisional translation on the overlay.
        const string partial1 = "First, we spin up PostgreSQL and Redi";
        presenter.UpdatePartial(new CaptionPartialUpdate(1, partial1, string.Empty, "en"));
        scheduler.OnPartial(1, partial1, "en");
        await prefix1Shown.Task.WaitAsync(Bound, ct);

        // 2. Prefix 2 supersedes Prefix 1 via punctuation and emits shorter initial deltas: screen must stay at prefix1Text.
        const string partial2 = "First, we spin up PostgreSQL and Redis in Docker Compose,";
        presenter.UpdatePartial(new CaptionPartialUpdate(1, partial2, string.Empty, "en"));
        scheduler.OnPartial(1, partial2, "en");
        await prefix2ShortEmitted.Task.WaitAsync(Bound, ct);

        // Release the longer delta that overtakes prefix1Text and verify smooth forward progression.
        releasePrefix2Long.SetResult();
        await prefix2Shown.Task.WaitAsync(Bound, ct);

        // 3. OnFinal arrives, emits a short delta (must not rewind), then completes cleanly.
        const string finalSource = "First, we spin up PostgreSQL and Redis in Docker Compose so staging matches.";
        presenter.ApplyFinal(new CaptionFinalUpdate(1, finalSource, TimeSpan.Zero, TimeSpan.FromSeconds(3), "en"));
        scheduler.OnFinal(1, finalSource, TimeSpan.Zero, TimeSpan.FromSeconds(3), "en");
        await finalShortEmitted.Task.WaitAsync(Bound, ct);

        releaseFinalComplete.SetResult();
        await finalShown.Task.WaitAsync(Bound, ct);
        await scheduler.WhenProviderCallsDrained().WaitAsync(Bound, ct);

        Assert.Equal(finalText, PipelineProbe.TranslationText(presenter.CurrentSnapshot));
        lock (observedLengths)
        {
            Assert.NotEmpty(observedLengths);
            for (int i = 1; i < observedLengths.Count; i++)
            {
                Assert.True(
                    observedLengths[i] >= observedLengths[i - 1],
                    $"Displayed provisional translation rewound from {observedLengths[i - 1]} to {observedLengths[i]} chars.");
            }
        }
    }

    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public async Task Simultaneous_prefix_retracted_cleanly_when_final_fails_without_fallback(CaptionMode mode)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var schedulerClock = new SchedulerProbe.ClockForScheduler();
        var presenterClock = new PipelineClock();
        var prefixShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retractedAndUnavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var translator = new ScriptedStreamingTranslator(
            (request, onDelta, _) =>
            {
                if (request.IsPartial)
                {
                    onDelta?.Invoke(new TranslationStreamChunk("Khởi chạy PostgreSQL", "Khởi chạy PostgreSQL", IsCompleted: false));
                    return ValueTask.FromResult(TranslationResult.Succeeded("Khởi chạy PostgreSQL"));
                }

                return ValueTask.FromResult(TranslationResult.FailedValidation("Remote response truncated."));
            },
            maxConcurrency: 2);

        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 80, TargetLanguage = "vi" },
            presenterClock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);

        presenter.SnapshotChanged += (_, snapshot) =>
        {
            if (PipelineProbe.TranslationText(snapshot).Contains("Khởi chạy PostgreSQL", StringComparison.Ordinal))
            {
                prefixShown.TrySetResult();
            }

            if (snapshot.Pill.Kind == CaptionPillKind.TranslationUnavailable
                && !PipelineProbe.TranslationText(snapshot).Contains("Khởi chạy PostgreSQL", StringComparison.Ordinal))
            {
                retractedAndUnavailable.TrySetResult();
            }
        };

        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: schedulerClock);
        scheduler.TranslationUpdated += e =>
        {
            if (!e.HistoryOnly)
            {
                presenter.UpdateTranslation(new CaptionTranslationUpdate(e.SegmentId, e.Text, e.IsFinal),
                    replaceOlderProvisional: true);
            }
        };
        scheduler.TranslationUnavailable += e =>
        {
            if (e.IsFinal)
            {
                presenter.SetStatus(CaptionOverlayStatus.TranslationUnavailable, e.Reason.ToString());
            }
        };

        const string partial = "Spin up PostgreSQL right now,";
        presenter.UpdatePartial(new CaptionPartialUpdate(1, partial, string.Empty, "en"));
        scheduler.OnPartial(1, partial, "en");
        await prefixShown.Task.WaitAsync(Bound, ct);

        const string finalSource = "Spin up PostgreSQL right now and verify staging.";
        presenter.ApplyFinal(new CaptionFinalUpdate(1, finalSource, TimeSpan.Zero, TimeSpan.FromSeconds(2), "en"));
        scheduler.OnFinal(1, finalSource, TimeSpan.Zero, TimeSpan.FromSeconds(2), "en");

        await retractedAndUnavailable.Task.WaitAsync(Bound, ct);
        CaptionPresentationSnapshot finalSnapshot = presenter.CurrentSnapshot;
        Assert.DoesNotContain("Khởi chạy PostgreSQL", PipelineProbe.TranslationText(finalSnapshot), StringComparison.Ordinal);
        if (mode == CaptionMode.Dual)
        {
            Assert.All(finalSnapshot.TranslationLines, line => Assert.True(line.IsEmpty));
        }
        else
        {
            Assert.Contains(finalSource, PipelineProbe.TranslationText(finalSnapshot), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Identical_prefix_is_never_translated_twice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new SchedulerProbe.ClockForScheduler();
        var started = Channel.CreateUnbounded<TranslationRequest>();
        var translator = new ScriptedStreamingTranslator(
            (req, _, _) =>
            {
                started.Writer.TryWrite(req);
                return ValueTask.FromResult(TranslationResult.Succeeded("Kiểm tra mức micro"));
            },
            maxConcurrency: 2);

        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: clock);
        var updates = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        scheduler.TranslationUpdated += e => updates.Writer.TryWrite(e);

        scheduler.OnPartial(1, "Check your microphone level", "en");
        TranslationRequest req = await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.True(req.IsPartial);
        Assert.Equal("Check your microphone level", req.SourceText);
        TranslationUpdatedEvent evt = await updates.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.False(evt.IsFinal);
        Assert.Equal("Kiểm tra mức micro", evt.Text);

        // The same prefix again is served from the cache: no new request and no timer.
        scheduler.OnPartial(1, "Check your microphone level", "en");
        clock.Advance(1_000);
        Assert.False(started.Reader.TryPeek(out _));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Remote_prefix_with_no_output_yet_is_replaced_while_young_and_kept_once_old()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new SchedulerProbe.ClockForScheduler();
        var started = Channel.CreateUnbounded<(TranslationRequest Request, CancellationToken Token)>();
        var cancelledSources = Channel.CreateUnbounded<string>();

        var translator = new ScriptedStreamingTranslator(
            async (req, _, token) =>
            {
                started.Writer.TryWrite((req, token));
                if (req.IsPartial)
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelledSources.Writer.TryWrite(req.SourceText);
                        throw;
                    }
                }

                return TranslationResult.Succeeded("Bản dịch hoàn chỉnh.");
            },
            maxConcurrency: 2);

        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: clock);
        var updates = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        scheduler.TranslationUpdated += e => updates.Writer.TryWrite(e);

        // 1. A committed prefix starts at once.
        scheduler.OnPartial(1, "First spin up PostgreSQL and Redis", "en");
        var first = await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal("First spin up PostgreSQL and Redis", first.Request.SourceText);

        // 2. A newer prefix while the first is young and silent replaces it.
        scheduler.OnPartial(1, "First spin up PostgreSQL and Redis in Docker Compose,", "en");
        Assert.True(first.Token.IsCancellationRequested);
        Assert.Equal("First spin up PostgreSQL and Redis", await cancelledSources.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct));
        var second = await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.Equal("First spin up PostgreSQL and Redis in Docker Compose,", second.Request.SourceText);

        // 3. The final of the segment replaces a young silent prefix too, and is delivered.
        scheduler.OnFinal(1, "First spin up PostgreSQL and Redis in Docker Compose so staging matches.", TimeSpan.Zero, TimeSpan.FromSeconds(3), "en");
        Assert.True(second.Token.IsCancellationRequested);
        Assert.Equal("First spin up PostgreSQL and Redis in Docker Compose,", await cancelledSources.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct));
        var finalReq = await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.False(finalReq.Request.IsPartial);
        TranslationUpdatedEvent finalEvt = await updates.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.True(finalEvt.IsFinal);
        Assert.Equal(1, finalEvt.SegmentId);

        // 4. A prefix older than the cancel window keeps running while the next segment uses the free slot.
        scheduler.OnPartial(2, "Next we deploy the container image,", "en");
        var seg2Prefix = await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        clock.Advance((int)TranslationScheduler.RemoteCancelWindow.TotalMilliseconds);
        scheduler.OnPartial(3, "Wait a moment", "en");
        Assert.False(seg2Prefix.Token.IsCancellationRequested);
        Assert.Equal("Wait a moment", (await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct)).Request.SourceText);
        Assert.False(cancelledSources.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task Non_streaming_local_translator_translates_a_committed_prefix_at_once()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new SchedulerProbe.ClockForScheduler();
        var calls = new ProviderCalls();
        var fake = new FakeTranslator(new TranslatorCapabilities(TranslatorKind.Local, canAffordPartials: false, maxConcurrency: 1), clock);
        var gated = new GatedTranslator(fake, calls);

        await using var scheduler = new TranslationScheduler(gated, "vi", timeProvider: clock);
        var updates = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        scheduler.TranslationUpdated += e => updates.Writer.TryWrite(e);

        // No debounce and no affordability gate: the prefix is translated without any clock advance.
        scheduler.OnPartial(1, "First, spin up PostgreSQL and Redis in Docker.", "en");
        TranslationUpdatedEvent evt = await updates.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
        Assert.False(evt.IsFinal);
        Assert.Equal(1, fake.CallCount);
        Assert.Equal(0, clock.ActiveTimers);
    }

    private sealed class ScriptedStreamingTranslator(
        Func<TranslationRequest, Action<TranslationStreamChunk>?, CancellationToken, ValueTask<TranslationResult>> handler,
        bool canAffordPartials = true,
        int maxConcurrency = 1) : IStreamingTranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Remote, canAffordPartials, maxConcurrency);

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
            TranslateStreamingAsync(request, null, cancellationToken);

        public ValueTask<TranslationResult> TranslateStreamingAsync(
            TranslationRequest request,
            Action<TranslationStreamChunk>? onDelta,
            CancellationToken cancellationToken = default) =>
            handler(request, onDelta, cancellationToken);
    }
}
