using System.Text;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Translation.Scheduling;

/// <summary>
/// Schedules translations for one caption stream. Thread-safe input accepts up to 128 pending
/// items, including at most one partial. Overflow discards the pending partial first, then
/// the oldest queued final. There are at most two in-flight requests and one one-shot timer.
/// Each request uses up to two preceding source finals, the LRU holds up to 512 entries
/// (2,048 UTF-16 code units per source key and 4,096 per result), and throughput uses eight samples.
/// Source text retained by pending requests and context is the caller's original string.
/// The caller owns the translator. Target language and glossary apply for the scheduler's lifetime.
/// </summary>
/// <remarks>
/// <see cref="ITranslator"/> implementations own output sanitisation (<see cref="OutputSanitizer"/>) and report
/// rejected outputs via <see cref="TranslationStatus.ValidationFailed"/>, which this scheduler surfaces as
/// <see cref="TranslationUnavailableReason.InvalidOutput"/> (along with empty or whitespace-only
/// <see cref="TranslationStatus.Success"/> results). Callers should pass the detected source language rather than
/// <c>"auto"</c> whenever known so <c>ja</c>/<c>zh</c> character-unit partial thresholds and same-language skipping
/// apply accurately.
/// </remarks>
public sealed class TranslationScheduler : IAsyncDisposable
{
    private const int QueueCapacity = 128;
    private const int MinimumNewWords = 3;
    private const int ThroughputWindow = 8;
    private const double PartialTokensPerSecond = 20;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(700);

    [ThreadStatic]
    private static TranslationScheduler? s_publishing;

    private readonly Lock _gate = new();
    private readonly ITranslator _translator;
    private readonly TranslatorCapabilities _capabilities;
    private readonly string _target;
    private readonly Glossary? _glossary;
    private readonly TimeProvider _time;
    private readonly Flight[] _flights;

    private Work[]? _finals;
    private int _oldestFinal;
    private int _finalCount;
    private string? _previousFinal;
    private string? _earlierFinal;

    private Work? _partial;
    private long _liveSegment = (long)int.MinValue - 1;
    private long _latestFinalSegment = (long)int.MinValue - 1;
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

    private ITimer? _timer;
    private bool _timerArmed;
    private bool _dispatching;
    private TaskCompletionSource? _stop;

    public TranslationScheduler(ITranslator translator, string targetLanguage, Glossary? glossary = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);

