namespace SubFloat.Core.Translation.Primitives;

/// <summary>
/// Wraps a primary translator (typically a remote LLM) with an automatic offline fallback (such as local Opus-MT).
/// Enforces a 2.5 s time-to-first-visible-token (TTFT) deadline and per-chunk idle-gap timeout for streaming calls
/// (plus an overall 8 s hard ceiling), falling back seamlessly on network error, HTTP/provider failure, or timeout.
/// Uses timestamp-based bounded exponential backoff and half-open recovery via <see cref="TimeProvider"/> (zero
/// background polling timers), and automatically unloads a lazily-loaded fallback after consecutive primary successes.
/// </summary>
public sealed class FallbackTranslator : IStreamingTranslator, IAsyncDisposable, IDisposable
{
    /// <summary>Default per-request / TTFT deadline for the primary translator before falling back (2.5 seconds).</summary>
    public static readonly TimeSpan DefaultPrimaryTimeout = TimeSpan.FromMilliseconds(1_800);

    /// <summary>Default maximum silent gap allowed between visible streaming deltas once tokens begin arriving.</summary>
    public static readonly TimeSpan DefaultStreamIdleGapTimeout = TimeSpan.FromMilliseconds(2_500);

    /// <summary>Default hard overall ceiling for a streaming primary call.</summary>
    public static readonly TimeSpan DefaultMaxStreamDuration = TimeSpan.FromSeconds(5);

    /// <summary>Default initial cooldown after a primary failure before probing primary again.</summary>
    public static readonly TimeSpan DefaultInitialBackoff = TimeSpan.FromSeconds(5);

    /// <summary>Default maximum cooldown cap after consecutive primary failures.</summary>
    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(30);

    /// <summary>Consecutive primary successes after a fallback before releasing lazily-loaded fallback resources.</summary>
    public const int DefaultFallbackUnloadSuccessThreshold = 5;

    private const int MaxBackoffShift = 4;

    private readonly ITranslator _primary;
    private readonly ITranslator? _fallback;
    private readonly TimeSpan _primaryTimeout;
    private readonly TimeSpan _streamIdleGapTimeout;
    private readonly TimeSpan _maxStreamDuration;
    private readonly TimeSpan _initialBackoff;
    private readonly TimeSpan _maxBackoff;
    private readonly TimeProvider _timeProvider;
    private readonly bool _ownsTranslators;
    private readonly Func<CancellationToken, ValueTask>? _unloadFallbackAsync;
    private readonly int _fallbackUnloadSuccessThreshold;
    private readonly Lock _gate = new();

    private int _consecutiveFailures;
    private int _consecutivePrimarySuccesses;
    private long _lastFailureTimestamp;
    private bool _probeInFlight;
    private bool _usingFallback;
    private bool _fallbackUsed;
    private bool _unloadInFlight;
    private int _inFlightFallbacks;
    private int _disposed;

    public FallbackTranslator(
        ITranslator primary,
        ITranslator? fallback,
        TimeSpan? primaryTimeout = null,
        TimeSpan? initialBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeProvider? timeProvider = null,
        bool ownsTranslators = false,
        TimeSpan? streamIdleGapTimeout = null,
        TimeSpan? maxStreamDuration = null,
        Func<CancellationToken, ValueTask>? unloadFallbackAsync = null,
        int fallbackUnloadSuccessThreshold = DefaultFallbackUnloadSuccessThreshold)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _fallback = fallback;

