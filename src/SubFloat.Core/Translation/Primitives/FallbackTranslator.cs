using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>
/// Wraps a primary translator (typically a remote LLM) with an automatic offline fallback (such as local Opus-MT).
/// Falls back seamlessly on network error, HTTP/provider failure, or timeout exceeding <see cref="PrimaryTimeout"/>
/// (default 2.5 s), with bounded exponential backoff and half-open recovery evaluated lazily via <see cref="TimeProvider"/>
/// (zero background polling timers).
/// </summary>
public sealed class FallbackTranslator : IStreamingTranslator, IAsyncDisposable, IDisposable
{
    /// <summary>Default per-request deadline for the primary translator before falling back (2.5 seconds).</summary>
    public static readonly TimeSpan DefaultPrimaryTimeout = TimeSpan.FromMilliseconds(2_500);

    /// <summary>Default initial cooldown after a primary failure before probing primary again.</summary>
    public static readonly TimeSpan DefaultInitialBackoff = TimeSpan.FromSeconds(5);

    /// <summary>Default maximum cooldown cap after consecutive primary failures.</summary>
    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(30);

    private const int MaxBackoffShift = 4;

    private readonly ITranslator _primary;
    private readonly ITranslator? _fallback;
    private readonly TimeSpan _primaryTimeout;
    private readonly TimeSpan _initialBackoff;
    private readonly TimeSpan _maxBackoff;
    private readonly TimeProvider _timeProvider;
    private readonly bool _ownsTranslators;
    private readonly Lock _gate = new();

    private int _consecutiveFailures;
    private long _lastFailureTimestamp;
    private bool _probeInFlight;
    private bool _usingFallback;
    private int _disposed;

    public FallbackTranslator(
        ITranslator primary,
        ITranslator? fallback,
        TimeSpan? primaryTimeout = null,
        TimeSpan? initialBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeProvider? timeProvider = null,
        bool ownsTranslators = false)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _fallback = fallback;

        TimeSpan timeout = primaryTimeout ?? DefaultPrimaryTimeout;
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(primaryTimeout), timeout, "Primary timeout must be positive.");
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

        _primaryTimeout = timeout;
        _initialBackoff = initBackoff;
        _maxBackoff = capBackoff;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsTranslators = ownsTranslators;
    }

    public TranslatorCapabilities Capabilities => _primary.Capabilities;

    public TimeSpan PrimaryTimeout => _primaryTimeout;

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
        TranslationResult? primaryResult = null;

        try
        {
            using var timeoutCts = new CancellationTokenSource(_primaryTimeout, _timeProvider);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                primaryResult = _primary is IStreamingTranslator streamingPrimary
                    ? await streamingPrimary.TranslateStreamingAsync(request, onDelta, linkedCts.Token).ConfigureAwait(false)
                    : await _primary.TranslateAsync(request, linkedCts.Token).ConfigureAwait(false);

                if (primaryResult.IsSuccess || primaryResult.Status == TranslationStatus.SkippedSameLanguage)
                {
                    RecordPrimarySuccess();
                    if (onDelta is not null && primaryResult.IsSuccess && _primary is not IStreamingTranslator)
                    {
                        onDelta(new TranslationStreamChunk(primaryResult.Text, primaryResult.Text, IsCompleted: true));
                    }

                    return primaryResult;
                }

                primaryFailed = true;
                recordOutage = primaryResult.Status == TranslationStatus.Unavailable;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Primary exceeded the 2.5 s timeout.
                primaryFailed = true;
                recordOutage = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Network error, HTTP error, or malformed response from primary.
                primaryFailed = true;
                recordOutage = true;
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

    private void RecordPrimarySuccess()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _usingFallback = false;
            _probeInFlight = false;
        }
    }

    private void RecordPrimaryFailure()
    {
        lock (_gate)
        {
            _consecutiveFailures = Math.Min(_consecutiveFailures + 1, MaxBackoffShift + 1);
            _lastFailureTimestamp = _timeProvider.GetTimestamp();
            _usingFallback = _fallback is not null;
        }
    }

    private async ValueTask<TranslationResult> InvokeFallbackAsync(
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken)
    {
        TranslationResult result = _fallback is IStreamingTranslator streamingFallback
            ? await streamingFallback.TranslateStreamingAsync(request, onDelta, cancellationToken).ConfigureAwait(false)
            : await _fallback!.TranslateAsync(request, cancellationToken).ConfigureAwait(false);

        if (onDelta is not null && result.IsSuccess && _fallback is not IStreamingTranslator)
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
