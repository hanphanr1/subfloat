using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Primitives;

public sealed class FallbackTranslatorTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Primary_success_returns_primary_result_without_touching_fallback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int fallbackCalls = 0;
        var primary = new DelegateTranslator(TranslatorKind.Remote, (_, _) =>
            ValueTask.FromResult(TranslationResult.Succeeded("Xin chào từ máy chủ.")));
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
        {
            fallbackCalls++;
            return ValueTask.FromResult(TranslationResult.Succeeded("Xin chào cục bộ."));
        });

        using var translator = new FallbackTranslator(primary, fallback);
        TranslationResult result = await translator.TranslateAsync(new TranslationRequest("Hello.", "en", "vi"), ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("Xin chào từ máy chủ.", result.Text);
        Assert.Equal(0, fallbackCalls);
        Assert.False(translator.IsUsingFallback);
        Assert.Equal(0, translator.ConsecutivePrimaryFailures);
    }

    [Fact]
    public async Task Primary_timeout_over_2_5s_falls_back_to_local_and_recovers_after_backoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        int primaryCalls = 0;
        int fallbackCalls = 0;
        bool hangPrimary = true;
        var primaryEntered = new SemaphoreSlim(0);

        var primary = new DelegateTranslator(TranslatorKind.Remote, async (_, token) =>
        {
            primaryCalls++;
            if (hangPrimary)
            {
                primaryEntered.Release();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }

            return TranslationResult.Succeeded("Bản dịch chất lượng cao đã phục hồi.");
        });

        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
        {
            fallbackCalls++;
            return ValueTask.FromResult(TranslationResult.Succeeded("Bản dịch cục bộ."));
        });

        using var translator = new FallbackTranslator(
            primary,
            fallback,
            primaryTimeout: FallbackTranslator.DefaultPrimaryTimeout,
            initialBackoff: TimeSpan.FromSeconds(5),
            maxBackoff: TimeSpan.FromSeconds(30),
            timeProvider: time);

        // 1. Primary stalls > 2.5 s -> cancels primary and returns local fallback.
        ValueTask<TranslationResult> pending = translator.TranslateAsync(new TranslationRequest("Line one.", "en", "vi"), ct);
        Assert.True(await primaryEntered.WaitAsync(Bound, ct));
        time.Advance(TimeSpan.FromMilliseconds(2_500));

        TranslationResult first = await pending.AsTask().WaitAsync(Bound, ct);
        Assert.True(first.IsSuccess);
        Assert.Equal("Bản dịch cục bộ.", first.Text);
        Assert.True(translator.IsUsingFallback);
        Assert.Equal(1, translator.ConsecutivePrimaryFailures);
        Assert.Equal(1, primaryCalls);
        Assert.Equal(1, fallbackCalls);

        // 2. Within 5 s cooldown -> goes straight to fallback without calling primary again.
        time.Advance(TimeSpan.FromSeconds(2));
        TranslationResult duringCooldown = await translator.TranslateAsync(new TranslationRequest("Line two.", "en", "vi"), ct);
        Assert.Equal("Bản dịch cục bộ.", duringCooldown.Text);
        Assert.Equal(1, primaryCalls);
        Assert.Equal(2, fallbackCalls);

        // 3. After 5 s cooldown -> half-open probe succeeds and restores primary!
        hangPrimary = false;
        time.Advance(TimeSpan.FromSeconds(4));
        TranslationResult recovered = await translator.TranslateAsync(new TranslationRequest("Line three.", "en", "vi"), ct);
        Assert.Equal("Bản dịch chất lượng cao đã phục hồi.", recovered.Text);
        Assert.False(translator.IsUsingFallback);
        Assert.Equal(0, translator.ConsecutivePrimaryFailures);
        Assert.Equal(2, primaryCalls);
        Assert.Equal(2, fallbackCalls);
    }

    [Fact]
    public async Task Primary_network_or_http_exception_falls_back_and_exponential_backoff_is_bounded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        int primaryCalls = 0;

        var primary = new DelegateTranslator(TranslatorKind.Remote, (_, _) =>
        {
            primaryCalls++;
            throw new InvalidOperationException("Simulated HTTP 502 failure");
        });
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
            ValueTask.FromResult(TranslationResult.Succeeded("Dịch ngoại tuyến.")));

        using var translator = new FallbackTranslator(
            primary,
            fallback,
            initialBackoff: TimeSpan.FromSeconds(5),
            maxBackoff: TimeSpan.FromSeconds(15),
            timeProvider: time);

        // Failure 1 -> backoff 5 s.
        TranslationResult r1 = await translator.TranslateAsync(new TranslationRequest("A.", "en", "vi"), ct);
        Assert.Equal("Dịch ngoại tuyến.", r1.Text);
        Assert.Equal(1, primaryCalls);

        // At +4 s still in backoff -> routed directly to fallback.
        time.Advance(TimeSpan.FromSeconds(4));
        await translator.TranslateAsync(new TranslationRequest("B.", "en", "vi"), ct);
        Assert.Equal(1, primaryCalls);

        // At +5 s -> Failure 2 -> backoff 10 s.
        time.Advance(TimeSpan.FromSeconds(1));
        await translator.TranslateAsync(new TranslationRequest("C.", "en", "vi"), ct);
        Assert.Equal(2, primaryCalls);

        // At +9 s still in backoff -> routed directly to fallback.
        time.Advance(TimeSpan.FromSeconds(9));
        await translator.TranslateAsync(new TranslationRequest("D.", "en", "vi"), ct);
        Assert.Equal(2, primaryCalls);

        // At +10 s -> Failure 3 -> backoff capped at 15 s (not 20 s).
        time.Advance(TimeSpan.FromSeconds(1));
        await translator.TranslateAsync(new TranslationRequest("E.", "en", "vi"), ct);
        Assert.Equal(3, primaryCalls);

        time.Advance(TimeSpan.FromSeconds(15));
        await translator.TranslateAsync(new TranslationRequest("F.", "en", "vi"), ct);
        Assert.Equal(4, primaryCalls);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_without_falling_back_or_tripping_backoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int fallbackCalls = 0;
        var entered = new SemaphoreSlim(0);

        var primary = new DelegateTranslator(TranslatorKind.Remote, async (_, token) =>
        {
            entered.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return TranslationResult.Succeeded("unreachable");
        });
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
        {
            fallbackCalls++;
            return ValueTask.FromResult(TranslationResult.Succeeded("fallback"));
        });

        using var translator = new FallbackTranslator(primary, fallback);
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        ValueTask<TranslationResult> pending = translator.TranslateAsync(new TranslationRequest("Cancel me.", "en", "vi"), callerCts.Token);
        Assert.True(await entered.WaitAsync(Bound, ct));
        callerCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending.AsTask().WaitAsync(Bound, ct));
        Assert.Equal(0, fallbackCalls);
        Assert.Equal(0, translator.ConsecutivePrimaryFailures);
        Assert.False(translator.IsUsingFallback);
    }

    [Fact]
    public async Task Streaming_fallback_emits_completed_chunk_when_primary_fails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var primary = new DelegateTranslator(TranslatorKind.Remote, (_, _) =>
            ValueTask.FromResult(TranslationResult.Unavailable("remote down")));
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
            ValueTask.FromResult(TranslationResult.Succeeded("Bản dịch dự phòng.")));

        using var translator = new FallbackTranslator(primary, fallback);
        var chunks = new List<TranslationStreamChunk>();

        TranslationResult result = await translator.TranslateStreamingAsync(
            new TranslationRequest("Fallback line.", "en", "vi"),
            chunks.Add,
            ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("Bản dịch dự phòng.", result.Text);
        TranslationStreamChunk chunk = Assert.Single(chunks);
        Assert.True(chunk.IsCompleted);
        Assert.Equal("Bản dịch dự phòng.", chunk.AccumulatedText);
    }

    [Fact]
    public async Task DisposeAsync_disposes_owned_primary_and_fallback_translators()
    {
        var primary = new DisposableTranslator();
        var fallback = new DisposableTranslator();
        var wrapper = new FallbackTranslator(primary, fallback, ownsTranslators: true);

        await wrapper.DisposeAsync();
        await wrapper.DisposeAsync();

        Assert.Equal(1, primary.DisposedCount);
        Assert.Equal(1, fallback.DisposedCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await wrapper.TranslateAsync(new TranslationRequest("Hi", "en", "vi"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Streaming_slow_ttft_over_2_5s_falls_back_to_local()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var entered = new SemaphoreSlim(0);

        var primary = new StreamingDelegateTranslator(async (_, _, token) =>
        {
            entered.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return TranslationResult.Succeeded("unreachable");
        });
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
            ValueTask.FromResult(TranslationResult.Succeeded("Dịch dự phòng TTFT.")));

        using var translator = new FallbackTranslator(primary, fallback, timeProvider: time);
        ValueTask<TranslationResult> pending = translator.TranslateStreamingAsync(
            new TranslationRequest("Hello slow stream.", "en", "vi"),
            onDelta: null,
            ct);

        Assert.True(await entered.WaitAsync(Bound, ct));
        time.Advance(TimeSpan.FromMilliseconds(2_500));

        TranslationResult result = await pending.AsTask().WaitAsync(Bound, ct);
        Assert.True(result.IsSuccess);
        Assert.Equal("Dịch dự phòng TTFT.", result.Text);
        Assert.True(translator.IsUsingFallback);
        Assert.Equal(1, translator.ConsecutivePrimaryFailures);
    }

    [Fact]
    public async Task Streaming_fast_ttft_with_steady_tokens_finishing_at_3_2s_succeeds_without_fallback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var step1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step1Entered = new SemaphoreSlim(0);
        var step2Entered = new SemaphoreSlim(0);
        var step3Entered = new SemaphoreSlim(0);
        int fallbackCalls = 0;

        var primary = new StreamingDelegateTranslator(async (_, onDelta, token) =>
        {
            step1Entered.Release();
            await step1.Task.WaitAsync(token).ConfigureAwait(false);
            onDelta?.Invoke(new TranslationStreamChunk("Xin ", "Xin ", IsCompleted: false));

            step2Entered.Release();
            await step2.Task.WaitAsync(token).ConfigureAwait(false);
            onDelta?.Invoke(new TranslationStreamChunk("chào ", "Xin chào ", IsCompleted: false));

            step3Entered.Release();
            await step3.Task.WaitAsync(token).ConfigureAwait(false);
            onDelta?.Invoke(new TranslationStreamChunk("mọi người.", "Xin chào mọi người.", IsCompleted: true));
            return TranslationResult.Succeeded("Xin chào mọi người.");
        });
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
        {
            fallbackCalls++;
            return ValueTask.FromResult(TranslationResult.Succeeded("fallback"));
        });

        using var translator = new FallbackTranslator(primary, fallback, timeProvider: time);
        var deltas = new List<TranslationStreamChunk>();
        ValueTask<TranslationResult> pending = translator.TranslateStreamingAsync(
            new TranslationRequest("Hello everyone on this stream.", "en", "vi"),
            deltas.Add,
            ct);

        // First visible token at 0.5 s (well under 2.5 s TTFT).
        Assert.True(await step1Entered.WaitAsync(Bound, ct));
        time.Advance(TimeSpan.FromMilliseconds(500));
        step1.SetResult();

        // Second visible token at 1.8 s (+1.3 s gap).
        Assert.True(await step2Entered.WaitAsync(Bound, ct));
        time.Advance(TimeSpan.FromMilliseconds(1_300));
        step2.SetResult();

        // Final token at 3.2 s (+1.4 s gap, total 3.2 s > 2.5 s but < 8 s ceiling).
        Assert.True(await step3Entered.WaitAsync(Bound, ct));
        time.Advance(TimeSpan.FromMilliseconds(1_400));
        step3.SetResult();

        TranslationResult result = await pending.AsTask().WaitAsync(Bound, ct);
        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Xin chào mọi người.", result.Text);
        Assert.Equal(0, fallbackCalls);
        Assert.False(translator.IsUsingFallback);
        Assert.Equal(0, translator.ConsecutivePrimaryFailures);
        Assert.Equal(3, deltas.Count);
    }

    [Fact]
    public async Task Streaming_mid_stream_stall_over_2_5s_retracts_partial_and_falls_back()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var afterFirstDelta = new SemaphoreSlim(0);

        var primary = new StreamingDelegateTranslator(async (_, onDelta, token) =>
        {
            onDelta?.Invoke(new TranslationStreamChunk("Xin ", "Xin ", IsCompleted: false));
            afterFirstDelta.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return TranslationResult.Succeeded("unreachable");
        });
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
            ValueTask.FromResult(TranslationResult.Succeeded("Dịch sau khi đứng luồng.")));

        using var translator = new FallbackTranslator(primary, fallback, timeProvider: time);
        var deltas = new List<TranslationStreamChunk>();
        ValueTask<TranslationResult> pending = translator.TranslateStreamingAsync(
            new TranslationRequest("Mid stream stall.", "en", "vi"),
            deltas.Add,
            ct);

        Assert.True(await afterFirstDelta.WaitAsync(Bound, ct));
        time.Advance(TimeSpan.FromMilliseconds(2_500));

        TranslationResult result = await pending.AsTask().WaitAsync(Bound, ct);
        Assert.True(result.IsSuccess);
        Assert.Equal("Dịch sau khi đứng luồng.", result.Text);
        Assert.True(translator.IsUsingFallback);
        Assert.Contains(deltas, d => d.IsRetraction && d.AccumulatedText == string.Empty);
        Assert.Equal("Dịch sau khi đứng luồng.", deltas[^1].AccumulatedText);
    }

    [Fact]
    public async Task Lazy_fallback_is_unloaded_after_consecutive_primary_successes_following_recovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        bool primaryHealthy = false;
        int unloadCalls = 0;

        var primary = new DelegateTranslator(TranslatorKind.Remote, (_, _) =>
            primaryHealthy
                ? ValueTask.FromResult(TranslationResult.Succeeded("Bản dịch từ máy chủ."))
                : ValueTask.FromResult(TranslationResult.Unavailable("offline")));
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
            ValueTask.FromResult(TranslationResult.Succeeded("Bản dịch cục bộ.")));

        using var translator = new FallbackTranslator(
            primary,
            fallback,
            initialBackoff: TimeSpan.FromSeconds(5),
            timeProvider: time,
            unloadFallbackAsync: _ =>
            {
                unloadCalls++;
                return ValueTask.CompletedTask;
            },
            fallbackUnloadSuccessThreshold: 5);

        // Trigger fallback once.
        TranslationResult fb = await translator.TranslateAsync(new TranslationRequest("Segment 0.", "en", "vi"), ct);
        Assert.Equal("Bản dịch cục bộ.", fb.Text);
        Assert.Equal(0, unloadCalls);

        // Primary recovers after backoff.
        primaryHealthy = true;
        time.Advance(TimeSpan.FromSeconds(6));

        for (int i = 1; i <= 4; i++)
        {
            TranslationResult ok = await translator.TranslateAsync(new TranslationRequest($"Segment {i}.", "en", "vi"), ct);
            Assert.Equal("Bản dịch từ máy chủ.", ok.Text);
            Assert.Equal(0, unloadCalls);
        }

        // 5th consecutive primary success unloads the idle fallback once.
        TranslationResult fifth = await translator.TranslateAsync(new TranslationRequest("Segment 5.", "en", "vi"), ct);
        Assert.Equal("Bản dịch từ máy chủ.", fifth.Text);
        Assert.Equal(1, unloadCalls);

        // Further successes do NOT repeatedly call unload until fallback is used again.
        for (int i = 6; i <= 11; i++)
        {
            await translator.TranslateAsync(new TranslationRequest($"Segment {i}.", "en", "vi"), ct);
        }

        Assert.Equal(1, unloadCalls);
    }

    [Fact]
    public async Task Lazy_fallback_unload_is_deferred_while_another_fallback_call_is_in_flight()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        bool primaryHealthy = false;
        int unloadCalls = 0;
        var fallbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var primary = new DelegateTranslator(TranslatorKind.Remote, (_, _) =>
            primaryHealthy
                ? ValueTask.FromResult(TranslationResult.Succeeded("Bản dịch từ máy chủ."))
                : ValueTask.FromResult(TranslationResult.Unavailable("offline")));
        var fallback = new DelegateTranslator(TranslatorKind.Local, async (_, token) =>
        {
            fallbackEntered.TrySetResult();
            await releaseFallback.Task.WaitAsync(token).ConfigureAwait(false);
            return TranslationResult.Succeeded("Bản dịch cục bộ đang chạy.");
        });

        using var translator = new FallbackTranslator(
            primary,
            fallback,
            initialBackoff: TimeSpan.FromSeconds(5),
            timeProvider: time,
            unloadFallbackAsync: _ =>
            {
                unloadCalls++;
                return ValueTask.CompletedTask;
            },
            fallbackUnloadSuccessThreshold: 5);

        // Start call A which fails primary and pauses mid-flight inside the fallback translator.
        ValueTask<TranslationResult> inFlightFallback = translator.TranslateAsync(
            new TranslationRequest("In-flight fallback segment.", "en", "vi"),
            ct);
        await fallbackEntered.Task.WaitAsync(Bound, ct);

        // Primary recovers and completes 5 consecutive successes while call A is STILL inside fallback.
        primaryHealthy = true;
        time.Advance(TimeSpan.FromSeconds(6));
        for (int i = 1; i <= 5; i++)
        {
            TranslationResult ok = await translator.TranslateAsync(new TranslationRequest($"Primary {i}.", "en", "vi"), ct);
            Assert.Equal("Bản dịch từ máy chủ.", ok.Text);
        }

        // Unload must NOT fire while call A is still using the fallback.
        Assert.Equal(0, unloadCalls);

        // Once call A completes, the next primary success performs the deferred unload exactly once.
        releaseFallback.SetResult();
        TranslationResult fallbackResult = await inFlightFallback.AsTask().WaitAsync(Bound, ct);
        Assert.Equal("Bản dịch cục bộ đang chạy.", fallbackResult.Text);
        Assert.Equal(0, unloadCalls);

        TranslationResult afterRelease = await translator.TranslateAsync(new TranslationRequest("Primary 6.", "en", "vi"), ct);
        Assert.Equal("Bản dịch từ máy chủ.", afterRelease.Text);
        Assert.Equal(1, unloadCalls);
    }

    [Fact]
    public async Task Streaming_hard_ceiling_falls_back_without_recording_outage_when_tokens_keep_arriving()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var deltaReady = new SemaphoreSlim(0);
        TaskCompletionSource[] gates = Enumerable.Range(0, 5)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();

        var primary = new StreamingDelegateTranslator(async (_, onDelta, token) =>
        {
            string accumulated = string.Empty;
            for (int i = 0; i < gates.Length; i++)
            {
                await gates[i].Task.WaitAsync(token).ConfigureAwait(false);
                string piece = $"phần{i + 1} ";
                accumulated += piece;
                onDelta?.Invoke(new TranslationStreamChunk(piece, accumulated, IsCompleted: false));
                deltaReady.Release();
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return TranslationResult.Succeeded("unreachable");
        });
        var fallback = new DelegateTranslator(TranslatorKind.Local, (_, _) =>
            ValueTask.FromResult(TranslationResult.Succeeded("Bản dịch dự phòng sau giới hạn 8 giây.")));

        using var translator = new FallbackTranslator(primary, fallback, timeProvider: time);
        var deltas = new List<TranslationStreamChunk>();
        ValueTask<TranslationResult> pending = translator.TranslateStreamingAsync(
            new TranslationRequest("Very long steady stream exceeding hard ceiling.", "en", "vi"),
            deltas.Add,
            ct);

        // Emit 5 steady tokens at 1.5 s intervals (total 7.5 s, always inside the 2.5 s idle-gap watchdog).
        for (int i = 0; i < gates.Length; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(1_500));
            gates[i].SetResult();
            Assert.True(await deltaReady.WaitAsync(Bound, ct));
        }

        // Advance another 600 ms (total 8.1 s > 8.0 s hard ceiling, still < 2.5 s since last delta).
        time.Advance(TimeSpan.FromMilliseconds(600));

        TranslationResult result = await pending.AsTask().WaitAsync(Bound, ct);
        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Bản dịch dự phòng sau giới hạn 8 giây.", result.Text);
        Assert.Equal(0, translator.ConsecutivePrimaryFailures);
        Assert.False(translator.IsUsingFallback);
        Assert.Contains(deltas, d => d.IsRetraction && d.AccumulatedText == string.Empty);
    }

    private sealed class StreamingDelegateTranslator(
        Func<TranslationRequest, Action<TranslationStreamChunk>?, CancellationToken, ValueTask<TranslationResult>> handler) : IStreamingTranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Remote, canAffordPartials: true, maxConcurrency: 2);

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
            TranslateStreamingAsync(request, null, cancellationToken);

        public ValueTask<TranslationResult> TranslateStreamingAsync(
            TranslationRequest request,
            Action<TranslationStreamChunk>? onDelta,
            CancellationToken cancellationToken = default) =>
            handler(request, onDelta, cancellationToken);
    }

    private sealed class DelegateTranslator(
        TranslatorKind kind,
        Func<TranslationRequest, CancellationToken, ValueTask<TranslationResult>> handler) : ITranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new(kind, canAffordPartials: true, maxConcurrency: kind == TranslatorKind.Remote ? 2 : 1);

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
            handler(request, cancellationToken);
    }

    private sealed class DisposableTranslator : ITranslator, IAsyncDisposable
    {
        public int DisposedCount { get; private set; }

        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(TranslationResult.Succeeded("ok"));

        public ValueTask DisposeAsync()
        {
            DisposedCount++;
            return ValueTask.CompletedTask;
        }
    }
}
