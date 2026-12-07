using System.Text;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Translation.Scheduling;

/// <summary>
/// Schedules translations for one caption stream. Thread-safe input accepts up to 128 pending
/// items, including at most one partial. Overflow discards the pending partial first, then
/// the oldest queued final. Provider calls never exceed the translator's slots (one for a local
/// translator, two for a remote translator advertising concurrency of at least two), and there is
/// one one-shot timer armed for the earliest pending debounce, backoff, or per-request deadline
/// (disarmed when idle). Each request uses up to two preceding source finals, the LRU holds up to
/// 512 entries (2,048 UTF-16 code units per source key and 4,096 per result), and throughput uses eight samples.
/// Every provider call is bounded by a per-request deadline (default <see cref="DefaultRequestDeadline"/>):
/// on expiry the request is cancelled, abandoned (its late result is never published or cached), and
/// reported as <see cref="TranslationUnavailableReason.Timeout"/> using standard failure backoff.
/// An abandoned call keeps its slot until the provider returns, so at most one abandoned call per slot
/// can be outstanding. While every slot is held by an abandoned call the provider is stalled: each queued
/// or new uncached final is published at once as <see cref="TranslationUnavailableReason.Stalled"/>
/// (<see cref="TranslationUnavailableEvent.IsFinal"/> set) instead of starting a call, and partials are skipped.
/// Work resumes when an abandoned call returns.
/// Source text retained by pending requests and context is the caller's original string.
/// The caller owns the translator. Target language and glossary apply for the scheduler's lifetime.
/// </summary>
/// <remarks>
/// <see cref="ITranslator"/> implementations own output sanitisation (<see cref="OutputSanitizer"/>) and report
/// rejected outputs via <see cref="TranslationStatus.ValidationFailed"/>, which this scheduler surfaces as
/// <see cref="TranslationUnavailableReason.InvalidOutput"/> (along with empty or whitespace-only
/// <see cref="TranslationStatus.Success"/> results). Callers should pass the detected source language rather than
/// <c>"auto"</c> whenever known so <c>ja</c>/<c>zh</c> character-unit partial thresholds and same-language skipping
/// apply accurately. Submitting a final via <see cref="OnFinal"/> cancels any in-flight partial and clears any
/// queued partial so an unpublished partial for a higher segment ID cannot publish before that final.
/// <para>
/// <see cref="ITranslator.TranslateAsync"/> must return its task promptly and must not block synchronously
/// (offload blocking native inference). The scheduler starts calls on its notification worker and can only
/// time out or abandon a call once it has yielded: a call that blocks before returning its task stalls the
/// worker, so its deadline cannot fire and <see cref="StopAsync"/> cannot complete until it returns.
/// </para>
/// </remarks>
public sealed class TranslationScheduler : IAsyncDisposable
{
    /// <summary>Default maximum duration allowed for a single provider call before it times out.</summary>
    public static readonly TimeSpan DefaultRequestDeadline = TimeSpan.FromSeconds(10);

    private const int QueueCapacity = 128;
    private const int MinimumNewWords = 3;
    private const int ThroughputWindow = 8;
    private const int DefaultMaxContextFinals = 2;
    private const int MaxSupportedContextFinals = 3;
    private const double PartialTokensPerSecond = 20;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(700);

    [ThreadStatic]
    private static TranslationScheduler? s_publishing;

    private readonly Lock _gate = new();
    private readonly ITranslator _translator;
    private readonly TranslatorCapabilities _capabilities;
    private readonly bool _supportsStreaming;
    private readonly string _target;
    private readonly Glossary? _glossary;
    private readonly TimeProvider _time;
    private readonly TimeSpan _requestDeadline;
    private readonly int _maxContextFinals;
    private readonly Flight[] _flights;

    private Work[]? _finals;
    private int _oldestFinal;
    private int _finalCount;
    private string? _previousFinal;
    private string? _earlierFinal;
    private string? _earliestFinal;

    private Work? _partial;
    private bool _pendingPartialNeedsDwell;
    private string _committedPrefix = string.Empty;
    private int _committedPrefixUnits;
    private int _pendingPrefixUnits;
    private string? _lastPartialRawText;
    private string? _lastPartialSourceLanguage;
    private long _liveSegment = (long)int.MinValue - 1;
    private long _latestFinalSegment = (long)int.MinValue - 1;
    private long _highestPublishedSegment = (long)int.MinValue - 1;
    private bool _hasActiveStreamingSegment;
    private int _activeStreamingSegment;
    private int _activeStreamingPreviewLength;
    private long _partialChangedAt;
    private int _pendingWords;
    private int _startedWords;

    private TranslationCache? _cache;
    private Sample[]? _samples;
    private int _sampleIndex;
    private double? _measuredTokensPerSecond;
    private int _failures;
    private long _failureVersion;
    private long _failedAt;
    private int _abandonedFlights;
    private int _outstandingCalls;
    private TaskCompletionSource? _drained;

    private ITimer? _timer;
    private bool _timerArmed;
    private bool _dispatching;
    private TaskCompletionSource? _stop;

    public TranslationScheduler(ITranslator translator, string targetLanguage, Glossary? glossary = null,
        TimeProvider? timeProvider = null, TimeSpan? requestDeadline = null, int maxContextFinals = DefaultMaxContextFinals)
    {
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);
        ArgumentOutOfRangeException.ThrowIfNegative(maxContextFinals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxContextFinals, MaxSupportedContextFinals);

