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
