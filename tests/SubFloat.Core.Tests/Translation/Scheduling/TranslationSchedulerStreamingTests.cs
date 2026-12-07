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
