using System.Threading.Channels;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class TranslationSchedulerStreamingTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Rolling_context_window_of_three_passes_three_previous_finals_in_order()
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

        for (int i = 1; i <= 4; i++)
        {
            scheduler.OnFinal(i, $"segment {i}", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");
            TranslationUpdatedEvent evt = await done.Reader.ReadAsync(ct).AsTask().WaitAsync(Bound, ct);
            Assert.True(evt.IsFinal);
        }

        Assert.Equal(4, captured.Count);
        Assert.Empty(captured[0].ContextFinals);
        Assert.Equal(["segment 1"], captured[1].ContextFinals);
        Assert.Equal(["segment 1", "segment 2"], captured[2].ContextFinals);
        Assert.Equal(["segment 1", "segment 2", "segment 3"], captured[3].ContextFinals);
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

    private sealed class ScriptedStreamingTranslator(
        Func<TranslationRequest, Action<TranslationStreamChunk>?, CancellationToken, ValueTask<TranslationResult>> handler) : IStreamingTranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Remote, canAffordPartials: true, maxConcurrency: 1);

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
            TranslateStreamingAsync(request, null, cancellationToken);

        public ValueTask<TranslationResult> TranslateStreamingAsync(
            TranslationRequest request,
            Action<TranslationStreamChunk>? onDelta,
            CancellationToken cancellationToken = default) =>
            handler(request, onDelta, cancellationToken);
    }
}
