namespace SubFloat.Core.Metrics;

/// <summary>
/// Tracks rolling latency percentiles (p50 and p95) across speech segment lifecycle stages:
/// onset -&gt; first partial -&gt; final -&gt; translation (plus end-to-end onset -&gt; translation).
/// </summary>
/// <remarks>
/// <para>
/// Memory bounds (allocated once in the constructor; zero growth over unbounded runs):
/// four fixed-size ring buffers of <see cref="WindowSize"/> <see cref="long"/> ticks (default 256, max 4,096),
/// one reusable <see cref="long"/> scratch buffer of length <see cref="WindowSize"/> shared across stages during
/// snapshot computation, and one fixed-size segment tracking ring of <see cref="MaxTrackedSegments"/> entries
/// (default 64, max 1,024). At default sizes total resident storage is ~13 KB.
/// </para>
/// <para>
/// Complexity and allocations: recording methods (<see cref="RecordOnset(long, TimeSpan)"/>,
/// <see cref="RecordFirstPartial(long, TimeSpan)"/>, <see cref="RecordFinal(long, TimeSpan)"/>,
/// <see cref="RecordTranslation(long, TimeSpan)"/>) allocate zero bytes and run in O(1) for ring insertion plus
/// a backward scan over at most <see cref="MaxTrackedSegments"/> entries (1-3 steps for active segments).
/// <see cref="GetSnapshot"/> computes exact R-7 linear-interpolated percentiles
/// (<c>pos = p * (n - 1)</c>) by copying each active window into the reusable scratch buffer and sorting in-place
/// via <see cref="MemoryExtensions.Sort{T}(Span{T})"/> in O(W log W) time and O(1) extra space with no LINQ or
/// intermediate allocations; repeated calls with no intervening state change return the cached immutable snapshot
/// with zero allocations.
/// </para>
/// <para>
/// Ordering and clock policy: enforces per-segment monotonic timestamps
/// (<c>onset &lt;= firstPartial &lt;= final &lt;= translation</c>); short segments may omit <c>firstPartial</c>.
/// Unknown, evicted, duplicate, late (e.g. partial after final), backwards, or overflowing events are ignored
/// (returning <see langword="false"/> and incrementing <see cref="LatencySnapshot.IgnoredEventCount"/>).
/// No wall-clock or real-clock reads are performed directly; parameterless overloads read monotonic timestamps
/// exclusively from the injected <see cref="TimeProvider"/>. Thread-safe via an internal <see cref="Lock"/> with
/// no timers or callbacks.
/// </para>
/// </remarks>
public sealed class LatencyTracker
{
    public const int DefaultWindowSize = 256;
    public const int MaxWindowSize = 4_096;
    public const int DefaultMaxTrackedSegments = 64;
    public const int MaxTrackedSegmentsLimit = 1_024;

    private const byte FlagOccupied = 1 << 0;
    private const byte FlagHasFirstPartial = 1 << 1;
    private const byte FlagHasFinal = 1 << 2;
    private const byte FlagHasTranslation = 1 << 3;

    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly long _originTimestamp;

    private readonly SampleRingBuffer _onsetToFirstPartial;
    private readonly SampleRingBuffer _onsetToFinal;
    private readonly SampleRingBuffer _finalToTranslation;
    private readonly SampleRingBuffer _onsetToTranslation;
    private readonly long[] _scratch;

    private readonly SegmentEntry[] _segments;
    private int _segmentCount;
    private int _segmentWriteIndex;
    private long _evictedSegmentCount;
    private long _ignoredEventCount;

    private LatencySnapshot? _cachedSnapshot;

    public LatencyTracker(
        TimeProvider? timeProvider = null,
        int windowSize = DefaultWindowSize,
        int maxTrackedSegments = DefaultMaxTrackedSegments)
    {
        if (windowSize is < 1 or > MaxWindowSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(windowSize),
                windowSize,
                $"WindowSize must be between 1 and {MaxWindowSize}.");
        }