        string target = targetLanguage.Trim();
        if (string.Equals(target, "auto", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Target language cannot be 'auto'.", nameof(targetLanguage));
        }

        TimeSpan deadline = requestDeadline ?? DefaultRequestDeadline;
        if (deadline <= TimeSpan.Zero || deadline.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(requestDeadline), requestDeadline,
                "Request deadline must be positive and fit within a timer interval.");
        }

        _translator = translator;
        _capabilities = translator.Capabilities;
        _supportsStreaming = translator is IStreamingTranslator { SupportsStreaming: true };
        _target = target;
        _glossary = glossary;
        _time = timeProvider ?? TimeProvider.System;
        _requestDeadline = deadline;
        _maxContextFinals = maxContextFinals;
        _flights = _capabilities.Kind == TranslatorKind.Remote && _capabilities.MaxConcurrency >= 2
            ? [new Flight(), new Flight()]
            : [new Flight()];
    }

    /// <summary>
    /// Notifications are serialized on a worker, outside scheduler locks. Queued finals start
    /// newest first by submission order. Results publish as observed by the worker, so final
    /// segment IDs can arrive out of order and consumers use the ID to update display or history.
    /// The worker selects partials for publication only while the segment is live and has no
    /// accepted final. A partial notification for a segment cannot follow its final notification.
    /// </summary>
    public event Action<TranslationUpdatedEvent>? TranslationUpdated;

    /// <summary>Publishes on the same worker and with the same ordering as <see cref="TranslationUpdated"/>.</summary>
    public event Action<TranslationUnavailableEvent>? TranslationUnavailable;

    /// <summary>
    /// Submits committed text. Live segment IDs must increase when the stream starts a new segment.
    /// Revisions of that segment can replace its pending partial.
    /// </summary>
    public void OnPartial(int segmentId, string committedText, string? language)
    {
        ArgumentNullException.ThrowIfNull(committedText);
        string sourceLanguage = SourceLanguage(language);

        lock (_gate)
        {
            if (_stop is not null || segmentId <= _latestFinalSegment || segmentId < _liveSegment)
            {
                return;
            }

            bool segmentChanged = segmentId > _liveSegment;
            if (segmentChanged)
            {
                _liveSegment = segmentId;
                _startedWords = 0;
                _partial = null;
                _pendingPartialNeedsDwell = false;
                _committedPrefix = string.Empty;
                _committedPrefixUnits = 0;
                _pendingPrefixUnits = 0;
                _lastPartialRawText = null;
                _lastPartialSourceLanguage = null;
                foreach (Flight flight in _flights)
                {
                    if (flight.Cancellation is not null && !flight.Work.IsFinal &&
                        flight.Work.SegmentId < _liveSegment)
                    {
                        CancelLocked(flight);
                    }
                }
            }

            if (_supportsStreaming)
            {
                HandleStreamingPartialLocked(segmentId, committedText, sourceLanguage, segmentChanged);
                return;
            }

            if (_finalCount == QueueCapacity ||
                (_partial is { } pending && pending.Text == committedText && pending.SourceLanguage == sourceLanguage))
            {
                if (segmentChanged && _finalCount == 0 && !HasInFlightFinalLocked())
                {
                    RearmTimerLocked();
                }

                return;
            }

            int words = CountWords(committedText, sourceLanguage);
            if (words - _startedWords < MinimumNewWords || (_partial.HasValue && words < _pendingWords))
            {
                if (segmentChanged && _finalCount == 0 && !HasInFlightFinalLocked())
                {
                    RearmTimerLocked();
                }

                return;
            }

            _partial = new Work(segmentId, committedText, sourceLanguage, IsFinal: false);
            _pendingWords = words;
            _partialChangedAt = _time.GetTimestamp();
            if (_finalCount == 0 && !HasInFlightFinalLocked())
            {
                if (CanTranslatePartialLocked())
                {
                    RearmTimerLocked(Debounce);
                }
                else if (segmentChanged)
                {
                    RearmTimerLocked();
                }
            }
        }
    }

    /// <summary>
    /// Submits a final, including finals whose live caption has moved on. Timing belongs to the
    /// source caption and stays with its owner. Identical language pairs require no translation.
    /// Any in-flight or queued partial is cancelled or cleared so an unpublished partial for a
    /// higher segment ID cannot publish ahead of this final.
    /// </summary>
    public void OnFinal(int segmentId, string text, TimeSpan start, TimeSpan end, string? language)
    {
        ArgumentNullException.ThrowIfNull(text);
        string sourceLanguage = SourceLanguage(language);

        lock (_gate)
        {
            if (_stop is not null)
            {
                return;
            }

            _latestFinalSegment = Math.Max(_latestFinalSegment, segmentId);
            _partial = null;
            _pendingPartialNeedsDwell = false;
            _lastPartialRawText = null;
            _lastPartialSourceLanguage = null;
            if (segmentId >= _liveSegment)
            {
                _committedPrefix = string.Empty;
                _committedPrefixUnits = 0;
                _pendingPrefixUnits = 0;
            }

            foreach (Flight flight in _flights)
            {
                if (flight.Cancellation is not null && !flight.Work.IsFinal)
                {
                    if (flight.Work.SegmentId == _liveSegment)
                    {
                        _startedWords = 0;
                    }

                    CancelLocked(flight);
                }
            }

            _finals ??= new Work[QueueCapacity];
            if (_finalCount == QueueCapacity)
            {
                _oldestFinal = (_oldestFinal + 1) % QueueCapacity;
                _finalCount--;
            }

            _finals[FinalIndex(_finalCount++)] = new Work(segmentId, text, sourceLanguage, IsFinal: true,
                _earliestFinal, _earlierFinal, _previousFinal);
            _earliestFinal = _earlierFinal;
            _earlierFinal = _previousFinal;
            _previousFinal = text;
            WakeLocked();
        }
    }

    /// <summary>
    /// Stops accepting input, clears queued work, releases the timer, cancels and abandons every unfinished
    /// provider call, and drains notifications. It does not wait for provider calls to return, so a call that
    /// ignores its token cannot delay it; nothing is published once it completes. Await
    /// <see cref="WhenProviderCallsDrained"/> before disposing or unloading the translator.
    /// A direct call from a synchronous notification handler initiates shutdown and returns immediately so the
    /// handler can finish. Calls from outside handlers await the drain, including after handler-initiated stop.
    /// </summary>
    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_stop is null)
            {
                _stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _timer?.Dispose();
                _timer = null;
                _timerArmed = false;
                _finals = null;
                _finalCount = 0;
                _partial = null;
                _pendingPartialNeedsDwell = false;
                _committedPrefix = string.Empty;
                _committedPrefixUnits = 0;
                _pendingPrefixUnits = 0;
                _lastPartialRawText = null;
                _lastPartialSourceLanguage = null;
                _hasActiveStreamingSegment = false;
                _activeStreamingPreviewLength = 0;
                _earliestFinal = _earlierFinal = _previousFinal = null;
                _cache = null;
                _samples = null;

                for (int index = 0; index < _flights.Length; index++)
                {
                    Flight flight = _flights[index];
                    if (flight.Ready)
                    {
                        flight.Clear();
                    }
                    else if (flight.Cancellation is not null)
                    {
                        AbandonLocked(index);
                    }
                }

                WakeLocked();
            }

            return ReferenceEquals(s_publishing, this) ? Task.CompletedTask : _stop.Task;
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>
    /// Returns a task that completes once every provider call this scheduler has started, including timed-out
    /// and stop-abandoned calls, has returned (immediately when none is outstanding). It never faults, and it
    /// does not complete while a provider call never returns.
    /// </summary>
    public Task WhenProviderCallsDrained()
    {
        lock (_gate)
        {
            return _outstandingCalls == 0
                ? Task.CompletedTask
                : (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private int FinalIndex(int offset) => (_oldestFinal + offset) % QueueCapacity;

    private void WakeLocked()
    {
        if (!_dispatching)
        {
            _dispatching = true;
            ThreadPool.UnsafeQueueUserWorkItem(static scheduler => scheduler.Dispatch(), this, preferLocal: false);
        }
    }

    private void Dispatch()
    {
        while (true)
        {
            Flight? launch = null;
            Work launchWork = default;
            CancellationToken token = default;
            long startedAt = 0;
            Notice notice;
            bool retractPrior = false;
            int retractPriorSegment = 0;
            lock (_gate)
            {
                TimeSpan? waitDue = null;
                if (TryTakeResultLocked(out notice))
                {
                    if (_stop is null)
                    {
                        RearmTimerLocked();
                    }
                }
                else if (_stop is null && TryExpireFlightsLocked(out notice))
                {
                    RearmTimerLocked();
                }
                else if (_stop is null && TryTakeStreamingDeltaLocked(out notice))
                {
                    RearmTimerLocked();
                }
                else if (_stop is null && TryDispatchLocked(out launch, out notice, out waitDue))
                {
                    if (launch is not null)
                    {
                        launchWork = launch.Work;
                        token = launch.Cancellation!.Token;
                        startedAt = launch.StartedAt;
                    }

                    RearmTimerLocked();
                }
                else
                {
                    if (_stop is null)
                    {
                        TimeSpan? nextDue = ComputeNextDueLocked(waitDue);
                        if (nextDue is { } due && due <= TimeSpan.Zero)
                        {
                            continue;
                        }

                        SetTimerLocked(nextDue ?? Timeout.InfiniteTimeSpan);
                    }

                    _dispatching = false;
                    if (_stop is not null && Array.TrueForAll(_flights, static flight => flight.Cancellation is null))
                    {
                        _stop.TrySetResult();
                    }

                    return;
                }

                if (launch is null)
                {
                    retractPrior = PreparePublishLocked(ref notice, out retractPriorSegment);
                }
            }

            if (launch is not null)
            {
                _ = TranslateAsync(launch, CreateRequest(launchWork), token, startedAt);
            }
            else
            {
                Publish(retractPrior, retractPriorSegment, notice);
            }
        }
    }

    private bool TryDispatchLocked(out Flight? launch, out Notice notice, out TimeSpan? waitDue)
    {
        launch = null;
        notice = default;
        waitDue = null;
        Flight? free = null;
        Flight? translatingPartial = null;
        bool translatingFinal = false;
        int activeFlights = 0;
        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is null)
            {
                free = flight;
            }
            else
            {
                activeFlights++;
                if (flight.Work.IsFinal)
                {
                    translatingFinal = true;
                }
                else
                {
                    translatingPartial = flight;
                }
            }
        }

        // Abandoned calls keep their slot until the provider returns, so they count against the budget.
        bool slotAvailable = activeFlights + _abandonedFlights < _flights.Length;
        if (_finalCount > 0)
        {
            if (!slotAvailable && !IsStalledLocked())
            {
                return false;
            }

            for (int offset = _finalCount - 1; offset >= 0; offset--)
            {
                Work candidate = _finals![FinalIndex(offset)];
                if (TryPrepareWorkLocked(candidate, free!, out launch, out notice,
                    out bool blockedByDuplicate, out waitDue))
                {
                    RemoveFinalLocked(offset);
                    return true;
                }

                if (waitDue.HasValue || !blockedByDuplicate)
                {
                    return false;
                }
            }

            return false;
        }

        if (!translatingFinal && _partial is { } pending && CanTranslatePartialLocked())
        {
            if (_supportsStreaming)
            {
                Work streamWork = pending with { Earliest = _earliestFinal, Earlier = _earlierFinal, Previous = _previousFinal };
                int commitUnits = _pendingPrefixUnits;
                if (_pendingPartialNeedsDwell)
                {
                    waitDue = RemainingWaitLocked(_partialChangedAt, SimultaneousPrefixPolicy.DwellDuration);
                    if (waitDue.HasValue)
                    {
                        return false;
                    }

                    PrefixCommitDecision dwellDecision = SimultaneousPrefixPolicy.Evaluate(
                        pending.Text.AsSpan(),
                        _committedPrefix.AsSpan(),
                        _committedPrefixUnits,
                        pending.SourceLanguage,
                        dwellElapsed: true);
                    if (!dwellDecision.ShouldCommit)
                    {
                        _partial = null;
                        _pendingPartialNeedsDwell = false;
                        return false;
                    }

                    streamWork = streamWork with { Text = SimultaneousPrefixPolicy.SlicePrefix(pending.Text, dwellDecision) };
                    commitUnits = dwellDecision.PrefixUnits;
                }

                foreach (Flight flight in _flights)
                {
                    if (flight.Cancellation is not null && !flight.Work.IsFinal && !flight.Suppressed)
                    {
                        CancelLocked(flight);
                    }
                }

                if (!slotAvailable)
                {
                    return false;
                }

                if (TryPrepareWorkLocked(streamWork, free!, out launch, out notice, out _, out waitDue))
                {
                    _partial = null;
                    _pendingPartialNeedsDwell = false;
                    _committedPrefix = streamWork.Text;
                    _committedPrefixUnits = commitUnits;
                    return true;
                }

                return false;
            }

            Work work = pending with { Earliest = _earliestFinal, Earlier = _earlierFinal, Previous = _previousFinal };
            waitDue = RemainingWaitLocked(_partialChangedAt, Debounce);
            if (waitDue.HasValue)
            {
                return false;
            }

            if (translatingPartial is not null)
            {
                CancelLocked(translatingPartial);
                return false;
            }

            if (!slotAvailable)
            {
                return false;
            }

            if (TryPrepareWorkLocked(work, free!, out launch, out notice, out _, out waitDue))
            {
                _partial = null;
                _startedWords = _pendingWords;
                return true;
            }

            return false;
        }

        return false;
    }

    private bool TryPrepareWorkLocked(Work work, Flight free, out Flight? launch, out Notice notice,
        out bool blockedByDuplicate, out TimeSpan? waitDue)
    {
        launch = null;
        notice = default;
        blockedByDuplicate = false;
        waitDue = null;

        bool sameLanguage = string.Equals(work.SourceLanguage, _target, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(work.SourceLanguage, "auto", StringComparison.OrdinalIgnoreCase);
        if (sameLanguage)
        {
            return true;
        }

        var key = TranslationCacheKey.Create(work.Text, work.SourceLanguage, _target, _glossary);
        if (_cache is not null && _cache.TryGet(key, out string? cached))
        {
            notice = new Notice(work.SegmentId, work.IsFinal, cached);
            return true;
        }

        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is not null && !flight.Suppressed && flight.Key == key)
            {
                // Keep the duplicate pending until the active result can populate the cache.
                blockedByDuplicate = true;
                return false;
            }
        }

        if (IsStalledLocked())
        {
            // Never start a call beyond the translator's concurrency: report the final instead of queueing it.
            notice = new Notice(work.SegmentId, work.IsFinal, Reason: TranslationUnavailableReason.Stalled);
            return true;
        }

        if (_failures != 0)
        {
            waitDue = RemainingWaitLocked(_failedAt, TimeSpan.FromMilliseconds(250 << (_failures - 1)));
            if (waitDue.HasValue)
            {
                return false;
            }
        }

        free.Work = work;
        free.Key = key;
        free.Cancellation = new CancellationTokenSource();
        free.StartedAt = _time.GetTimestamp();
        free.FailureVersion = _failureVersion;
        _outstandingCalls++;
        launch = free;
        return true;
    }

    private bool IsStalledLocked() => _abandonedFlights >= _flights.Length;

    private void RemoveFinalLocked(int offset)
    {
        if (offset == 0)
        {
            _finals![_oldestFinal] = default;
            _oldestFinal = (_oldestFinal + 1) % QueueCapacity;
            _finalCount--;
            return;
        }

        for (int index = offset; index < _finalCount - 1; index++)
        {
            _finals![FinalIndex(index)] = _finals[FinalIndex(index + 1)];
        }

        _finals![FinalIndex(--_finalCount)] = default;
    }

    private bool HasInFlightFinalLocked()
    {
        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is not null && flight.Work.IsFinal)
            {
                return true;
            }
        }

        return false;
    }

    private TranslationRequest CreateRequest(Work work)
    {
        string[] context = _maxContextFinals switch
        {
            0 => [],
            1 => work.Previous is { } p1 ? [p1] : [],
            2 => (work.Earlier, work.Previous) switch
            {
                ({ } earlier, { } previous) => [earlier, previous],
                (_, { } previous) => [previous],
                _ => [],
            },
            _ => (work.Earliest, work.Earlier, work.Previous) switch
            {
                ({ } earliest, { } earlier, { } previous) => [earliest, earlier, previous],
                (_, { } earlier, { } previous) => [earlier, previous],
                (_, _, { } previous) => [previous],
                _ => [],
            },
        };
        return new TranslationRequest(work.Text, work.SourceLanguage, _target, context, _glossary,
            isPartial: !work.IsFinal);
    }

    private async Task TranslateAsync(Flight flight, TranslationRequest request, CancellationToken token, long started)
    {
        TranslationResult? result = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (_translator is IStreamingTranslator { SupportsStreaming: true } streamingTranslator)
            {
                result = await streamingTranslator.TranslateStreamingAsync(
                    request,
                    chunk => OnStreamingChunk(flight, request, chunk),
                    token).ConfigureAwait(false);
            }
            else
            {
                result = await _translator.TranslateAsync(request, token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Cancellation caused by the scheduler is suppressed. Other provider failures use a stable reason.
        }

        TimeSpan elapsed = _time.GetElapsedTime(started);
        Task? cancellation;
        lock (_gate)
        {
            flight.ProviderDone = true;
            cancellation = flight.CancelTask;
        }

        if (cancellation is not null)
        {
            try
            {
                await cancellation.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A provider cancellation callback can throw. The request has already returned.
            }
        }

        lock (_gate)
        {
            if (--_outstandingCalls == 0 && _drained is { } drained)
            {
                _drained = null;
                drained.TrySetResult();
            }

            if (flight.Abandoned)
            {
                _abandonedFlights--;
                flight.Clear();
                if (_stop is null && (_finalCount > 0 || _partial is not null))
                {
                    WakeLocked();
                }

                return;
            }

            flight.Result = result;
            flight.Elapsed = elapsed;
            flight.Ready = true;
            WakeLocked();
        }
    }

    private static void CancelLocked(Flight flight)
    {
        flight.Suppressed = true;
        if (!flight.ProviderDone)
        {
            flight.CancelTask ??= CancelWithoutThrowing(flight.Cancellation!);
        }
    }

    private static Task CancelWithoutThrowing(CancellationTokenSource cancellation)
    {
        Task task = cancellation.CancelAsync();
        if (task.IsCompletedSuccessfully)
        {
            return Task.CompletedTask;
        }

        return ObserveAsync(task);

        static async Task ObserveAsync(Task cancelTask)
        {
            try
            {
                await cancelTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A provider cancellation callback can throw; never surface an unobserved task exception.
            }
        }
    }

    private bool TryExpireFlightsLocked(out Notice notice)
    {
        notice = default;
        for (int index = 0; index < _flights.Length; index++)
        {
            Flight flight = _flights[index];
            if (flight.Cancellation is null || flight.Ready ||
                _time.GetElapsedTime(flight.StartedAt) < _requestDeadline)
            {
                continue;
            }

            Work work = flight.Work;
            bool wasSuppressed = flight.Suppressed;
            bool hadStreaming = flight.PublishedStreamingText || (_hasActiveStreamingSegment && _activeStreamingSegment == work.SegmentId);
            AbandonLocked(index);

            bool live = work.IsFinal || (work.SegmentId == _liveSegment && work.SegmentId > _latestFinalSegment);
            if (!wasSuppressed && live)
            {
                _failureVersion++;
                _failures = Math.Min(_failures + 1, 4);
                _failedAt = _time.GetTimestamp();
                notice = new Notice(work.SegmentId, work.IsFinal, Reason: TranslationUnavailableReason.Timeout, RetractStreaming: hadStreaming);
            }

            return true;
        }

        return false;
    }

    private void AbandonLocked(int index)
    {
        // The returning call still owns this flight; give the slot a fresh flight and count the abandoned call
        // against the slot budget until the provider returns.
        Flight flight = _flights[index];
        CancelLocked(flight);
        flight.Abandoned = true;
        flight.Work = default;
        flight.Key = default;
        _flights[index] = new Flight();
        _abandonedFlights++;
    }

    private void OnStreamingChunk(Flight flight, TranslationRequest request, TranslationStreamChunk chunk)
    {
        if (chunk.IsCompleted)
        {
            return;
        }

        if (chunk.IsRetraction && string.IsNullOrWhiteSpace(chunk.AccumulatedText))
        {
            lock (_gate)
            {
                if (_stop is not null || flight.Suppressed || flight.Abandoned || flight.Ready || flight.ProviderDone || flight.StreamingSuperseded)
                {
                    return;
                }

                flight.PendingStreamingText = null;
                if (flight.PublishedStreamingText)
                {
                    flight.PendingStreamingRetraction = true;
                    WakeLocked();
                }
            }

            return;
        }

        bool validPreview = OutputSanitizer.Default.TrySanitizeStreamingPreview(
            chunk.AccumulatedText,
            request.SourceText,
            request.SourceLanguage,
            request.TargetLanguage,
            out string cleaned);

        lock (_gate)
        {
            if (_stop is not null || flight.Suppressed || flight.Abandoned || flight.Ready || flight.ProviderDone || flight.StreamingSuperseded)
            {
                return;
            }

            if (validPreview)
            {
                flight.PendingStreamingRetraction = false;
                flight.PendingStreamingText = cleaned;
                WakeLocked();
            }
            else if (chunk.IsRetraction && flight.PublishedStreamingText)
            {
                flight.PendingStreamingText = null;
                flight.PendingStreamingRetraction = true;
                WakeLocked();
            }
        }
    }

    private bool TryTakeStreamingDeltaLocked(out Notice notice)
    {
        notice = default;
        foreach (Flight flight in _flights)
        {
            bool retract = flight.PendingStreamingRetraction;
            string? text = flight.PendingStreamingText;
            if (!retract && text is null)
            {
                continue;
            }

            flight.PendingStreamingRetraction = false;
            flight.PendingStreamingText = null;
            if (flight.Suppressed || flight.Abandoned || flight.Ready || flight.StreamingSuperseded)
            {
                continue;
            }

            Work work = flight.Work;
            if (work.SegmentId < _highestPublishedSegment)
            {
                continue;
            }

            bool live = work.IsFinal
                ? work.SegmentId >= _latestFinalSegment
                : (work.SegmentId == _liveSegment && work.SegmentId > _latestFinalSegment);
            if (!live)
            {
                continue;
            }

            if (retract)
            {
                flight.PublishedStreamingText = false;
                notice = new Notice(work.SegmentId, IsFinal: false, Text: string.Empty);
                return true;
            }

            // Hold back shorter initial deltas from a superseding prefix/final flight for the same segment
            // until its accumulated text overtakes the currently displayed preview, preventing visible rewind jitter.
            if (_hasActiveStreamingSegment
                && _activeStreamingSegment == work.SegmentId
                && !flight.PublishedStreamingText
                && text!.Length < _activeStreamingPreviewLength)
            {
                continue;
            }

            flight.PublishedStreamingText = true;
            notice = new Notice(work.SegmentId, IsFinal: false, Text: text, FromStreamingPreview: true);
            return true;
        }

        return false;
    }

    private bool TryTakeResultLocked(out Notice notice)
    {
        notice = default;
        foreach (Flight flight in _flights)
        {
            if (!flight.Ready)
            {
                continue;
            }

            Work work = flight.Work;
            bool live = work.IsFinal || (work.SegmentId == _liveSegment && work.SegmentId > _latestFinalSegment);
            if (_stop is null && !flight.Suppressed && live)
            {
                notice = AcceptResultLocked(flight);
            }

            flight.Clear();
            return true;
        }

        return false;
    }

    private Notice AcceptResultLocked(Flight flight)
    {
        Work work = flight.Work;
        TranslationResult? result = flight.Result;
        if (result is { IsSuccess: true } && !string.IsNullOrWhiteSpace(result.Text))
        {
            if (work.IsFinal && flight.FailureVersion == _failureVersion)
            {
                _failures = 0;
            }

            RecordThroughputLocked(result.Text, flight.Elapsed);
            (_cache ??= new TranslationCache()).Set(flight.Key, result.Text);
            return new Notice(work.SegmentId, work.IsFinal, result.Text);
        }

        bool retractStreaming = flight.PublishedStreamingText || (_hasActiveStreamingSegment && _activeStreamingSegment == work.SegmentId);
        switch (result?.Status)
        {
            case TranslationStatus.SkippedSameLanguage:
                return retractStreaming
                    ? new Notice(work.SegmentId, work.IsFinal, RetractStreaming: true)
                    : default;
            case TranslationStatus.ValidationFailed:
            case TranslationStatus.Success:
                return new Notice(work.SegmentId, work.IsFinal, Reason: TranslationUnavailableReason.InvalidOutput, RetractStreaming: retractStreaming);
            default:
                _failureVersion++;
                _failures = Math.Min(_failures + 1, 4);
                _failedAt = _time.GetTimestamp();
                return new Notice(work.SegmentId, work.IsFinal, Reason: TranslationUnavailableReason.ProviderError, RetractStreaming: retractStreaming);
        }
    }

    private bool CanTranslatePartialLocked() =>
        _failures == 0 && !IsStalledLocked() &&
        (_capabilities.Kind == TranslatorKind.Remote || _capabilities.CanAffordPartials ||
            (_measuredTokensPerSecond ?? _capabilities.MeasuredTokensPerSecond) > PartialTokensPerSecond);

    private void RecordThroughputLocked(string text, TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
        {
            return;
        }

        _samples ??= new Sample[ThroughputWindow];
        _samples[_sampleIndex] = new Sample(PromptBuilder.EstimateTokens(text), elapsed.TotalSeconds);
        _sampleIndex = (_sampleIndex + 1) % ThroughputWindow;

        long tokens = 0;
        double seconds = 0;
        foreach (Sample sample in _samples)
        {
            tokens += sample.Tokens;
            seconds += sample.Seconds;
        }

        _measuredTokensPerSecond = tokens / seconds;
    }

    private TimeSpan? RemainingWaitLocked(long since, TimeSpan interval)
    {
        TimeSpan remaining = interval - _time.GetElapsedTime(since);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    private TimeSpan? ComputeNextDueLocked(TimeSpan? extraWait = null)
    {
        TimeSpan? earliest = extraWait;
        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is null || flight.Ready)
            {
                continue;
            }

            TimeSpan remaining = _requestDeadline - _time.GetElapsedTime(flight.StartedAt);
            if (earliest is null || remaining < earliest.Value)
            {
                earliest = remaining;
            }
        }

        return earliest;
    }

    private void RearmTimerLocked(TimeSpan? extraWait = null)
    {
        TimeSpan? nextDue = ComputeNextDueLocked(extraWait);
        if (nextDue is { } due && due <= TimeSpan.Zero)
        {
            WakeLocked();
            return;
        }

        SetTimerLocked(nextDue ?? Timeout.InfiniteTimeSpan);
    }

    private void SetTimerLocked(TimeSpan due)
    {
        if (due != Timeout.InfiniteTimeSpan)
        {
            if (_timer is null)
            {
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                _timer = _time.CreateTimer(static state => ((TranslationScheduler)state!).OnTimer(),
                    this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            _timer.Change(due, Timeout.InfiniteTimeSpan);
            _timerArmed = true;
        }
        else if (_timerArmed)
        {
            _timer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timerArmed = false;
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_stop is null)
            {
                WakeLocked();
            }
        }
    }

    private bool PreparePublishLocked(ref Notice notice, out int retractPriorSegment)
    {
        // Invariant: at most one segment has an active unfinalized preview on screen (_hasActiveStreamingSegment /
        // _activeStreamingSegment); publishing any higher segment retracts that prior preview first.
        retractPriorSegment = 0;

        if (!notice.RetractStreaming && notice.Text is null && !notice.Reason.HasValue)
        {
            return false;
        }

        // Explicit streaming retraction emitted by TryTakeStreamingDeltaLocked (Text == "", IsFinal == false).
        if (!notice.IsFinal && notice.Text is { Length: 0 })
        {
            if (_hasActiveStreamingSegment && _activeStreamingSegment == notice.SegmentId)
            {
                _hasActiveStreamingSegment = false;
                _activeStreamingPreviewLength = 0;
            }

            return false;
        }

        if (!string.IsNullOrEmpty(notice.Text))
        {
            bool shouldRetractPrior = false;
            if (_hasActiveStreamingSegment && _activeStreamingSegment < notice.SegmentId)
            {
                retractPriorSegment = _activeStreamingSegment;
                _hasActiveStreamingSegment = false;
                _activeStreamingPreviewLength = 0;
                shouldRetractPrior = true;
            }

            foreach (Flight flight in _flights)
            {
                if (flight.Cancellation is not null && flight.Work.SegmentId < notice.SegmentId)
                {
                    flight.PublishedStreamingText = false;
                    flight.PendingStreamingText = null;
                    flight.PendingStreamingRetraction = false;
                    flight.StreamingSuperseded = true;
                }
            }

            if (notice.FromStreamingPreview || (_supportsStreaming && !notice.IsFinal))
            {
                if (notice.SegmentId >= _highestPublishedSegment)
                {
                    _hasActiveStreamingSegment = true;
                    _activeStreamingSegment = notice.SegmentId;
                    _activeStreamingPreviewLength = notice.Text.Length;
                }
            }
            else if (notice.IsFinal && _hasActiveStreamingSegment && _activeStreamingSegment == notice.SegmentId)
            {
                _hasActiveStreamingSegment = false;
                _activeStreamingPreviewLength = 0;
            }

            if (notice.SegmentId > _highestPublishedSegment)
            {
                _highestPublishedSegment = notice.SegmentId;
            }

            return shouldRetractPrior;
        }

        if (notice.RetractStreaming)
        {
            if (notice.SegmentId < _highestPublishedSegment)
            {
                notice = notice with { RetractStreaming = false };
            }
            else if (_hasActiveStreamingSegment && _activeStreamingSegment == notice.SegmentId)
            {
                _hasActiveStreamingSegment = false;
                _activeStreamingPreviewLength = 0;
            }
        }

        return false;
    }

    private void Publish(bool retractPrior, int retractPriorSegment, Notice notice)
    {
        if (!retractPrior && !notice.RetractStreaming && notice.Text is null && !notice.Reason.HasValue)
        {
            return;
        }

        var previous = s_publishing;
        s_publishing = this;
        try
        {
            if (retractPrior)
            {
                Notify(TranslationUpdated, new TranslationUpdatedEvent(retractPriorSegment, string.Empty, IsFinal: false));
            }

            if (notice.RetractStreaming)
            {
                Notify(TranslationUpdated, new TranslationUpdatedEvent(notice.SegmentId, string.Empty, IsFinal: false));
            }

            if (notice.Text is { } text)
            {
                Notify(TranslationUpdated, new TranslationUpdatedEvent(notice.SegmentId, text, notice.IsFinal));
            }
            else if (notice.Reason is { } reason)
            {
                Notify(TranslationUnavailable, new TranslationUnavailableEvent(notice.SegmentId, reason, notice.IsFinal));
            }
        }
        finally
        {
            s_publishing = previous;
        }
    }

    private static void Notify<T>(Action<T>? subscribers, T notice)
    {
        foreach (Action<T> subscriber in Delegate.EnumerateInvocationList(subscribers))
        {
            try
            {
                subscriber(notice);
            }
            catch (Exception)
            {
                // A subscriber cannot block other subscribers or terminate the worker by throwing.
            }
        }
    }

    private void HandleStreamingPartialLocked(int segmentId, string committedText, string sourceLanguage, bool segmentChanged)
    {
        if (_finalCount == QueueCapacity
            || (!segmentChanged
                && _lastPartialRawText == committedText
                && _lastPartialSourceLanguage == sourceLanguage))
        {
            if (segmentChanged && _finalCount == 0 && !HasInFlightFinalLocked())
            {
                RearmTimerLocked();
            }

            return;
        }

        _lastPartialRawText = committedText;
        _lastPartialSourceLanguage = sourceLanguage;

        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            committedText.AsSpan(),
            _committedPrefix.AsSpan(),
            _committedPrefixUnits,
            sourceLanguage,
            dwellElapsed: false);

        if (decision.ShouldCommit)
        {
            string prefix = SimultaneousPrefixPolicy.SlicePrefix(committedText, decision);
            _partial = new Work(segmentId, prefix, sourceLanguage, IsFinal: false);
            _pendingPrefixUnits = decision.PrefixUnits;
            _pendingPartialNeedsDwell = false;
            _partialChangedAt = _time.GetTimestamp();

            if (_finalCount == 0 && !HasInFlightFinalLocked() && CanTranslatePartialLocked())
            {
                // Immediately cancel any stale in-flight prefix translation when a newer stable prefix supersedes it.
                foreach (Flight flight in _flights)
                {
                    if (flight.Cancellation is not null && !flight.Work.IsFinal && !flight.Suppressed)
                    {
                        CancelLocked(flight);
                    }
                }

                WakeLocked();
            }
            else if (segmentChanged && _finalCount == 0 && !HasInFlightFinalLocked())
            {
                RearmTimerLocked();
            }

            return;
        }

        // Keep an already-committed prefix queued if it is still awaiting dispatch (e.g., behind an in-flight final).
        if (_partial.HasValue && !_pendingPartialNeedsDwell)
        {
            if (segmentChanged && _finalCount == 0 && !HasInFlightFinalLocked())
            {
                RearmTimerLocked();
            }

            return;
        }

        if (decision.ShouldArmDwell)
        {
            _partial = new Work(segmentId, committedText, sourceLanguage, IsFinal: false);
            _pendingPrefixUnits = decision.PrefixUnits;
            _pendingPartialNeedsDwell = true;
            _partialChangedAt = _time.GetTimestamp();

            if (_finalCount == 0 && !HasInFlightFinalLocked())
            {
                if (CanTranslatePartialLocked())
                {
                    RearmTimerLocked(SimultaneousPrefixPolicy.DwellDuration);
                }
                else if (segmentChanged)
                {
                    RearmTimerLocked();
                }
            }

            return;
        }

        if (_pendingPartialNeedsDwell)
        {
            _partial = null;
            _pendingPartialNeedsDwell = false;
            if (_finalCount == 0 && !HasInFlightFinalLocked())
            {
                RearmTimerLocked();
            }
        }
        else if (segmentChanged && _finalCount == 0 && !HasInFlightFinalLocked())
        {
            RearmTimerLocked();
        }
    }

    private static string SourceLanguage(string? language) => string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();

    private static int CountWords(string text, string language)
    {
        bool characterBoundaries = TextUnits.IsCharacterLanguage(language);
        int words = 0;
        bool inside = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                inside = false;
            }
            else if ((characterBoundaries || !inside) && Rune.IsLetterOrDigit(rune))
            {
                words++;
                inside = true;
            }
        }

        return words;
    }

    private readonly record struct Work(int SegmentId, string Text, string SourceLanguage, bool IsFinal,
        string? Earliest = null, string? Earlier = null, string? Previous = null);

    private readonly record struct Notice(
        int SegmentId,
        bool IsFinal,
        string? Text = null,
        TranslationUnavailableReason? Reason = null,
        bool RetractStreaming = false,
        bool FromStreamingPreview = false);
    private readonly record struct Sample(int Tokens, double Seconds);

    private sealed class Flight
    {
        public Work Work;
        public TranslationCacheKey Key;
        public CancellationTokenSource? Cancellation;
        public Task? CancelTask;
        public long StartedAt;
        public long FailureVersion;
        public bool Suppressed;
        public bool Abandoned;
        public bool ProviderDone;
        public bool Ready;
        public bool PublishedStreamingText;
        public bool PendingStreamingRetraction;
        public bool StreamingSuperseded;
        public string? PendingStreamingText;
        public TranslationResult? Result;
        public TimeSpan Elapsed;

        public void Clear()
        {
            Cancellation!.Dispose();
            Cancellation = null;
            CancelTask = null;
            Work = default;
            Key = default;
            StartedAt = 0;
            Suppressed = Abandoned = ProviderDone = Ready = PublishedStreamingText = PendingStreamingRetraction = StreamingSuperseded = false;
            PendingStreamingText = null;
            Result = null;
        }
    }
}
