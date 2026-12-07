using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Translation.Scheduling;

/// <summary>
/// Schedules translations for one caption stream: committed prefixes of the live utterance as they arrive, and finals.
/// One path serves local (Opus-MT) and remote (OpenAI-compatible, streaming or not) translators.
/// </summary>
/// <remarks>
/// <para>
/// Prefixes: <see cref="OnPartial"/> submits the stable prefix the caption engine committed (every few words, at a
/// pause or punctuation). There is one pending slot and the newest prefix wins it; there is no debounce and no
/// throughput gate. At most one prefix call runs at a time:
/// </para>
/// <list type="bullet">
/// <item>
/// Local: a running call is never cancelled (inference cannot be interrupted, so cancelling only wastes the CPU it
/// spent). When it completes, the newest pending prefix starts, no sooner than <see cref="MinimumLocalPrefixInterval"/>
/// or 1.25 times the moving average call time after the previous prefix call started, whichever is longer, so local
/// translation never takes more than its share of the CPU and adapts live to the machine.
/// </item>
/// <item>
/// Remote: tokens stream into the provisional translation as they arrive. A newer prefix cancels the running prefix
/// call only while that call has produced no output and is younger than <see cref="RemoteCancelWindow"/>; otherwise it
/// finishes and the newer prefix waits (latest wins). With two remote slots, the second one is kept for finals.
/// </item>
/// </list>
/// <para>
/// Finals: <see cref="OnFinal"/> queues a final; finals start oldest first (FIFO) ahead of any prefix. A final whose
/// text the last translated prefix of its segment already covers publishes that translation at no cost. When two or
/// more finals are waiting, consecutive ones in the same language are coalesced into one request of at most
/// <see cref="MaxCoalescedCharacters"/> characters, published under the newest of them, so translation catches up in
/// one call. A final never cancels a prefix call of its segment that has started producing output.
/// </para>
/// <para>
/// Publication: a prefix translation is published while no final translation of its segment or a later one has been
/// published, so a provisional line never replaces a final one. Results publish as observed by the notification
/// worker, in order, outside scheduler locks.
/// </para>
/// <para>
/// Bounds: at most one pending prefix and 128 queued finals (overflow drops the oldest final); provider calls never
/// exceed the translator's slots (one for a local translator, two for a remote translator advertising concurrency of
/// at least two), and there is one one-shot timer armed for the earliest pending pacing, backoff, or per-request
/// deadline (disarmed when idle). Each request uses up to two preceding source finals; the LRU holds up to 512 entries
/// (2,048 UTF-16 code units per source key and 4,096 per result). Every provider call is bounded by a per-request
/// deadline (default <see cref="DefaultRequestDeadline"/>): on expiry the request is cancelled, abandoned (its late
/// result is never published or cached), and reported as <see cref="TranslationUnavailableReason.Timeout"/> using
/// standard failure backoff. An abandoned call keeps its slot until the provider returns, so at most one abandoned call
/// per slot can be outstanding. While every slot is held by an abandoned call the provider is stalled: each queued or
/// new uncached final is published at once as <see cref="TranslationUnavailableReason.Stalled"/>
/// (<see cref="TranslationUnavailableEvent.IsFinal"/> set) instead of starting a call, and prefixes are skipped.
/// Work resumes when an abandoned call returns. Failures back off exponentially (250 ms to 2 s) and suspend prefixes
/// until a final succeeds again.
/// </para>
/// <para>
/// <see cref="ITranslator"/> implementations own output sanitisation (<see cref="OutputSanitizer"/>) and report
/// rejected outputs via <see cref="TranslationStatus.ValidationFailed"/>, which this scheduler surfaces as
/// <see cref="TranslationUnavailableReason.InvalidOutput"/> (along with empty or whitespace-only
/// <see cref="TranslationStatus.Success"/> results). Callers should pass the detected source language rather than
/// <c>"auto"</c> whenever known so same-language skipping applies accurately. The caller owns the translator. Target
/// language and glossary apply for the scheduler's lifetime.
/// </para>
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

    /// <summary>The shortest time between the starts of two local prefix calls.</summary>
    public static readonly TimeSpan MinimumLocalPrefixInterval = TimeSpan.FromMilliseconds(1_500);

    /// <summary>A remote prefix call younger than this that has produced no output yet may be replaced by a newer one.</summary>
    public static readonly TimeSpan RemoteCancelWindow = TimeSpan.FromMilliseconds(400);

    /// <summary>The longest request that coalesced finals form.</summary>
    public const int MaxCoalescedCharacters = 400;

    private const int QueueCapacity = 128;
    private const int DefaultMaxContextFinals = 2;
    private const int MaxSupportedContextFinals = 3;
    private const double LocalIntervalFactor = 1.25;
    private const double CallTimeSmoothing = 0.3;

    [ThreadStatic]
    private static TranslationScheduler? s_publishing;

    private readonly Lock _gate = new();
    private readonly ITranslator _translator;
    private readonly bool _local;
    private readonly string _target;
    private readonly Glossary? _glossary;
    private readonly TimeProvider _time;
    private readonly TimeSpan _requestDeadline;
    private readonly int _maxContextFinals;
    private readonly bool _coalesceFinals;
    private readonly Flight[] _flights;

    private Work[]? _finals;
    private int _oldestFinal;
    private int _finalCount;
    private string? _previousFinal;
    private string? _earlierFinal;
    private string? _earliestFinal;

    private Work? _partial;
    private Notice? _heldPrefix;
    private long _liveSegment = (long)int.MinValue - 1;
    private long _latestFinalSegment = (long)int.MinValue - 1;
    private long _finalPublishedSegment = (long)int.MinValue - 1;
    private long _highestPublishedSegment = (long)int.MinValue - 1;
    private bool _hasActiveStreamingSegment;
    private int _activeStreamingSegment;
    private int _activeStreamingPreviewLength;

    private long _lastPrefixStart;
    private bool _prefixStarted;
    private double _callTicks;
    private bool _hasCallTime;
    private int _lastPrefixSegment;
    private string? _lastPrefixSource;
    private string? _lastPrefixTranslation;

    private TranslationCache? _cache;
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

    /// <param name="coalesceFinals">
    /// Join a backlog of two or more queued finals into one request (see remarks). The joined translation is published
    /// under the newest final's ID only, so the earlier ones get no translation of their own.
    /// </param>
    public TranslationScheduler(ITranslator translator, string targetLanguage, Glossary? glossary = null,
        TimeProvider? timeProvider = null, TimeSpan? requestDeadline = null, int maxContextFinals = DefaultMaxContextFinals,
        bool coalesceFinals = true)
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

        TranslatorCapabilities capabilities = translator.Capabilities;
        _translator = translator;
        _local = capabilities.Kind == TranslatorKind.Local;
        _target = target;
        _glossary = glossary;
        _time = timeProvider ?? TimeProvider.System;
        _requestDeadline = deadline;
        _maxContextFinals = maxContextFinals;
        _coalesceFinals = coalesceFinals;
        _flights = capabilities.Kind == TranslatorKind.Remote && capabilities.MaxConcurrency >= 2
            ? [new Flight(), new Flight()]
            : [new Flight()];
    }

    /// <summary>
    /// Notifications are serialized on a worker, outside scheduler locks, in the order results are observed. Finals
    /// publish in submission order (coalesced finals under the newest of their IDs). A prefix translation of a segment
    /// never publishes after a final translation of that segment or a later one.
    /// </summary>
    public event Action<TranslationUpdatedEvent>? TranslationUpdated;

    /// <summary>Publishes on the same worker and with the same ordering as <see cref="TranslationUpdated"/>.</summary>
    public event Action<TranslationUnavailableEvent>? TranslationUnavailable;

    /// <summary>
    /// Whether the dispatch loop is queued or running. It starts provider calls synchronously, so once it is idle every
    /// call it decided on has reached the translator (for deterministic tests).
    /// </summary>
    internal bool IsDispatching
    {
        get
        {
            lock (_gate)
            {
                return _dispatching;
            }
        }
    }

    /// <summary>The current minimum interval between local prefix calls (for diagnostics and tests).</summary>
    public TimeSpan LocalPrefixInterval
    {
        get
        {
            lock (_gate)
            {
                return LocalPrefixIntervalLocked();
            }
        }
    }

    /// <summary>
    /// Submits a committed prefix of the live utterance to translate. Live segment IDs must increase when the stream
    /// starts a new segment. The newest prefix replaces any pending one; prefixes of a segment whose final was already
    /// submitted are ignored.
    /// </summary>
    public void OnPartial(int segmentId, string committedText, string? language)
    {
        ArgumentNullException.ThrowIfNull(committedText);
        if (string.IsNullOrWhiteSpace(committedText))
        {
            return;
        }

        string sourceLanguage = SourceLanguage(language);
        lock (_gate)
        {
            if (_stop is not null || segmentId <= _latestFinalSegment || segmentId < _liveSegment)
            {
                return;
            }

            _liveSegment = segmentId;
            if ((_partial is { } pending && pending.SegmentId == segmentId &&
                    pending.Text == committedText && pending.SourceLanguage == sourceLanguage) ||
                (segmentId == _lastPrefixSegment && committedText == _lastPrefixSource))
            {
                // Already pending, or already translated and shown.
                return;
            }

            foreach (Flight flight in _flights)
            {
                if (flight.Cancellation is not null && !flight.Work.IsFinal && !flight.Suppressed &&
                    flight.Work.SegmentId == segmentId && flight.Work.Text == committedText)
                {
                    // Already translating exactly this prefix.
                    _partial = null;
                    return;
                }
            }

            _partial = new Work(segmentId, committedText, sourceLanguage, IsFinal: false);
            CancelReplaceablePrefixesLocked(segmentId);
            WakeForPrefixLocked();
        }
    }

    /// <summary>
    /// Starts the dispatcher only when the pending prefix can start now. Otherwise whatever blocks it (a running call,
    /// a queued final, the pacing timer) wakes the dispatcher when it ends, so prefix ingress allocates nothing.
    /// </summary>
    private void WakeForPrefixLocked()
    {
        if (_finalCount > 0 || !CanTranslatePartialLocked())
        {
            return;
        }

        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is not null)
            {
                return;
            }
        }

        if (_abandonedFlights >= _flights.Length)
        {
            return;
        }

        if (_local && _prefixStarted && RemainingWaitLocked(_lastPrefixStart, LocalPrefixIntervalLocked()) is { } wait)
        {
            RearmTimerLocked(wait);
            return;
        }

        WakeLocked();
    }

    /// <summary>
    /// Submits a final, including finals whose live caption has moved on. Timing belongs to the source caption and
    /// stays with its owner. Identical language pairs require no translation. A pending prefix of this or an earlier
    /// segment is dropped; a running prefix call is only cancelled while a newer one could replace it (see remarks).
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
            if (_partial is { } pending && pending.SegmentId <= segmentId)
            {
                _partial = null;
            }

            CancelReplaceablePrefixesLocked(segmentId);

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
                _heldPrefix = null;
                _hasActiveStreamingSegment = false;
                _activeStreamingPreviewLength = 0;
                _earliestFinal = _earlierFinal = _previousFinal = null;
                _lastPrefixSource = _lastPrefixTranslation = null;
                _cache = null;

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

    private TimeSpan LocalPrefixIntervalLocked()
    {
        var scaled = TimeSpan.FromTicks((long)Math.Min(TimeSpan.MaxValue.Ticks / 2.0, _callTicks * LocalIntervalFactor));
        return scaled > MinimumLocalPrefixInterval ? scaled : MinimumLocalPrefixInterval;
    }

    /// <summary>
    /// Cancels running remote prefix calls of segments up to <paramref name="throughSegment"/> (superseded by a newer
    /// prefix or a final) that produced no output and are younger than <see cref="RemoteCancelWindow"/>. Local calls
    /// are never cancelled.
    /// </summary>
    private void CancelReplaceablePrefixesLocked(long throughSegment)
    {
        if (_local)
        {
            return;
        }

        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is not null && !flight.Work.IsFinal && !flight.Suppressed && !flight.ProducedOutput &&
                flight.Work.SegmentId <= throughSegment &&
                _time.GetElapsedTime(flight.StartedAt) < RemoteCancelWindow)
            {
                CancelLocked(flight);
            }
        }
    }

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
                else if (_stop is null && TryTakeHeldPrefixLocked(out notice))
                {
                    RearmTimerLocked();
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

            Work oldest = _finals![_oldestFinal];
            if (TryCoveredByPrefixLocked(oldest, out notice))
            {
                RemoveFinalLocked(0);
                return true;
            }

            if (_coalesceFinals && _finalCount >= 2)
            {
                Work joined = CoalesceFinalsLocked(out int taken);
                if (TryPrepareWorkLocked(joined, free!, out launch, out notice, out _, out waitDue))
                {
                    for (int i = 0; i < taken; i++)
                    {
                        RemoveFinalLocked(0);
                    }

                    return true;
                }

                return false;
            }

            // Oldest first; a final whose identical text is being translated waits for the cache, and the next one starts.
            for (int offset = 0; offset < _finalCount; offset++)
            {
                if (TryPrepareWorkLocked(_finals[FinalIndex(offset)], free!, out launch, out notice,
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

        if (_partial is not { } pending || !CanTranslatePartialLocked())
        {
            return false;
        }

        if (pending.SegmentId <= _latestFinalSegment)
        {
            _partial = null;
            return false;
        }

        // One prefix call at a time and only while no other call runs: a newer prefix waits for the running one
        // (latest wins), finals keep priority, and the second remote slot stays free for a final.
        if (activeFlights > 0 || !slotAvailable)
        {
            return false;
        }

        if (_local && _prefixStarted)
        {
            waitDue = RemainingWaitLocked(_lastPrefixStart, LocalPrefixIntervalLocked());
            if (waitDue.HasValue)
            {
                return false;
            }
        }

        Work prefix = pending with { Earliest = _earliestFinal, Earlier = _earlierFinal, Previous = _previousFinal };
        if (TryPrepareWorkLocked(prefix, free!, out launch, out notice, out _, out waitDue))
        {
            _partial = null;
            if (launch is not null)
            {
                _lastPrefixStart = launch.StartedAt;
                _prefixStarted = true;
            }
            else if (notice.Text is not null && HasEarlierFinalPendingLocked(prefix.SegmentId))
            {
                // A cached translation also waits for the earlier final, so segments reach the overlay in order.
                _heldPrefix = notice;
                notice = default;
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// A final whose text the last translated prefix of its segment already covers (the same words, give or take the
    /// closing punctuation the engine adds) publishes that translation without a call.
    /// </summary>
    private bool TryCoveredByPrefixLocked(Work final, out Notice notice)
    {
        notice = default;
        if (_lastPrefixTranslation is not { } translation || _lastPrefixSource is not { } source ||
            final.SegmentId != _lastPrefixSegment || !SameWords(final.Text, source))
        {
            return false;
        }

        notice = new Notice(final.SegmentId, IsFinal: true, translation);
        (_cache ??= new TranslationCache()).Set(
            TranslationCacheKey.Create(final.Text, final.SourceLanguage, _target, _glossary), translation);
        return true;
    }

    private static bool SameWords(string final, string prefix)
    {
        ReadOnlySpan<char> a = final.AsSpan().Trim().TrimEnd(".!?。！？");
        ReadOnlySpan<char> b = prefix.AsSpan().Trim().TrimEnd(".!?。！？");
        return a.Equals(b, StringComparison.Ordinal);
    }

    /// <summary>
    /// The oldest queued final, or (under a backlog of two or more) the oldest finals in one language joined into one
    /// request of at most <see cref="MaxCoalescedCharacters"/> characters, under the newest included ID.
    /// </summary>
    private Work CoalesceFinalsLocked(out int taken)
    {
        Work first = _finals![_oldestFinal];
        taken = 1;
        if (_finalCount < 2)
        {
            return first;
        }

        int length = first.Text.Length;
        while (taken < _finalCount)
        {
            Work next = _finals[FinalIndex(taken)];
            if (next.SourceLanguage != first.SourceLanguage || length + 1 + next.Text.Length > MaxCoalescedCharacters)
            {
                break;
            }

            length += 1 + next.Text.Length;
            taken++;
        }

        if (taken == 1)
        {
            return first;
        }

        string[] parts = new string[taken];
        for (int i = 0; i < taken; i++)
        {
            parts[i] = _finals[FinalIndex(i)].Text;
        }

        return first with { SegmentId = _finals[FinalIndex(taken - 1)].SegmentId, Text = string.Join(' ', parts) };
    }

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

    /// <summary>Whether a result for <paramref name="work"/> may still change what the user sees.</summary>
    private bool IsLiveLocked(in Work work) => work.IsFinal || work.SegmentId > _finalPublishedSegment;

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

            // A prefix of a segment the speech has moved on from is superseded: its timeout does not back off.
            if (!wasSuppressed && (work.IsFinal || work.SegmentId == _liveSegment) && IsLiveLocked(work))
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
            if (!string.IsNullOrWhiteSpace(chunk.AccumulatedText))
            {
                // Once tokens stream, a newer prefix lets this call finish instead of cancelling it.
                flight.ProducedOutput = true;
            }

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
            if (work.SegmentId < _highestPublishedSegment || work.SegmentId <= _finalPublishedSegment)
            {
                continue;
            }

            if (!work.IsFinal && HasEarlierFinalPendingLocked(work.SegmentId))
            {
                // Keep the newest preview for when the earlier final has published.
                flight.PendingStreamingRetraction = retract;
                flight.PendingStreamingText = text;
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

            if (_stop is null && !flight.Suppressed && IsLiveLocked(flight.Work))
            {
                notice = AcceptResultLocked(flight);
                if (!flight.Work.IsFinal && notice.Text is not null && HasEarlierFinalPendingLocked(flight.Work.SegmentId))
                {
                    // Translations reach the overlay in segment order: this one waits for the earlier final.
                    _heldPrefix = notice;
                    notice = default;
                }
            }
            else if (_stop is null && flight.Result is { IsSuccess: true } late && !string.IsNullOrWhiteSpace(late.Text))
            {
                // A prefix overtaken by its final still teaches the pacing and the cache.
                RecordCallLocked(flight, late.Text);
            }

            flight.Clear();
            return true;
        }

        return false;
    }

    /// <summary>Publishes a held prefix translation once no earlier final is pending, unless a final superseded it.</summary>
    private bool TryTakeHeldPrefixLocked(out Notice notice)
    {
        notice = default;
        if (_heldPrefix is not { } held || HasEarlierFinalPendingLocked(held.SegmentId))
        {
            return false;
        }

        _heldPrefix = null;
        if (held.SegmentId > _finalPublishedSegment)
        {
            notice = held;
        }

        return true;
    }

    /// <summary>Whether a final of a segment before <paramref name="segmentId"/> is queued or being translated.</summary>
    private bool HasEarlierFinalPendingLocked(int segmentId)
    {
        for (int i = 0; i < _finalCount; i++)
        {
            if (_finals![FinalIndex(i)].SegmentId < segmentId)
            {
                return true;
            }
        }

        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is not null && !flight.Ready && flight.Work.IsFinal && flight.Work.SegmentId < segmentId)
            {
                return true;
            }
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

            RecordCallLocked(flight, result.Text);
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

    /// <summary>Caches a successful call, remembers a prefix translation, and updates the moving call time.</summary>
    private void RecordCallLocked(Flight flight, string translation)
    {
        Work work = flight.Work;
        (_cache ??= new TranslationCache()).Set(flight.Key, translation);
        if (!work.IsFinal && work.SegmentId >= _lastPrefixSegment)
        {
            _lastPrefixSegment = work.SegmentId;
            _lastPrefixSource = work.Text;
            _lastPrefixTranslation = translation;
        }

        double ticks = Math.Max(0, flight.Elapsed.Ticks);
        _callTicks = _hasCallTime ? (CallTimeSmoothing * ticks) + ((1 - CallTimeSmoothing) * _callTicks) : ticks;
        _hasCallTime = true;
    }

    private bool CanTranslatePartialLocked() => _failures == 0 && !IsStalledLocked();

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

        if (notice.IsFinal && notice.SegmentId > _finalPublishedSegment)
        {
            _finalPublishedSegment = notice.SegmentId;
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

            // Any provisional translation counts, streamed or not: a later segment (or a coalesced final that covers
            // this one) retracts it, so it is never kept beside the text that replaces it. A failed final of the same
            // segment retracts it too, and the failure surfaces as the segment's state.
            if (!notice.IsFinal)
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

    private static string SourceLanguage(string? language) => string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();

    private readonly record struct Work(int SegmentId, string Text, string SourceLanguage, bool IsFinal,
        string? Earliest = null, string? Earlier = null, string? Previous = null);

    private readonly record struct Notice(
        int SegmentId,
        bool IsFinal,
        string? Text = null,
        TranslationUnavailableReason? Reason = null,
        bool RetractStreaming = false,
        bool FromStreamingPreview = false);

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
        public bool ProducedOutput;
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
            Suppressed = Abandoned = ProviderDone = Ready = ProducedOutput = PublishedStreamingText = PendingStreamingRetraction = StreamingSuperseded = false;
            PendingStreamingText = null;
            Result = null;
        }
    }
}
