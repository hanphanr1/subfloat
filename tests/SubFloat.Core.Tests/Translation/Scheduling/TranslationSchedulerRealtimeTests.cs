using System.Threading.Channels;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

/// <summary>
/// Continuous speech drives translation from committed prefixes: the translation line keeps up with talk that has
/// no pauses, on a slow local model and on a streaming remote one, without wasting calls.
/// </summary>
public sealed class TranslationSchedulerRealtimeTests
{
    /// <summary>
    /// Acceptance 5: prefixes every 300 ms against a 900 ms local translator. Never more than one call, none cancelled,
    /// a translation update at least every 2.5 s, and the final of unchanged text costs no call.
    /// </summary>
    [Fact]
    public async Task Local_prefixes_every_300_ms_update_the_translation_every_two_and_a_half_seconds_with_one_call()
    {
        int inFlight = 0;
        int peak = 0;
        SchedulerProbe? owner = null;
        var parked = new List<(DateTimeOffset Due, TaskCompletionSource Release)>();
        await using var probe = new SchedulerProbe(gate: (_, token) =>
        {
            InterlockedMax(ref peak, Interlocked.Increment(ref inFlight));
            var release = SchedulerProbe.Gate();
            lock (parked)
            {
                parked.Add((owner!.Clock.GetUtcNow() + TimeSpan.FromMilliseconds(900), release));
            }

            return FinishAsync(release.Task, token);
        });
        owner = probe;
        var updates = new List<DateTimeOffset>();
        probe.Scheduler.TranslationUpdated += update =>
        {
            if (!update.IsFinal)
            {
                lock (updates)
                {
                    updates.Add(probe.Clock.GetUtcNow());
                }
            }
        };

        int UpdateCount()
        {
            lock (updates)
            {
                return updates.Count;
            }
        }

        // Moves time on by 100 ms, finishes every 900 ms call that is due and lets the scheduler act on each result.
        void Step()
        {
            probe.Clock.Advance(100);
            Settle(probe);
            while (true)
            {
                TaskCompletionSource? due = null;
                lock (parked)
                {
                    int index = parked.FindIndex(call => call.Due <= probe.Clock.GetUtcNow());
                    if (index >= 0)
                    {
                        due = parked[index].Release;
                        parked.RemoveAt(index);
                    }
                }

                if (due is null)
                {
                    return;
                }

                int before = UpdateCount();
                due.SetResult();
                Assert.True(SpinWait.SpinUntil(() => UpdateCount() > before, PipelineTimeout), "the finished prefix was shown");
                Settle(probe);
            }
        }

        async Task FinishAsync(Task release, CancellationToken token)
        {
            try
            {
                await release.WaitAsync(token);
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        DateTimeOffset started = probe.Clock.GetUtcNow();
        var words = new List<string>();
        for (int step = 0; step < 200; step++)
        {
            if (step % 3 == 0)
            {
                words.Add("w" + step);
                probe.Partial(1, string.Join(' ', words));
                Settle(probe);
            }

            Step();
        }

        // Let the last pending prefix finish, then the final of the same words is a cache hit.
        for (int step = 0; step < 40; step++)
        {
            Step();
        }

        int calls = probe.Translator.CallCount;
        string lastTranslated = probe.Translator.Calls[^1].Request.SourceText;
        probe.Final(1, lastTranslated + ".");
        var final = await probe.Next();
        while (!final.IsFinal)
        {
            final = await probe.Next();
        }

        Assert.Equal("[vi] " + lastTranslated, final.Text);

        // The final is a cache hit. 900 ms local calls fit the refinement budget, so only a sentence refinement may follow.
        Assert.All(probe.Translator.Calls.Skip(calls), static call => Assert.True(call.Request.IsRefinement));
        Assert.Equal(1, Volatile.Read(ref peak));
        Assert.DoesNotContain(probe.Translator.Calls, static call => call.WasCancelled);

        lock (updates)
        {
            Assert.True(updates.Count >= 10, $"only {updates.Count} prefix translations in 20 s");
            Assert.True(updates[0] - started <= TimeSpan.FromSeconds(2.5));
            for (int i = 1; i < updates.Count; i++)
            {
                Assert.True(updates[i] - updates[i - 1] <= TimeSpan.FromSeconds(2.5),
                    $"no translation update between {updates[i - 1] - started} and {updates[i] - started}");
            }
        }
    }

    /// <summary>
    /// Acceptance 6: a streaming remote translator streams tokens into the provisional line; a prefix that has produced
    /// tokens is never cancelled, neither by newer prefixes nor by the final of its segment.
    /// </summary>
    [Fact]
    public async Task Remote_prefix_that_streams_tokens_is_never_cancelled()
    {
        var clock = new SchedulerProbe.ClockForScheduler();
        var translator = new GatedStreamingTranslator();
        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: clock);
        var previews = 0;
        var finals = new List<TranslationUpdatedEvent>();
        var finalShown = SchedulerProbe.Gate();
        scheduler.TranslationUpdated += update =>
        {
            if (update.IsFinal)
            {
                lock (finals)
                {
                    finals.Add(update);
                }

                finalShown.TrySetResult();
            }
            else if (update.Text.Length > 0)
            {
                Interlocked.Increment(ref previews);
            }
        };

        scheduler.OnPartial(1, "w0 w1 w2", "en");
        GatedStreamingTranslator.Call first = await translator.NextAsync();
        Assert.Equal("w0 w1 w2", first.Request.SourceText);
        Settle(scheduler);
        Assert.Equal(1, Volatile.Read(ref previews));

        // Newer prefixes while the first streams: the streaming call is kept, the newest prefix waits.
        scheduler.OnPartial(1, "w0 w1 w2 w3", "en");
        scheduler.OnPartial(1, "w0 w1 w2 w3 w4 w5", "en");
        first.Release();
        GatedStreamingTranslator.Call second = await translator.NextAsync();
        Assert.Equal("w0 w1 w2 w3 w4 w5", second.Request.SourceText);
        Assert.Equal(1, translator.Peak);

        // The final of the segment takes the reserved slot and leaves the streaming prefix running.
        scheduler.OnFinal(1, "w0 w1 w2 w3 w4 w5 end.", TimeSpan.Zero, TimeSpan.FromSeconds(6), "en");
        GatedStreamingTranslator.Call final = await translator.NextAsync();
        Assert.False(final.Request.IsPartial);
        Assert.Equal(2, translator.Peak);

        final.Release();
        second.Release();
        await SchedulerProbe.Within(scheduler.WhenProviderCallsDrained());
        await SchedulerProbe.Within(finalShown.Task);
        Settle(scheduler);

        Assert.Single(finals);
        Assert.Equal(3, translator.Calls);
        Assert.True(Volatile.Read(ref previews) >= 2, $"only {previews} streamed previews");
        Assert.Equal(0, translator.CancelledAfterTokens);
    }

    private static readonly TimeSpan PipelineTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Waits until the dispatch loop is idle: every call it decided on has reached the translator.</summary>
    private static void Settle(SchedulerProbe probe) => Settle(probe.Scheduler);

    private static void Settle(TranslationScheduler scheduler) =>
        Assert.True(SpinWait.SpinUntil(() => !scheduler.IsDispatching, PipelineTimeout), "the scheduler settled");

    private static void InterlockedMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    /// <summary>Streams a first token at once, then finishes when the test releases the call.</summary>
    private sealed class GatedStreamingTranslator : IStreamingTranslator
    {
        private readonly Channel<Call> calls = Channel.CreateUnbounded<Call>();
        private int callCount;
        private int active;
        private int peak;
        private int cancelledAfterTokens;

        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Remote, canAffordPartials: true, maxConcurrency: 2);

        public bool SupportsStreaming => true;

        public int Calls => Volatile.Read(ref callCount);

        public int Peak => Volatile.Read(ref peak);

        public int CancelledAfterTokens => Volatile.Read(ref cancelledAfterTokens);

        public Task<Call> NextAsync() => SchedulerProbe.Within(calls.Reader.ReadAsync().AsTask());

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
            TranslateStreamingAsync(request, null, cancellationToken);

        public async ValueTask<TranslationResult> TranslateStreamingAsync(
            TranslationRequest request, Action<TranslationStreamChunk>? onDelta, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref callCount);
            InterlockedMax(ref peak, Interlocked.Increment(ref active));
            try
            {
                onDelta?.Invoke(new TranslationStreamChunk("Bản ", "Bản", IsCompleted: false));
                var call = new Call(request);
                calls.Writer.TryWrite(call);
                try
                {
                    await call.Released.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref cancelledAfterTokens);
                    throw;
                }

                string text = "Bản dịch " + request.SourceText;
                onDelta?.Invoke(new TranslationStreamChunk(text, text, IsCompleted: false));
                return TranslationResult.Succeeded(text);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        public sealed class Call(TranslationRequest request)
        {
            private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TranslationRequest Request { get; } = request;

            public Task Released => released.Task;

            public void Release() => released.TrySetResult();
        }
    }
}