        string target = targetLanguage.Trim();
        if (string.Equals(target, "auto", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Target language cannot be 'auto'.", nameof(targetLanguage));
        }

        _translator = translator;
        _capabilities = translator.Capabilities;
        _target = target;
        _glossary = glossary;
        _time = timeProvider ?? TimeProvider.System;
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

            if (segmentId > _liveSegment)
            {
                _liveSegment = segmentId;
                _startedWords = 0;
                _partial = null;
                bool cancelled = false;
                foreach (Flight flight in _flights)
                {
                    if (flight.Cancellation is not null && !flight.Work.IsFinal &&
                        flight.Work.SegmentId < _liveSegment)
                    {
                        CancelLocked(flight);
                        cancelled = true;
                    }
                }

                if (_finalCount == 0)
                {
                    SetTimerLocked(Timeout.InfiniteTimeSpan);
                }
                else if (cancelled)
                {
                    WakeLocked();
                }
            }

            if (_finalCount == QueueCapacity ||
                (_partial is { } pending && pending.Text == committedText && pending.SourceLanguage == sourceLanguage))
            {
                return;
            }

            int words = CountWords(committedText, sourceLanguage);
            if (words - _startedWords < MinimumNewWords || (_partial.HasValue && words < _pendingWords))
            {
                return;
            }

            _partial = new Work(segmentId, committedText, sourceLanguage, IsFinal: false);
            _pendingWords = words;
            _partialChangedAt = _time.GetTimestamp();
            if (_finalCount == 0 && !HasInFlightFinalLocked() && CanTranslatePartialLocked())
            {
                SetTimerLocked(Debounce);
            }
        }
    }

    /// <summary>
    /// Submits a final, including finals whose live caption has moved on. Timing belongs to the
    /// source caption and stays with its owner. Identical language pairs require no translation.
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
            if (_partial is { } pending &&
                (pending.SegmentId <= _latestFinalSegment || _finalCount == QueueCapacity - 1))
            {
                _partial = null;
            }

            foreach (Flight flight in _flights)
            {
                if (flight.Cancellation is not null && !flight.Work.IsFinal &&
                    flight.Work.SegmentId <= _latestFinalSegment)
                {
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
                _earlierFinal, _previousFinal);
            _earlierFinal = _previousFinal;
            _previousFinal = text;
            WakeLocked();
        }
    }

    /// <summary>
    /// Stops accepting input, clears queued work and cancels and drains active requests and notifications.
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
                _earlierFinal = _previousFinal = null;
                _cache = null;
                _samples = null;

                foreach (Flight flight in _flights)
                {
                    if (flight.Cancellation is not null)
                    {
                        CancelLocked(flight);
                    }
                }

                WakeLocked();
            }

            return ReferenceEquals(s_publishing, this) ? Task.CompletedTask : _stop.Task;
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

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
            Notice notice;
            lock (_gate)
            {
                if (!TryTakeResultLocked(out notice) &&
                    (_stop is not null || !TryDispatchLocked(out launch, out notice)))
                {
                    _dispatching = false;
                    if (_stop is not null && Array.TrueForAll(_flights, static flight => flight.Cancellation is null))
                    {
                        _stop.TrySetResult();
                    }

                    return;
                }
            }

            if (launch is not null)
            {
                _ = TranslateAsync(launch);
            }
            else
            {
                Publish(notice);
            }
        }
    }

    private bool TryDispatchLocked(out Flight? launch, out Notice notice)
    {
        launch = null;
        notice = default;
        Flight? free = null;
        Flight? translatingPartial = null;
        bool translatingFinal = false;
        foreach (Flight flight in _flights)
        {
            if (flight.Cancellation is null)
            {
                free = flight;
            }
            else if (flight.Work.IsFinal)
            {
                translatingFinal = true;
            }
            else
            {
                translatingPartial = flight;
            }
        }

        if (_finalCount > 0)
        {
            if (free is null)
            {
                SetTimerLocked(Timeout.InfiniteTimeSpan);
                return false;
            }

            for (int offset = _finalCount - 1; offset >= 0; offset--)
            {
                Work candidate = _finals![FinalIndex(offset)];
                if (TryPrepareWorkLocked(candidate, free, out launch, out notice, out bool blockedByDuplicate,
                    out bool waitingForBackoff))
                {
                    SetTimerLocked(Timeout.InfiniteTimeSpan);
                    RemoveFinalLocked(offset);
                    return true;
                }

                if (waitingForBackoff)
                {
                    return false;
                }

                if (!blockedByDuplicate)
                {
                    break;
                }
            }

            SetTimerLocked(Timeout.InfiniteTimeSpan);
            return false;
        }

        if (!translatingFinal && _partial is { } pending && CanTranslatePartialLocked())
        {
            Work work = pending with { Earlier = _earlierFinal, Previous = _previousFinal };
            if (WaitForDeadlineLocked(_partialChangedAt, Debounce))
            {
                return false;
            }

            if (translatingPartial is not null)
            {
                CancelLocked(translatingPartial);
                free = null;
            }

            if (free is null)
            {
                SetTimerLocked(Timeout.InfiniteTimeSpan);
                return false;
            }

            if (TryPrepareWorkLocked(work, free, out launch, out notice, out _, out bool waitingForBackoff))
            {
                SetTimerLocked(Timeout.InfiniteTimeSpan);
                _partial = null;
                _startedWords = _pendingWords;
                return true;
            }

            if (!waitingForBackoff)
            {
                SetTimerLocked(Timeout.InfiniteTimeSpan);
            }

            return false;
        }

        SetTimerLocked(Timeout.InfiniteTimeSpan);
        return false;
    }

    private bool TryPrepareWorkLocked(Work work, Flight free, out Flight? launch, out Notice notice,
        out bool blockedByDuplicate, out bool waitingForBackoff)
    {
        launch = null;
        notice = default;
        blockedByDuplicate = false;
        waitingForBackoff = false;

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

        if (_failures != 0 && WaitForDeadlineLocked(_failedAt, TimeSpan.FromMilliseconds(250 << (_failures - 1))))
        {
            waitingForBackoff = true;
            return false;
        }

        free.Work = work;
        free.Key = key;
        free.Cancellation = new CancellationTokenSource();
        free.FailureVersion = _failureVersion;
        launch = free;
        return true;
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

    private async Task TranslateAsync(Flight flight)
    {
        long started = _time.GetTimestamp();
        Work work = flight.Work;
        TranslationResult? result = null;
        try
        {
            CancellationToken token = flight.Cancellation!.Token;
            token.ThrowIfCancellationRequested();
            string[] context = (work.Earlier, work.Previous) switch
            {
                ({ } earlier, { } previous) => [earlier, previous],
                (_, { } previous) => [previous],
                _ => [],
            };
            var request = new TranslationRequest(work.Text, work.SourceLanguage, _target, context, _glossary,
                isPartial: !work.IsFinal);
            result = await _translator.TranslateAsync(request, token).ConfigureAwait(false);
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
            flight.CancelTask ??= flight.Cancellation!.CancelAsync();
        }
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

        switch (result?.Status)
        {
            case TranslationStatus.SkippedSameLanguage:
                return default;
            case TranslationStatus.ValidationFailed:
            case TranslationStatus.Success:
                return new Notice(work.SegmentId, work.IsFinal, Reason: TranslationUnavailableReason.InvalidOutput);
            default:
                _failureVersion++;
                _failures = Math.Min(_failures + 1, 4);
                _failedAt = _time.GetTimestamp();
                return new Notice(work.SegmentId, work.IsFinal, Reason: TranslationUnavailableReason.ProviderError);
        }
    }

    private bool CanTranslatePartialLocked() =>
        _failures == 0 && (_capabilities.Kind == TranslatorKind.Remote || _capabilities.CanAffordPartials ||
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

    private bool WaitForDeadlineLocked(long since, TimeSpan interval)
    {
        TimeSpan remaining = interval - _time.GetElapsedTime(since);
        if (remaining <= TimeSpan.Zero)
        {
            return false;
        }

        SetTimerLocked(remaining);
        // The clock can cross the deadline between computing the delay and arming the timer.
        return _time.GetElapsedTime(since) < interval;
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

    private void Publish(Notice notice)
    {
        if (notice.Text is null && !notice.Reason.HasValue)
        {
            return;
        }

        var previous = s_publishing;
        s_publishing = this;
        try
        {
            if (notice.Text is { } text)
            {
                Notify(TranslationUpdated, new TranslationUpdatedEvent(notice.SegmentId, text, notice.IsFinal));
            }
            else if (notice.Reason is { } reason)
            {
                Notify(TranslationUnavailable, new TranslationUnavailableEvent(notice.SegmentId, reason));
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
        string? Earlier = null, string? Previous = null);

    private readonly record struct Notice(int SegmentId, bool IsFinal, string? Text = null, TranslationUnavailableReason? Reason = null);
    private readonly record struct Sample(int Tokens, double Seconds);

    private sealed class Flight
    {
        public Work Work;
        public TranslationCacheKey Key;
        public CancellationTokenSource? Cancellation;
        public Task? CancelTask;
        public long FailureVersion;
        public bool Suppressed;
        public bool ProviderDone;
        public bool Ready;
        public TranslationResult? Result;
        public TimeSpan Elapsed;

        public void Clear()
        {
            Cancellation!.Dispose();
            Cancellation = null;
            CancelTask = null;
            Work = default;
            Key = default;
            Suppressed = ProviderDone = Ready = false;
            Result = null;
        }
    }
}