        if (maxTrackedSegments is < 1 or > MaxTrackedSegmentsLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxTrackedSegments),
                maxTrackedSegments,
                $"MaxTrackedSegments must be between 1 and {MaxTrackedSegmentsLimit}.");
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
        _originTimestamp = _timeProvider.GetTimestamp();

        WindowSize = windowSize;
        MaxTrackedSegments = maxTrackedSegments;

        _onsetToFirstPartial = new SampleRingBuffer(windowSize);
        _onsetToFinal = new SampleRingBuffer(windowSize);
        _finalToTranslation = new SampleRingBuffer(windowSize);
        _onsetToTranslation = new SampleRingBuffer(windowSize);
        _scratch = new long[windowSize];
        _segments = new SegmentEntry[maxTrackedSegments];
    }

    /// <summary>Maximum number of samples retained in each stage's fixed rolling ring buffer.</summary>
    public int WindowSize { get; }

    /// <summary>Maximum number of segments tracked simultaneously before oldest entries are evicted.</summary>
    public int MaxTrackedSegments { get; }

    /// <summary>Records speech onset for <paramref name="segmentId"/> using the injected <see cref="TimeProvider"/>.</summary>
    public bool RecordOnset(long segmentId) => RecordOnset(segmentId, GetCurrentTimestamp());

    /// <summary>Records speech onset for <paramref name="segmentId"/> at <paramref name="timestamp"/>.</summary>
    public bool RecordOnset(long segmentId, TimeSpan timestamp)
    {
        lock (_gate)
        {
            if (FindSegmentIndexLocked(segmentId) >= 0)
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            int slot = _segmentWriteIndex;
            if ((_segments[slot].Flags & FlagOccupied) != 0)
            {
                _evictedSegmentCount++;
            }
            else
            {
                _segmentCount++;
            }

            _segments[slot] = new SegmentEntry
            {
                SegmentId = segmentId,
                Onset = timestamp,
                Flags = FlagOccupied,
            };

            slot++;
            _segmentWriteIndex = slot == _segments.Length ? 0 : slot;
            _cachedSnapshot = null;
            return true;
        }
    }

    /// <summary>Records the first partial caption for <paramref name="segmentId"/> using the injected <see cref="TimeProvider"/>.</summary>
    public bool RecordFirstPartial(long segmentId) => RecordFirstPartial(segmentId, GetCurrentTimestamp());

    /// <summary>Records the first partial caption for <paramref name="segmentId"/> at <paramref name="timestamp"/>.</summary>
    public bool RecordFirstPartial(long segmentId, TimeSpan timestamp)
    {
        lock (_gate)
        {
            int index = FindSegmentIndexLocked(segmentId);
            if (index < 0)
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            ref SegmentEntry entry = ref _segments[index];
            if ((entry.Flags & (FlagHasFirstPartial | FlagHasFinal | FlagHasTranslation)) != 0
                || !TryComputeNonNegativeElapsed(entry.Onset, timestamp, out long elapsedTicks))
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            entry.FirstPartial = timestamp;
            entry.Flags |= FlagHasFirstPartial;
            _onsetToFirstPartial.Add(elapsedTicks);
            _cachedSnapshot = null;
            return true;
        }
    }

    /// <summary>Records finalized transcription for <paramref name="segmentId"/> using the injected <see cref="TimeProvider"/>.</summary>
    public bool RecordFinal(long segmentId) => RecordFinal(segmentId, GetCurrentTimestamp());

    /// <summary>Records finalized transcription for <paramref name="segmentId"/> at <paramref name="timestamp"/>.</summary>
    public bool RecordFinal(long segmentId, TimeSpan timestamp)
    {
        lock (_gate)
        {
            int index = FindSegmentIndexLocked(segmentId);
            if (index < 0)
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            ref SegmentEntry entry = ref _segments[index];
            if ((entry.Flags & (FlagHasFinal | FlagHasTranslation)) != 0)
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            if ((entry.Flags & FlagHasFirstPartial) != 0 && timestamp < entry.FirstPartial)
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            if (!TryComputeNonNegativeElapsed(entry.Onset, timestamp, out long onsetToFinalTicks))
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            entry.Final = timestamp;
            entry.Flags |= FlagHasFinal;
            _onsetToFinal.Add(onsetToFinalTicks);
            _cachedSnapshot = null;
            return true;
        }
    }

    /// <summary>Records final translation for <paramref name="segmentId"/> using the injected <see cref="TimeProvider"/>.</summary>
    public bool RecordTranslation(long segmentId) => RecordTranslation(segmentId, GetCurrentTimestamp());

    /// <summary>Records final translation for <paramref name="segmentId"/> at <paramref name="timestamp"/>.</summary>
    public bool RecordTranslation(long segmentId, TimeSpan timestamp)
    {
        lock (_gate)
        {
            int index = FindSegmentIndexLocked(segmentId);
            if (index < 0)
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            ref SegmentEntry entry = ref _segments[index];
            if ((entry.Flags & FlagHasFinal) == 0
                || (entry.Flags & FlagHasTranslation) != 0
                || !TryComputeNonNegativeElapsed(entry.Final, timestamp, out long finalToTranslationTicks)
                || !TryComputeNonNegativeElapsed(entry.Onset, timestamp, out long onsetToTranslationTicks))
            {
                _ignoredEventCount++;
                _cachedSnapshot = null;
                return false;
            }

            entry.Flags |= FlagHasTranslation;
            _finalToTranslation.Add(finalToTranslationTicks);
            _onsetToTranslation.Add(onsetToTranslationTicks);
            _cachedSnapshot = null;
            return true;
        }
    }

    /// <summary>Returns an immutable snapshot of the current rolling p50/p95 latencies across all stages.</summary>
    public LatencySnapshot GetSnapshot()
    {
        lock (_gate)
        {
            if (_cachedSnapshot is not null)
            {
                return _cachedSnapshot;
            }

            Span<long> scratch = _scratch;
            var snapshot = new LatencySnapshot(
                WindowSize,
                _onsetToFirstPartial.BuildSnapshot(scratch),
                _onsetToFinal.BuildSnapshot(scratch),
                _finalToTranslation.BuildSnapshot(scratch),
                _onsetToTranslation.BuildSnapshot(scratch),
                _segmentCount,
                _evictedSegmentCount,
                _ignoredEventCount);

            _cachedSnapshot = snapshot;
            return snapshot;
        }
    }

    /// <summary>Clears all recorded samples, tracked segments, and counters without reallocating buffers.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _onsetToFirstPartial.Clear();
            _onsetToFinal.Clear();
            _finalToTranslation.Clear();
            _onsetToTranslation.Clear();
            Array.Clear(_segments);
            _segmentCount = 0;
            _segmentWriteIndex = 0;
            _evictedSegmentCount = 0;
            _ignoredEventCount = 0;
            _cachedSnapshot = null;
        }
    }

    private TimeSpan GetCurrentTimestamp() => _timeProvider.GetElapsedTime(_originTimestamp);

    private int FindSegmentIndexLocked(long segmentId)
    {
        int count = _segmentCount;
        if (count == 0)
        {
            return -1;
        }

        int capacity = _segments.Length;
        int index = _segmentWriteIndex;
        for (int remaining = count; remaining > 0; remaining--)
        {
            index = index == 0 ? capacity - 1 : index - 1;
            if ((_segments[index].Flags & FlagOccupied) != 0 && _segments[index].SegmentId == segmentId)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool TryComputeNonNegativeElapsed(TimeSpan start, TimeSpan end, out long elapsedTicks)
    {
        long startTicks = start.Ticks;
        long endTicks = end.Ticks;
        if (endTicks < startTicks)
        {
            elapsedTicks = 0;
            return false;
        }

        ulong delta = unchecked((ulong)(endTicks - startTicks));
        if (delta > (ulong)long.MaxValue)
        {
            elapsedTicks = 0;
            return false;
        }

        elapsedTicks = (long)delta;
        return true;
    }

    private struct SegmentEntry
    {
        public long SegmentId;
        public TimeSpan Onset;
        public TimeSpan FirstPartial;
        public TimeSpan Final;
        public byte Flags;
    }

    private sealed class SampleRingBuffer
    {
        private readonly long[] _samples;
        private int _nextIndex;
        private int _count;
        private long _totalCount;
        private long _lastTicks;

        public SampleRingBuffer(int capacity)
        {
            _samples = new long[capacity];
        }

        public void Add(long ticks)
        {
            _samples[_nextIndex] = ticks;
            _nextIndex++;
            if (_nextIndex == _samples.Length)
            {
                _nextIndex = 0;
            }

            if (_count < _samples.Length)
            {
                _count++;
            }

            _totalCount++;
            _lastTicks = ticks;
        }

        public LatencyStageSnapshot BuildSnapshot(Span<long> scratch)
        {
            int count = _count;
            if (count == 0)
            {
                return LatencyStageSnapshot.Empty;
            }

            Span<long> slice = scratch[..count];
            _samples.AsSpan(0, count).CopyTo(slice);
            slice.Sort();

            return new LatencyStageSnapshot(
                SampleCount: count,
                TotalSampleCount: _totalCount,
                P50: ComputePercentile(slice, 0.50),
                P95: ComputePercentile(slice, 0.95),
                Min: TimeSpan.FromTicks(slice[0]),
                Max: TimeSpan.FromTicks(slice[count - 1]),
                Last: TimeSpan.FromTicks(_lastTicks));
        }

        public void Clear()
        {
            _nextIndex = 0;
            _count = 0;
            _totalCount = 0;
            _lastTicks = 0;
        }

        /// <summary>
        /// Computes linear-interpolated percentile (R-7 / NIST standard: <c>pos = p * (n - 1)</c>)
        /// over a non-empty sorted span of non-negative <see cref="TimeSpan"/> ticks.
        /// </summary>
        private static TimeSpan ComputePercentile(ReadOnlySpan<long> sorted, double quantile)
        {
            int lastIndex = sorted.Length - 1;
            if (lastIndex == 0)
            {
                return TimeSpan.FromTicks(sorted[0]);
            }

            double position = quantile * lastIndex;
            int lowerIndex = (int)position;
            int upperIndex = lowerIndex < lastIndex ? lowerIndex + 1 : lastIndex;
            double fraction = position - lowerIndex;

            long lowerTicks = sorted[lowerIndex];
            long upperTicks = sorted[upperIndex];
            if (lowerTicks == upperTicks || fraction <= 0.0)
            {
                return TimeSpan.FromTicks(lowerTicks);
            }

            if (fraction >= 1.0)
            {
                return TimeSpan.FromTicks(upperTicks);
            }

            long delta = upperTicks - lowerTicks;
            double scaled = Math.Round(delta * fraction, MidpointRounding.AwayFromZero);
            long offset = scaled >= delta ? delta : (long)scaled;
            return TimeSpan.FromTicks(lowerTicks + offset);
        }
    }
}