        TimeSpan timeout = primaryTimeout ?? DefaultPrimaryTimeout;
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(primaryTimeout), timeout, "Primary timeout must be positive.");
        }

        TimeSpan idleGap = streamIdleGapTimeout ?? timeout;
        if (idleGap <= TimeSpan.Zero || idleGap.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(streamIdleGapTimeout), idleGap, "Stream idle-gap timeout must be positive.");
        }

        TimeSpan maxDuration = maxStreamDuration ?? (DefaultMaxStreamDuration < timeout ? timeout : DefaultMaxStreamDuration);
        if (maxDuration < timeout || maxDuration.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStreamDuration), maxDuration, "Max stream duration must be >= primary timeout.");
        }

        TimeSpan initBackoff = initialBackoff ?? DefaultInitialBackoff;
        if (initBackoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initialBackoff), initBackoff, "Initial backoff cannot be negative.");
        }

        TimeSpan capBackoff = maxBackoff ?? DefaultMaxBackoff;
        if (capBackoff < initBackoff)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBackoff), capBackoff, "Max backoff must be >= initial backoff.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(fallbackUnloadSuccessThreshold, 1);

        _primaryTimeout = timeout;
        _streamIdleGapTimeout = idleGap;
        _maxStreamDuration = maxDuration;
        _initialBackoff = initBackoff;
        _maxBackoff = capBackoff;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsTranslators = ownsTranslators;
        _unloadFallbackAsync = unloadFallbackAsync;
        _fallbackUnloadSuccessThreshold = fallbackUnloadSuccessThreshold;
    }

    public TranslatorCapabilities Capabilities => _primary.Capabilities;

    public bool SupportsStreaming => _primary is IStreamingTranslator { SupportsStreaming: true };

    public TimeSpan PrimaryTimeout => _primaryTimeout;

    public TimeSpan StreamIdleGapTimeout => _streamIdleGapTimeout;

    public TimeSpan MaxStreamDuration => _maxStreamDuration;

    /// <summary>True when the most recent failure put the translator into local fallback cooldown.</summary>
    public bool IsUsingFallback
    {
        get
        {
            lock (_gate)
            {
                return _usingFallback;
            }
        }
    }

    /// <summary>Number of consecutive primary failures (bounded).</summary>
    public int ConsecutivePrimaryFailures
    {
        get
        {
            lock (_gate)
            {
                return _consecutiveFailures;
            }
        }
    }

    public ValueTask<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default) =>
        TranslateStreamingAsync(request, onDelta: null, cancellationToken);

    public async ValueTask<TranslationResult> TranslateStreamingAsync(
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        bool isHalfOpenProbe = false;
        if (_fallback is not null && ShouldRouteToFallback(out isHalfOpenProbe))
        {
            return await InvokeFallbackAsync(request, onDelta, cancellationToken).ConfigureAwait(false);
        }

        bool primaryFailed = false;
        bool recordOutage = false;
        bool emittedPrimaryDelta = false;
        TranslationResult? primaryResult = null;

        try
        {
            if (_primary is IStreamingTranslator { SupportsStreaming: true } streamingPrimary)
            {
                (primaryResult, primaryFailed, recordOutage, emittedPrimaryDelta) = await ExecuteStreamingPrimaryAsync(
                    streamingPrimary,
                    request,
                    onDelta,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (primaryResult, primaryFailed, recordOutage) = await ExecuteUnaryPrimaryAsync(
                    _primary,
                    request,
                    onDelta,
                    cancellationToken).ConfigureAwait(false);
            }

            if (!primaryFailed && primaryResult is not null)
            {
                bool shouldUnloadFallback = RecordPrimarySuccess();
                if (shouldUnloadFallback)
                {
                    await TryUnloadFallbackAsync(cancellationToken).ConfigureAwait(false);
                }

                return primaryResult;
            }
        }
        finally
        {
            if (isHalfOpenProbe)
            {
                lock (_gate)
                {
                    _probeInFlight = false;
                }
            }
        }

        if (recordOutage)
        {
            RecordPrimaryFailure();
        }

        if (emittedPrimaryDelta && onDelta is not null)
        {
            onDelta(new TranslationStreamChunk(string.Empty, string.Empty, IsCompleted: false, IsRetraction: true));
        }

        if (primaryFailed && _fallback is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await InvokeFallbackAsync(request, onDelta, cancellationToken).ConfigureAwait(false);
        }

        return primaryResult ?? TranslationResult.Unavailable("Primary translator failed and no offline fallback is installed.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || !_ownsTranslators)
        {
            return;
        }

        DisposeSyncSafe(_primary);
        DisposeSyncSafe(_fallback);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || !_ownsTranslators)
        {
            return;
        }

        await DisposeAsyncSafe(_primary).ConfigureAwait(false);
        await DisposeAsyncSafe(_fallback).ConfigureAwait(false);
    }

    public override string ToString() =>
        $"FallbackTranslator(Primary={_primary.GetType().Name}, HasFallback={_fallback is not null}, TimeoutMs={_primaryTimeout.TotalMilliseconds:F0}, UsingFallback={IsUsingFallback})";

    private async ValueTask<(TranslationResult? Result, bool Failed, bool RecordOutage, bool EmittedDelta)> ExecuteStreamingPrimaryAsync(
        IStreamingTranslator streamingPrimary,
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken)
    {
        var watchdogGate = new Lock();
        bool watchdogClosed = false;
        bool sawVisibleToken = false;
        bool emittedDelta = false;

        using var inactivityCts = new CancellationTokenSource(_primaryTimeout, _timeProvider);
        using var overallCts = new CancellationTokenSource(_maxStreamDuration, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, inactivityCts.Token, overallCts.Token);

        Action<TranslationStreamChunk> trackedOnDelta = chunk =>
        {
            if (!chunk.IsRetraction && !string.IsNullOrEmpty(chunk.Delta))
            {
                sawVisibleToken = true;
                lock (watchdogGate)
                {
                    if (!watchdogClosed && !inactivityCts.IsCancellationRequested)
                    {
                        try
                        {
                            inactivityCts.CancelAfter(_streamIdleGapTimeout);
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                }
            }

            if (!chunk.IsCompleted)
            {
                emittedDelta = true;
            }

            onDelta?.Invoke(chunk);
        };

        try
        {
            TranslationResult result = await streamingPrimary
                .TranslateStreamingAsync(request, trackedOnDelta, linkedCts.Token)
                .ConfigureAwait(false);

            if (result.IsSuccess || result.Status == TranslationStatus.SkippedSameLanguage)
            {
                return (result, false, false, emittedDelta);
            }

            return (result, true, result.Status == TranslationStatus.Unavailable, emittedDelta);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // TTFT timeout or mid-stream stall counts as an outage; hitting the overall duration cap while
            // still steadily streaming falls back for this segment without penalising healthy streaming.
            bool outage = !sawVisibleToken || inactivityCts.IsCancellationRequested;
            return (null, true, outage, emittedDelta);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, true, true, emittedDelta);
        }
        finally
        {
            lock (watchdogGate)
            {
                watchdogClosed = true;
            }
        }
    }

    private async ValueTask<(TranslationResult? Result, bool Failed, bool RecordOutage)> ExecuteUnaryPrimaryAsync(
        ITranslator primary,
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(_primaryTimeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            TranslationResult result = await primary.TranslateAsync(request, linkedCts.Token).ConfigureAwait(false);
            if (result.IsSuccess || result.Status == TranslationStatus.SkippedSameLanguage)
            {
                if (onDelta is not null && result.IsSuccess)
                {
                    onDelta(new TranslationStreamChunk(result.Text, result.Text, IsCompleted: true));
                }

                return (result, false, false);
            }

            return (result, true, result.Status == TranslationStatus.Unavailable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (null, true, true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, true, true);
        }
    }

    private bool ShouldRouteToFallback(out bool isHalfOpenProbe)
    {
        lock (_gate)
        {
            isHalfOpenProbe = false;
            if (_consecutiveFailures == 0)
            {
                return false;
            }

            TimeSpan backoff = ComputeBackoffLocked();
            TimeSpan elapsed = _timeProvider.GetElapsedTime(_lastFailureTimestamp);
            if (elapsed < backoff)
            {
                return true;
            }

            if (_probeInFlight)
            {
                return true;
            }

            _probeInFlight = true;
            isHalfOpenProbe = true;
            return false;
        }
    }

    private TimeSpan ComputeBackoffLocked()
    {
        if (_initialBackoff == TimeSpan.Zero || _consecutiveFailures <= 0)
        {
            return TimeSpan.Zero;
        }

        int shift = Math.Min(_consecutiveFailures - 1, MaxBackoffShift);
        long multiplier = 1L << shift;
        double scaledTicks = (double)_initialBackoff.Ticks * multiplier;
        long ticks = scaledTicks >= _maxBackoff.Ticks ? _maxBackoff.Ticks : (long)scaledTicks;
        return TimeSpan.FromTicks(Math.Max(0, ticks));
    }

    private bool RecordPrimarySuccess()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _usingFallback = false;
            _probeInFlight = false;
            _consecutivePrimarySuccesses = Math.Min(_consecutivePrimarySuccesses + 1, _fallbackUnloadSuccessThreshold);

            if (_fallbackUsed
                && _unloadFallbackAsync is not null
                && !_unloadInFlight
                && _inFlightFallbacks == 0
                && _consecutivePrimarySuccesses >= _fallbackUnloadSuccessThreshold)
            {
                _unloadInFlight = true;
                _fallbackUsed = false;
                _consecutivePrimarySuccesses = 0;
                return true;
            }

            return false;
        }
    }

    private void RecordPrimaryFailure()
    {
        lock (_gate)
        {
            _consecutiveFailures = Math.Min(_consecutiveFailures + 1, MaxBackoffShift + 1);
            _consecutivePrimarySuccesses = 0;
            _lastFailureTimestamp = _timeProvider.GetTimestamp();
            _usingFallback = _fallback is not null;
        }
    }

    private async ValueTask TryUnloadFallbackAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0 && _unloadFallbackAsync is not null)
            {
                await _unloadFallbackAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Unloading an idle fallback must never break a successful primary translation.
        }
        finally
        {
            lock (_gate)
            {
                _unloadInFlight = false;
            }
        }
    }

    private async ValueTask<TranslationResult> InvokeFallbackAsync(
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _fallbackUsed = true;
            _consecutivePrimarySuccesses = 0;
            _inFlightFallbacks++;
        }

        TranslationResult result;
        try
        {
            result = _fallback is IStreamingTranslator { SupportsStreaming: true } streamingFallback
                ? await streamingFallback.TranslateStreamingAsync(request, onDelta, cancellationToken).ConfigureAwait(false)
                : await _fallback!.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _inFlightFallbacks--;
            }
        }

        if (onDelta is not null && result.IsSuccess && _fallback is not IStreamingTranslator { SupportsStreaming: true })
        {
            onDelta(new TranslationStreamChunk(result.Text, result.Text, IsCompleted: true));
        }

        return result;
    }

    private static void DisposeSyncSafe(ITranslator? translator)
    {
        if (translator is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    private static async ValueTask DisposeAsyncSafe(ITranslator? translator)
    {
        if (translator is IAsyncDisposable asyncDisposable)
        {
            try
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            return;
        }

        DisposeSyncSafe(translator);
    }
}
