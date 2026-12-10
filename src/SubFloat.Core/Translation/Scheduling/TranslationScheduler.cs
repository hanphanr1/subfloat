using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Translation.Scheduling;

/// <summary>
/// Schedules translations for one caption stream: committed prefixes of the live utterance as they arrive, and finals.
/// One path serves local (Opus-MT) and remote (OpenAI-compatible, streaming or not) translators.
/// </summary>
/// <remarks>
/// <para>
/// The latest committed prefix occupies one pending slot. Finals have priority and occupy one other slot.
/// A fresh pending final can merge with its successor within the character budget. Older pending work is dropped
/// once a newer segment exists and the freshness deadline has passed.
/// </para>
/// <para>
/// Local calls run one at a time. Remote calls pipeline up to three segments, while replacing an unproductive
/// young prefix when possible. Live publication advances monotonically, and late finals remain available to history.
/// Notifications are serialized outside scheduler locks.
/// </para>
/// <para>
/// A one-shot timer handles pacing, backoff and request deadlines. Each request uses recent source finals.
/// The LRU holds up to 512 entries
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
    public static readonly TimeSpan MinimumLocalPrefixInterval = TimeSpan.Zero;

    /// <summary>A remote prefix call younger than this that has produced no output yet may be replaced by a newer one.</summary>
    public static readonly TimeSpan RemoteCancelWindow = TimeSpan.FromMilliseconds(400);

    /// <summary>The longest request that coalesced finals form.</summary>
    public const int MaxCoalescedCharacters = 180;

    private static readonly TimeSpan MaxMergeAge = TimeSpan.FromMilliseconds(800);
    public static readonly TimeSpan MaxFreshnessAge = TimeSpan.FromMilliseconds(1_200);

    /// <summary>
    /// A stale final younger than this still gets one provider call instead of being dropped, so a long forced final
    /// that waited behind its own slow prefix call is translated rather than left without Vietnamese.
    /// </summary>
    public static readonly TimeSpan MaxStaleFinalRescueAge = TimeSpan.FromMilliseconds(3_000);

    /// <summary>A retained prefix translation stands in for a stale final only when its source covers this share of it.</summary>
    private const double MinStaleFinalPrefixCoverage = 0.6;
    private const int DefaultMaxContextFinals = 2;
    private const int MaxSupportedContextFinals = 3;
    private const double LocalIntervalFactor = 1.0;
    private static readonly TimeSpan MaxRefinementAge = TimeSpan.FromMilliseconds(2_500);
    private const int MaxSentenceChunks = 4;
    private const int MaxSentenceChars = 600;
    private const int MaxLocalRefinementChars = 300;
    private const int MaxLocalRefinementCallMs = 1_200;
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

    private Work? _pendingFinal;
    private TranslationSchedulerMetrics _metrics;
    private string? _previousFinal;
    private string? _earlierFinal;
    private string? _earliestFinal;
    private (int Segment, TranslationContextPair Pair)[]? _contextPairs;
    private int _contextPairNext;
    private int _contextPairCount;

    private Work? _pendingPartial;
    private Work? _pendingRefinement;
    private SentenceBuffer _sentence;
    private int _incrementalPrefixes;
    private long _lastDisplayedFinal = (long)int.MinValue - 1;
    private long _liveSegment = (long)int.MinValue - 1;
    private long _latestFinalSegment = (long)int.MinValue - 1;
    private long _finalPublishedSegment = (long)int.MinValue - 1;
    private long _highestDisplayedSegmentId = (long)int.MinValue - 1;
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
        int slots = _local ? 1 : Math.Clamp(capabilities.MaxConcurrency, 1, 3);
        _flights = new Flight[slots];
        for (int index = 0; index < slots; index++)
        {
            _flights[index] = new Flight();
        }
    }

    /// <summary>
    /// Notifications are serialized on a worker outside scheduler locks. Late finals are marked history-only.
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

    internal int PendingFinalCount
    {
        get
        {
            lock (_gate)
            {
                return _pendingFinal.HasValue ? 1 : 0;
            }
        }
    }

    public TranslationSchedulerMetrics GetMetrics()
    {
        lock (_gate)
        {
            return _metrics;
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
        if (!SimultaneousPrefixPolicy.MeetsMinimumPartialLength(committedText.AsSpan(), sourceLanguage))
        {
            return;
        }
        lock (_gate)
        {
            if (_stop is not null || segmentId <= _latestFinalSegment || segmentId < _liveSegment)
            {
                return;
            }

            _liveSegment = segmentId;
            if ((_pendingPartial is { } pending && pending.SegmentId == segmentId &&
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
                    _pendingPartial = null;
                    return;
                }
            }

            GiveLiveWorkPriorityLocked(segmentId);
            _pendingPartial = new Work(segmentId, committedText, sourceLanguage, IsFinal: false, _time.GetTimestamp());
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
        if ((_local && _pendingFinal is not null) || !CanTranslatePartialLocked() ||
            !HasPrefixSlotLocked(_pendingPartial!.Value.SegmentId))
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
    public void OnFinal(int segmentId, string text, TimeSpan start, TimeSpan end, string? language, bool endsUtterance = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        string sourceLanguage = SourceLanguage(language);

        lock (_gate)
        {
            if (_stop is not null)
            {
                return;
            }

            GiveLiveWorkPriorityLocked(segmentId);
            bool inOrder = segmentId > _latestFinalSegment;
            _latestFinalSegment = Math.Max(_latestFinalSegment, segmentId);
            if (_pendingPartial is { } pending && pending.SegmentId <= segmentId)
            {
                if (IsStaleLocked(pending))
                {
                    DropStaleLocked();
                }

                _pendingPartial = null;
            }

            CancelReplaceablePrefixesLocked(segmentId, finalText: text);

            var final = new Work(segmentId, text, sourceLanguage, IsFinal: true, _time.GetTimestamp(),
                _earliestFinal, _earlierFinal, _previousFinal);
            if (_pendingFinal is { } previous)
            {
                if (segmentId < previous.SegmentId)
                {
                    DropStaleLocked();
                    return;
                }

                if (_coalesceFinals && segmentId > previous.SegmentId &&
                    string.Equals(sourceLanguage, previous.SourceLanguage, StringComparison.OrdinalIgnoreCase) &&
                    text.Length < MaxCoalescedCharacters &&
                    previous.Text.Length <= MaxCoalescedCharacters - text.Length - 1 &&
                    _time.GetElapsedTime(previous.EnqueuedAt) <= MaxMergeAge)
                {
                    final = previous with { SegmentId = segmentId, Text = string.Concat(previous.Text, " ", text) };
                    _metrics = _metrics with { MergedStaleChunks = _metrics.MergedStaleChunks + 1 };
                }
                else
                {
                    DropStaleLocked();
                }
            }

            _pendingFinal = final;
            if (inOrder)
            {
                TrackSentenceLocked(segmentId, text, sourceLanguage, endsUtterance);
            }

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
                _pendingFinal = null;
                _pendingPartial = null;
                _pendingRefinement = null;
                _sentence = default;
                _hasActiveStreamingSegment = false;
                _activeStreamingPreviewLength = 0;
                _earliestFinal = _earlierFinal = _previousFinal = null;
                _contextPairs = null;
                _contextPairCount = 0;
                _contextPairNext = 0;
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

    private TimeSpan LocalPrefixIntervalLocked()
    {
        var scaled = TimeSpan.FromTicks((long)Math.Min(TimeSpan.MaxValue.Ticks / 2.0, _callTicks * LocalIntervalFactor));
        return scaled > MinimumLocalPrefixInterval ? scaled : MinimumLocalPrefixInterval;
    }

    /// <summary>
    /// Cancels running prefix calls of segments up to <paramref name="throughSegment"/> superseded by a newer prefix
    /// or a final. Remote prefixes are cancelled while younger than <see cref="RemoteCancelWindow"/> with no output;
    /// local greedy prefixes are preempted when superseded by a final (unless the in-flight prefix already matches the
    /// final's words) or by a newer segment's partial, so finals and new utterances never queue behind obsolete decodes.
    /// </summary>
    private void CancelReplaceablePrefixesLocked(long throughSegment, string? finalText = null)
    {
        if (_local)
        {
            foreach (Flight flight in _flights)
            {
                if (flight.Cancellation is null || flight.Work.IsFinal || flight.Suppressed)
                {
                    continue;
                }

                if (finalText is not null)
                {
                    if (flight.Work.SegmentId <= throughSegment
                        && !(flight.Work.SegmentId == throughSegment && SameWords(finalText, flight.Work.Text)))
                    {
                        CancelLocked(flight);
                    }
                }
                else if (flight.Work.SegmentId < throughSegment)
                {
                    CancelLocked(flight);
                }
            }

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
                    PreparePublishLocked(ref notice);
                }
            }

            if (launch is not null)
            {
                _ = TranslateAsync(launch, CreateRequest(launchWork), token, startedAt);
            }
            else
            {
                Publish(notice);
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
        if (_pendingFinal is { } final)
        {
            // A final is what history keeps, so a stale one is never dropped while a cheap answer exists: the
            // covering prefix or the cache (0 calls), then one bounded rescue call while it is still young enough,
            // then the retained translation of a word prefix covering most of it. Only the newest final can be
            // pending, so at most one rescue call is ever owed.
            if (IsStaleLocked(final) && !CanRescueStaleFinalLocked(final))
            {
                if (TryCoveredByPrefixLocked(final, out notice) ||
                    TryCachedFinalLocked(final, out notice) ||
                    TryStaleFinalPrefixFallbackLocked(final, out notice))
                {
                    _pendingFinal = null;
                    return true;
                }

                _pendingFinal = null;
                DropStaleLocked();
                return true;
            }

            if (!slotAvailable && !IsStalledLocked())
            {
                return false;
            }

            if (TryCoveredByPrefixLocked(final, out notice) ||
                TryPrepareWorkLocked(final, free!, out launch, out notice, out waitDue))
            {
                _pendingFinal = null;
                return true;
            }

            // A final waiting for an identical in-flight result still leaves other remote slots usable.
            if (_local || _pendingPartial is null)
            {
                return false;
            }
        }

        if (_pendingPartial is not { } pending)
        {
            return TryDispatchRefinementLocked(free, activeFlights, slotAvailable, out launch, out notice);
        }

        if (IsStaleLocked(pending) || pending.SegmentId <= _latestFinalSegment)
        {
            _pendingPartial = null;
            DropStaleLocked();
            return true;
        }

        if (!CanTranslatePartialLocked() || !slotAvailable || !HasPrefixSlotLocked(pending.SegmentId))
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
        if (TryPrepareWorkLocked(prefix, free!, out launch, out notice, out waitDue))
        {
            _pendingPartial = null;
            if (launch is not null)
            {
                _lastPrefixStart = launch.StartedAt;
                _prefixStarted = true;
            }
            return true;
        }

        return false;
    }

    private void TrackSentenceLocked(int segmentId, string text, string language, bool endsUtterance)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty || trimmed.Length > MaxSentenceChars ||
            string.Equals(language, _target, StringComparison.OrdinalIgnoreCase))
        {
            _sentence = default;
            return;
        }

        bool continuation = _sentence is { Text: { } previous, Chunks: < MaxSentenceChunks } &&
            (long)_sentence.LastSegmentId + 1 == segmentId &&
            previous.Length + 1 + trimmed.Length <= MaxSentenceChars &&
            string.Equals(language, _sentence.Language, StringComparison.OrdinalIgnoreCase);

        _sentence = continuation
            ? _sentence with { Text = string.Concat(_sentence.Text, " ", trimmed), LastSegmentId = segmentId, Chunks = _sentence.Chunks + 1 }
            : new SentenceBuffer(segmentId, segmentId, language, text.Length == trimmed.Length ? text : trimmed.ToString(), 1,
                _earliestFinal, _earlierFinal, _previousFinal);

        if (!endsUtterance && trimmed[^1] is not ('.' or '?' or '!' or '。' or '？' or '！'))
        {
            return;
        }

        if (_sentence.Chunks >= 2 || (!_local && _lastPrefixSegment == segmentId && _incrementalPrefixes >= 2 &&
            _lastPrefixSource is { } prefix && HasSixWords(prefix)))
        {
            if (_pendingRefinement is not null)
            {
                CountDroppedRefinementLocked();
            }

            // Context is what preceded the sentence: its own chunks are the text being re-translated.
            _pendingRefinement = new Work(segmentId, _sentence.Text!, language, IsFinal: true, _time.GetTimestamp(),
                _sentence.Earliest, _sentence.Earlier, _sentence.Previous, RefinementStartSegmentId: _sentence.FirstSegmentId);
        }

        _sentence = default;
    }

    private static bool HasSixWords(ReadOnlySpan<char> text)
    {
        int count = 0;
        bool insideWord = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                insideWord = false;
            }
            else if (!insideWord)
            {
                insideWord = true;
                if (++count >= 6)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void GiveLiveWorkPriorityLocked(int segmentId)
    {
        if (_pendingRefinement is { } pending && segmentId > pending.SegmentId)
        {
            _pendingRefinement = null;
            CountDroppedRefinementLocked();
        }

        int busy = _abandonedFlights;
        Flight? refinement = null;
        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is not null)
            {
                busy++;
                if (flight.Work.IsRefinement && !flight.Suppressed)
                {
                    refinement = flight;
                }
            }
        }

        if (refinement is not null && busy >= _flights.Length)
        {
            CancelLocked(refinement);
            CountDroppedRefinementLocked();
        }
    }

    private bool TryDispatchRefinementLocked(Flight? free, int activeFlights, bool slotAvailable,
        out Flight? launch, out Notice notice)
    {
        launch = null;
        notice = default;
        if (_pendingRefinement is not { } work)
        {
            return false;
        }

        if (!IsRecentRefinementLocked(work) || _failures != 0 ||
            (_local && (work.Text.Length > MaxLocalRefinementChars ||
                (_hasCallTime && _callTicks > TimeSpan.FromMilliseconds(MaxLocalRefinementCallMs).Ticks))))
        {
            _pendingRefinement = null;
            CountDroppedRefinementLocked();
            return true;
        }

        // Wait for the anchor's final, then use only spare capacity. A refinement never queues behind live work.
        if (!slotAvailable || Array.Exists(_flights, static flight => flight.Work.IsRefinement) ||
            (_lastDisplayedFinal != work.SegmentId && activeFlights > 0))
        {
            return false;
        }

        _pendingRefinement = null;
        if (_lastDisplayedFinal != work.SegmentId)
        {
            CountDroppedRefinementLocked();
            return true;
        }

        StartFlightLocked(work, free!, key: default);
        launch = free;
        return true;
    }

    private bool IsRecentRefinementLocked(in Work work) =>
        (long)work.SegmentId + 1 >= Math.Max(_liveSegment, _latestFinalSegment) &&
        work.SegmentId >= _highestDisplayedSegmentId && _time.GetElapsedTime(work.EnqueuedAt) <= MaxRefinementAge;

    private void CountCompletedLocked(bool isFinal) =>
        _metrics = isFinal
            ? _metrics with { CompletedFinals = _metrics.CompletedFinals + 1 }
            : _metrics with { CompletedPrefixes = _metrics.CompletedPrefixes + 1 };

    private void CountDroppedRefinementLocked() =>
        _metrics = _metrics with { DroppedRefinements = _metrics.DroppedRefinements + 1 };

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

        notice = new Notice(final.SegmentId, IsFinal: true, translation, Source: final.Text);
        CountCompletedLocked(isFinal: true);
        (_cache ??= new TranslationCache()).Set(
            TranslationCacheKey.Create(final.Text, final.SourceLanguage, _target, _glossary), translation);
        return true;
    }

    private bool TryCachedFinalLocked(Work final, out Notice notice)
    {
        notice = default;
        if (_cache is null)
        {
            return false;
        }

        var key = TranslationCacheKey.Create(final.Text, final.SourceLanguage, _target, _glossary);
        if (!_cache.TryGet(key, out string? cached))
        {
            return false;
        }

        notice = new Notice(final.SegmentId, IsFinal: true, cached, Source: final.Text);
        CountCompletedLocked(isFinal: true);
        return true;
    }

    /// <summary>
    /// A stale final is still owed one call while it is young, nothing failed recently and no call has timed out.
    /// Only the newest final is ever pending (<see cref="OnFinal"/> replaces or merges older ones), so the rescue
    /// debt is bounded to a single call.
    /// </summary>
    private bool CanRescueStaleFinalLocked(in Work final) =>
        _failures == 0 && _abandonedFlights == 0 && _time.GetElapsedTime(final.EnqueuedAt) <= MaxStaleFinalRescueAge;

    /// <summary>
    /// Last resort for a stale final past its rescue window: publish the retained translation of this segment's
    /// latest prefix when that prefix's words open the final and cover most of it, so a finalized caption is not
    /// left without Vietnamese. Makes no call and never writes the cache under the final's full text.
    /// </summary>
    private bool TryStaleFinalPrefixFallbackLocked(in Work final, out Notice notice)
    {
        notice = default;
        if (_lastPrefixTranslation is not { Length: > 0 } translation ||
            _lastPrefixSource is not { Length: > 0 } source ||
            final.SegmentId != _lastPrefixSegment ||
            !IsCoveringWordPrefix(source, final.Text, MinStaleFinalPrefixCoverage))
        {
            return false;
        }

        notice = new Notice(final.SegmentId, IsFinal: true, translation, Source: final.Text);
        CountCompletedLocked(isFinal: true);
        return true;
    }

    /// <summary>
    /// True when the letters and digits of <paramref name="prefix"/> open those of <paramref name="final"/>
    /// (ignoring case, spacing and punctuation the final pass may add) and cover at least
    /// <paramref name="minCoverage"/> of them. Allocation-free.
    /// </summary>
    internal static bool IsCoveringWordPrefix(string prefix, string final, double minCoverage)
    {
        int p = 0;
        int f = 0;
        int matched = 0;
        while (true)
        {
            while (p < prefix.Length && !char.IsLetterOrDigit(prefix[p]))
            {
                p++;
            }

            while (f < final.Length && !char.IsLetterOrDigit(final[f]))
            {
                f++;
            }

            if (p == prefix.Length)
            {
                break;
            }

            if (f == final.Length || char.ToLowerInvariant(prefix[p]) != char.ToLowerInvariant(final[f]))
            {
                return false;
            }

            matched++;
            p++;
            f++;
        }

        if (matched == 0)
        {
            return false;
        }

        // The prefix must end on a word boundary of the final, never inside one of its words.
        if (f < final.Length && char.IsLetterOrDigit(final[f]) && f > 0 && char.IsLetterOrDigit(final[f - 1]))
        {
            return false;
        }

        int total = matched;
        for (; f < final.Length; f++)
        {
            if (char.IsLetterOrDigit(final[f]))
            {
                total++;
            }
        }

        return matched >= minCoverage * total;
    }

    private static bool SameWords(string final, string prefix)
    {
        ReadOnlySpan<char> a = final.AsSpan().Trim().TrimEnd(".!?。！？");
        ReadOnlySpan<char> b = prefix.AsSpan().Trim().TrimEnd(".!?。！？");
        return a.Equals(b, StringComparison.Ordinal);
    }

    private void DropStaleLocked() =>
        _metrics = _metrics with { DroppedStaleChunks = _metrics.DroppedStaleChunks + 1 };

    private bool IsStaleLocked(in Work work) =>
        work.SegmentId < Math.Max(_liveSegment, _latestFinalSegment) &&
        _time.GetElapsedTime(work.EnqueuedAt) > MaxFreshnessAge;

    private bool HasPrefixSlotLocked(int segmentId)
    {
        int busy = _abandonedFlights;
        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is null)
            {
                continue;
            }

            if (!flight.Work.IsFinal && !flight.Suppressed && flight.Work.SegmentId == segmentId)
            {
                return false;
            }

            busy++;
        }

        return busy < _flights.Length;
    }

    private bool TryPrepareWorkLocked(Work work, Flight free, out Flight? launch, out Notice notice,
        out TimeSpan? waitDue)
    {
        launch = null;
        notice = default;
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
            notice = new Notice(work.SegmentId, work.IsFinal, cached, Source: work.IsFinal ? work.Text : null);
            CountCompletedLocked(work.IsFinal);
            return true;
        }

        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is not null && !flight.Suppressed && !flight.Work.IsRefinement && flight.Key == key)
            {
                // Keep the duplicate pending until the active result can populate the cache.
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

        StartFlightLocked(work, free, key);
        launch = free;
        return true;
    }

    private void StartFlightLocked(Work work, Flight free, TranslationCacheKey key)
    {
        free.Work = work;
        free.Key = key;
        free.Cancellation = new CancellationTokenSource();
        free.StartedAt = _time.GetTimestamp();
        free.FailureVersion = _failureVersion;
        _outstandingCalls++;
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
            isPartial: !work.IsFinal, contextPairs: GetContextPairs(work.RefinementStartSegmentId ?? work.SegmentId),
            isRefinement: work.IsRefinement);
    }

    private TranslationContextPair[]? GetContextPairs(int segmentId)
    {
        // Only the dispatch worker writes context. Stop can release it from another thread.
        lock (_gate)
        {
            if (_contextPairs is not { } pairs)
            {
                return null;
            }

            Span<int> eligible = stackalloc int[MaxSupportedContextFinals];
            int count = 0;
            for (int offset = 0; offset < _contextPairCount; offset++)
            {
                int slot = (_contextPairNext - _contextPairCount + offset + pairs.Length) % pairs.Length;
                if (pairs[slot].Segment < segmentId)
                {
                    eligible[count++] = slot;
                }
            }

            if (count == 0)
            {
                return null;
            }

            // Out-of-order remote completions insert pairs out of order; the prompt reads them oldest first.
            for (int index = 1; index < count; index++)
            {
                int slot = eligible[index];
                int insert = index;
                while (insert > 0 && pairs[eligible[insert - 1]].Segment > pairs[slot].Segment)
                {
                    eligible[insert] = eligible[insert - 1];
                    insert--;
                }

                eligible[insert] = slot;
            }

            var snapshot = new TranslationContextPair[count];
            for (int index = 0; index < count; index++)
            {
                snapshot[index] = pairs[eligible[index]].Pair;
            }
            return snapshot;
        }
    }

    private void RememberContextPairLocked(int segmentId, string source, string target)
    {
        const int maxPairSideChars = 300;
        if (_local || _maxContextFinals == 0 || source.Length > maxPairSideChars || target.Length > maxPairSideChars)
        {
            return;
        }

        _contextPairs ??= new (int, TranslationContextPair)[MaxSupportedContextFinals];
        _contextPairs[_contextPairNext] = (segmentId, new TranslationContextPair(source, target));
        _contextPairNext = (_contextPairNext + 1) % _contextPairs.Length;
        _contextPairCount = Math.Min(_contextPairCount + 1, _contextPairs.Length);
    }

    private async Task TranslateAsync(Flight flight, TranslationRequest request, CancellationToken token, long started)
    {
        TranslationResult? result = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!request.IsRefinement && _translator is IStreamingTranslator { SupportsStreaming: true } streamingTranslator)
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
                if (_stop is null && (_pendingFinal is not null || _pendingPartial is not null || _pendingRefinement is not null))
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
                RemainingFlightTimeLocked(flight) > TimeSpan.Zero)
            {
                continue;
            }

            Work work = flight.Work;
            bool wasSuppressed = flight.Suppressed;
            bool hadStreaming = flight.PublishedStreamingText || (_hasActiveStreamingSegment && _activeStreamingSegment == work.SegmentId);
            AbandonLocked(index);

            if (work.IsRefinement)
            {
                if (!wasSuppressed)
                {
                    CountDroppedRefinementLocked();
                }

                return true;
            }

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
            if (work.SegmentId < _highestDisplayedSegmentId || work.SegmentId <= _finalPublishedSegment)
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
            notice = new Notice(work.SegmentId, IsFinal: false, Text: text);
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

            if (_stop is null && flight.Work.IsRefinement)
            {
                if (!flight.Suppressed)
                {
                    notice = AcceptRefinementLocked(flight);
                }
            }
            else if (_stop is null && !flight.Suppressed && IsLiveLocked(flight.Work))
            {
                notice = AcceptResultLocked(flight);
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

    private Notice AcceptRefinementLocked(Flight flight)
    {
        Work work = flight.Work;
        if (IsRecentRefinementLocked(work) && flight.Result is { IsSuccess: true } && !string.IsNullOrWhiteSpace(flight.Result.Text))
        {
            _metrics = _metrics with { CompletedRefinements = _metrics.CompletedRefinements + 1 };
            return new Notice(work.SegmentId, IsFinal: true, flight.Result.Text,
                RefinementStartSegmentId: work.RefinementStartSegmentId);
        }

        CountDroppedRefinementLocked();
        return default;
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
            CountCompletedLocked(work.IsFinal);
            return new Notice(work.SegmentId, work.IsFinal, result.Text, Source: work.IsFinal ? work.Text : null);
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
            _incrementalPrefixes = work.SegmentId == _lastPrefixSegment ? Math.Min(2, _incrementalPrefixes + 1) : 1;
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

    private TimeSpan RemainingFlightTimeLocked(Flight flight)
    {
        TimeSpan remaining = _requestDeadline - _time.GetElapsedTime(flight.StartedAt);
        if (flight.Work.IsRefinement)
        {
            TimeSpan freshness = MaxRefinementAge - _time.GetElapsedTime(flight.Work.EnqueuedAt);
            if (freshness < remaining)
            {
                return freshness;
            }
        }

        return remaining;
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

            TimeSpan remaining = RemainingFlightTimeLocked(flight);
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

    private void PreparePublishLocked(ref Notice notice)
    {
        if (!notice.RetractStreaming && notice.Text is null && !notice.Reason.HasValue)
        {
            return;
        }

        if (notice.RefinementStartSegmentId.HasValue)
        {
            return;
        }

        if (notice.IsFinal)
        {
            _finalPublishedSegment = Math.Max(_finalPublishedSegment, notice.SegmentId);
            if (notice.Source is { Length: > 0 } source && notice.Text is { Length: > 0 } target)
            {
                RememberContextPairLocked(notice.SegmentId, source, target);
            }
        }

        if (_local && !notice.IsFinal && _hasActiveStreamingSegment && notice.SegmentId == _activeStreamingSegment
            && _activeStreamingPreviewLength >= 18 && notice.Text is { Length: > 0 } provisional
            && provisional.Length * 100L < _activeStreamingPreviewLength * 55L)
        {
            // A local provisional always comes from a counted call or cache hit; a held-back one is not delivered.
            _metrics = _metrics with { CompletedPrefixes = _metrics.CompletedPrefixes - 1 };
            notice = default;
            return;
        }

        if (notice.SegmentId < _highestDisplayedSegmentId)
        {
            notice = notice.IsFinal
                ? notice with { HistoryOnly = true, RetractStreaming = false }
                : default;
            return;
        }

        if (notice.Text is { Length: > 0 })
        {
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

            _highestDisplayedSegmentId = notice.SegmentId;
            if (notice.IsFinal)
            {
                _lastDisplayedFinal = notice.SegmentId;
            }

            _hasActiveStreamingSegment = !notice.IsFinal;
            _activeStreamingSegment = notice.SegmentId;
            _activeStreamingPreviewLength = notice.IsFinal ? 0 : notice.Text.Length;
        }
        else if ((notice.RetractStreaming || notice.Text is { Length: 0 }) &&
            _hasActiveStreamingSegment && _activeStreamingSegment == notice.SegmentId)
        {
            _hasActiveStreamingSegment = false;
            _activeStreamingPreviewLength = 0;
        }
    }

    private void Publish(Notice notice)
    {
        if (!notice.RetractStreaming && notice.Text is null && !notice.Reason.HasValue)
        {
            return;
        }

        var previous = s_publishing;
        s_publishing = this;
        try
        {
            if (notice.RetractStreaming)
            {
                Notify(TranslationUpdated, new TranslationUpdatedEvent(notice.SegmentId, string.Empty, IsFinal: false));
            }

            if (notice.Text is { } text)
            {
                Notify(TranslationUpdated, new TranslationUpdatedEvent(notice.SegmentId, text, notice.IsFinal, notice.HistoryOnly,
                    IsRefinement: notice.RefinementStartSegmentId.HasValue, notice.RefinementStartSegmentId));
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

    private readonly record struct Work(int SegmentId, string Text, string SourceLanguage, bool IsFinal, long EnqueuedAt,
        string? Earliest = null, string? Earlier = null, string? Previous = null,
        int? RefinementStartSegmentId = null)
    {
        public bool IsRefinement => RefinementStartSegmentId.HasValue;
    }

    private readonly record struct SentenceBuffer(int FirstSegmentId, int LastSegmentId, string Language, string? Text, int Chunks,
        string? Earliest, string? Earlier, string? Previous);

    private readonly record struct Notice(
        int SegmentId,
        bool IsFinal,
        string? Text = null,
        TranslationUnavailableReason? Reason = null,
        bool RetractStreaming = false,
        bool HistoryOnly = false,
        string? Source = null,
        int? RefinementStartSegmentId = null);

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
