using System.Buffers;

namespace SubFloat.Core.Metrics;

/// <summary>
/// Tracks rolling latency percentiles (p50 and p95) across speech segment lifecycle stages:
/// onset -&gt; first partial -&gt; final -&gt; translation (plus end-to-end onset -&gt; translation).
/// </summary>
/// <remarks>
/// <para>
/// Memory bounds (allocated once in the constructor; zero growth over unbounded runs):
/// five fixed-size ring buffers of <see cref="WindowSize"/> <see cref="long"/> ticks (default 256, max 4,096),
/// one fixed-size segment tracking ring of <see cref="MaxTrackedSegments"/> entries (default 64, max 1,024)
/// and a <see cref="MaxPendingCommits"/>-entry ring of commits awaiting translation.
/// At default sizes total resident storage is ~14 KB.
/// </para>
/// <para>
/// Complexity and allocations: recording methods (<see cref="RecordOnset(long, TimeSpan)"/>,
/// <see cref="RecordFirstPartial(long, TimeSpan)"/>, <see cref="RecordFinal(long, TimeSpan)"/>,
/// <see cref="RecordTranslation(long, TimeSpan)"/>) allocate zero bytes and run in O(1) for ring insertion plus
/// a backward scan over at most <see cref="MaxTrackedSegments"/> entries (1-3 steps for active segments).
/// <see cref="GetSnapshot"/> copies the active windows under the lock into pooled <see cref="ArrayPool{T}"/>
/// buffers (max 32 KB each, never LOH), then sorts and computes exact R-7 linear-interpolated percentiles
/// (<c>pos = p * (n - 1)</c>) outside the lock via <see cref="MemoryExtensions.Sort{T}(Span{T})"/> in O(W log W)
/// time with no LINQ or per-call scratch allocations; repeated calls with no intervening state change return the
/// cached immutable snapshot with zero allocations.
/// </para>
/// <para>
/// Ordering and clock policy: enforces per-segment monotonic timestamps
/// (<c>onset &lt;= firstPartial &lt;= final &lt;= translation</c>); short segments may omit <c>firstPartial</c>.
/// When <see cref="RecordOnset(long, TimeSpan)"/> is called for an already-tracked segment ID: an exact duplicate
/// (timestamp equal to the stored onset) or any timestamp at or before the entry's latest recorded timestamp
/// (<c>translation</c>, else <c>final</c>, else <c>firstPartial</c>, else <c>onset</c>) is ignored; a timestamp
/// strictly after that latest recorded timestamp replaces the entry with a fresh segment so monotonically later
/// reused IDs (for example after <c>SpeechSegmenter.Reset()</c>) do not pair new events with stale timestamps.
/// This heuristic does not distinguish a strictly-later mid-segment duplicate onset from a reused ID and does not
/// clear prior rolling samples; the pipeline should still call <see cref="Reset"/> whenever the segmenter resets.
/// All other unknown, evicted, duplicate, late (e.g. partial after final), backwards, or overflowing events are
/// ignored (returning <see langword="false"/> and incrementing <see cref="LatencySnapshot.IgnoredEventCount"/>).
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
    public const int MaxPendingCommits = 16;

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
    private readonly SampleRingBuffer _commitToTranslation;
    private readonly PendingCommit[] _commits = new PendingCommit[MaxPendingCommits];
    private int _commitWriteIndex;

    private readonly SegmentEntry[] _segments;
    private int _segmentCount;
    private int _segmentWriteIndex;
    private long _evictedSegmentCount;
    private long _ignoredEventCount;
    private long _version;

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
        _commitToTranslation = new SampleRingBuffer(windowSize);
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
            int existingIndex = FindSegmentIndexLocked(segmentId);
            if (existingIndex >= 0)
            {
                ref SegmentEntry existing = ref _segments[existingIndex];
                if (timestamp != existing.Onset && timestamp > GetLatestTimestamp(in existing))
                {
                    existing = new SegmentEntry
                    {
                        SegmentId = segmentId,
                        Onset = timestamp,
                        Flags = FlagOccupied,
                    };
                    InvalidateCacheLocked();
                    return true;
                }

                _ignoredEventCount++;
                InvalidateCacheLocked();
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
            InvalidateCacheLocked();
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
                InvalidateCacheLocked();
                return false;
            }

            ref SegmentEntry entry = ref _segments[index];
            if ((entry.Flags & (FlagHasFirstPartial | FlagHasFinal | FlagHasTranslation)) != 0
                || !TryComputeNonNegativeElapsed(entry.Onset, timestamp, out long elapsedTicks))
            {
                _ignoredEventCount++;
                InvalidateCacheLocked();
                return false;
            }

            entry.FirstPartial = timestamp;
            entry.Flags |= FlagHasFirstPartial;
            _onsetToFirstPartial.Add(elapsedTicks);
            InvalidateCacheLocked();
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
                InvalidateCacheLocked();
                return false;
            }

            ref SegmentEntry entry = ref _segments[index];
            if ((entry.Flags & (FlagHasFinal | FlagHasTranslation)) != 0)
            {
                _ignoredEventCount++;
                InvalidateCacheLocked();
                return false;
            }

            if ((entry.Flags & FlagHasFirstPartial) != 0 && timestamp < entry.FirstPartial)
            {
                _ignoredEventCount++;
                InvalidateCacheLocked();
                return false;
            }

            if (!TryComputeNonNegativeElapsed(entry.Onset, timestamp, out long onsetToFinalTicks))
            {
                _ignoredEventCount++;
                InvalidateCacheLocked();
                return false;
            }

            entry.Final = timestamp;
            entry.Flags |= FlagHasFinal;
            _onsetToFinal.Add(onsetToFinalTicks);
            InvalidateCacheLocked();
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
                InvalidateCacheLocked();
                return false;
            }

            ref SegmentEntry entry = ref _segments[index];
            if ((entry.Flags & FlagHasFinal) == 0
                || (entry.Flags & FlagHasTranslation) != 0
                || !TryComputeNonNegativeElapsed(entry.Final, timestamp, out long finalToTranslationTicks)
                || !TryComputeNonNegativeElapsed(entry.Onset, timestamp, out long onsetToTranslationTicks))
            {
                _ignoredEventCount++;
                InvalidateCacheLocked();
                return false;
            }

            entry.Translation = timestamp;
            entry.Flags |= FlagHasTranslation;
            _finalToTranslation.Add(finalToTranslationTicks);
            _onsetToTranslation.Add(onsetToTranslationTicks);
            InvalidateCacheLocked();
            return true;
        }
    }

    /// <summary>Records that text of <paramref name="segmentId"/> was handed to translation, using the injected <see cref="TimeProvider"/>.</summary>
    public bool RecordCommit(long segmentId) => RecordCommit(segmentId, GetCurrentTimestamp());

    /// <summary>
    /// Records that text of <paramref name="segmentId"/> was handed to translation at <paramref name="timestamp"/>.
    /// A segment already awaiting translation keeps its older commit; past <see cref="MaxPendingCommits"/> segments
    /// the oldest pending commit is overwritten.
    /// </summary>
    public bool RecordCommit(long segmentId, TimeSpan timestamp)
    {
        lock (_gate)
        {
            if (FindCommitIndexLocked(segmentId) >= 0)
            {
                return false;
            }

            _commits[_commitWriteIndex] = new PendingCommit(segmentId, timestamp, Occupied: true);
            _commitWriteIndex = _commitWriteIndex + 1 == _commits.Length ? 0 : _commitWriteIndex + 1;
            return true;
        }
    }

    /// <summary>Records a displayed translation of <paramref name="segmentId"/>, using the injected <see cref="TimeProvider"/>.</summary>
    public bool RecordCommitTranslation(long segmentId) => RecordCommitTranslation(segmentId, GetCurrentTimestamp());

    /// <summary>
    /// Records a displayed translation of <paramref name="segmentId"/> at <paramref name="timestamp"/>, closing its
    /// pending commit and every pending commit of an older segment (those are superseded on screen).
    /// </summary>
    public bool RecordCommitTranslation(long segmentId, TimeSpan timestamp)
    {
        lock (_gate)
        {
            bool recorded = false;
            for (int i = 0; i < _commits.Length; i++)
            {
                ref PendingCommit commit = ref _commits[i];
                if (!commit.Occupied || commit.SegmentId > segmentId)
                {
                    continue;
                }

                if (commit.SegmentId == segmentId && TryComputeNonNegativeElapsed(commit.At, timestamp, out long ticks))
                {
                    _commitToTranslation.Add(ticks);
                    recorded = true;
                }

                commit = default;
            }

            if (recorded)
            {
                InvalidateCacheLocked();
            }

            return recorded;
        }
    }

    private int FindCommitIndexLocked(long segmentId)
    {
        for (int i = 0; i < _commits.Length; i++)
        {
            if (_commits[i].Occupied && _commits[i].SegmentId == segmentId)
            {
                return i;
            }
        }

        return -1;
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

            if (_onsetToFirstPartial.Count == 0
                && _onsetToFinal.Count == 0
                && _finalToTranslation.Count == 0
                && _onsetToTranslation.Count == 0
                && _commitToTranslation.Count == 0)
            {
                var empty = new LatencySnapshot(
                    WindowSize,
                    LatencyStageSnapshot.Empty,
                    LatencyStageSnapshot.Empty,
                    LatencyStageSnapshot.Empty,
                    LatencyStageSnapshot.Empty,
                    _segmentCount,
                    _evictedSegmentCount,
                    _ignoredEventCount);
                _cachedSnapshot = empty;
                return empty;
            }
        }

        long[]? firstPartialBuf = null;
        long[]? finalBuf = null;
        long[]? finalToTranslationBuf = null;
        long[]? onsetToTranslationBuf = null;
        long[]? commitToTranslationBuf = null;
        try
        {
            firstPartialBuf = ArrayPool<long>.Shared.Rent(WindowSize);
            finalBuf = ArrayPool<long>.Shared.Rent(WindowSize);
            finalToTranslationBuf = ArrayPool<long>.Shared.Rent(WindowSize);
            onsetToTranslationBuf = ArrayPool<long>.Shared.Rent(WindowSize);
            commitToTranslationBuf = ArrayPool<long>.Shared.Rent(WindowSize);

            StageCopy firstPartialCopy;
            StageCopy finalCopy;
            StageCopy finalToTranslationCopy;
            StageCopy onsetToTranslationCopy;
            StageCopy commitToTranslationCopy;
            int segmentCount;
            long evictedCount;
            long ignoredCount;
            long version;

            lock (_gate)
            {
                if (_cachedSnapshot is not null)
                {
                    return _cachedSnapshot;
                }

                firstPartialCopy = _onsetToFirstPartial.CopyTo(firstPartialBuf);
                finalCopy = _onsetToFinal.CopyTo(finalBuf);
                finalToTranslationCopy = _finalToTranslation.CopyTo(finalToTranslationBuf);
                onsetToTranslationCopy = _onsetToTranslation.CopyTo(onsetToTranslationBuf);
                commitToTranslationCopy = _commitToTranslation.CopyTo(commitToTranslationBuf);
                segmentCount = _segmentCount;
                evictedCount = _evictedSegmentCount;
                ignoredCount = _ignoredEventCount;
                version = _version;
            }

            var snapshot = new LatencySnapshot(
                WindowSize,
                SampleRingBuffer.BuildStageSnapshot(firstPartialBuf, firstPartialCopy),
                SampleRingBuffer.BuildStageSnapshot(finalBuf, finalCopy),
                SampleRingBuffer.BuildStageSnapshot(finalToTranslationBuf, finalToTranslationCopy),
                SampleRingBuffer.BuildStageSnapshot(onsetToTranslationBuf, onsetToTranslationCopy),
                segmentCount,
                evictedCount,
                ignoredCount,
                SampleRingBuffer.BuildStageSnapshot(commitToTranslationBuf, commitToTranslationCopy));

            lock (_gate)
            {
                if (_version == version && _cachedSnapshot is null)
                {
                    _cachedSnapshot = snapshot;
                }
            }

            return snapshot;
        }
        finally
        {
            if (firstPartialBuf is not null)
            {
                ArrayPool<long>.Shared.Return(firstPartialBuf);
            }

            if (finalBuf is not null)
            {
                ArrayPool<long>.Shared.Return(finalBuf);
            }

            if (finalToTranslationBuf is not null)
            {
                ArrayPool<long>.Shared.Return(finalToTranslationBuf);
            }

            if (onsetToTranslationBuf is not null)
            {
                ArrayPool<long>.Shared.Return(onsetToTranslationBuf);
            }

            if (commitToTranslationBuf is not null)
            {
                ArrayPool<long>.Shared.Return(commitToTranslationBuf);
            }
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
            _commitToTranslation.Clear();
            Array.Clear(_commits);
            _commitWriteIndex = 0;
            Array.Clear(_segments);
            _segmentCount = 0;
            _segmentWriteIndex = 0;
            _evictedSegmentCount = 0;
            _ignoredEventCount = 0;
            InvalidateCacheLocked();
        }
    }

    private void InvalidateCacheLocked()
    {
        _version++;
        _cachedSnapshot = null;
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

    private static TimeSpan GetLatestTimestamp(in SegmentEntry entry)
    {
        if ((entry.Flags & FlagHasTranslation) != 0)
        {
            return entry.Translation;
        }

        if ((entry.Flags & FlagHasFinal) != 0)
        {
            return entry.Final;
        }

        if ((entry.Flags & FlagHasFirstPartial) != 0)
        {
            return entry.FirstPartial;
        }

        return entry.Onset;
    }

    private struct SegmentEntry
    {
        public long SegmentId;
        public TimeSpan Onset;
        public TimeSpan FirstPartial;
        public TimeSpan Final;
        public TimeSpan Translation;
        public byte Flags;
    }

    private readonly record struct PendingCommit(long SegmentId, TimeSpan At, bool Occupied);

    private readonly record struct StageCopy(int Count, long TotalCount, long LastTicks);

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

        public int Count => _count;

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

        public StageCopy CopyTo(Span<long> destination)
        {
            int count = _count;
            if (count > 0)
            {
                _samples.AsSpan(0, count).CopyTo(destination);
            }

            return new StageCopy(count, _totalCount, _lastTicks);
        }

        public static LatencyStageSnapshot BuildStageSnapshot(Span<long> buffer, StageCopy copy)
        {
            int count = copy.Count;
            if (count == 0)
            {
                return LatencyStageSnapshot.Empty;
            }

            Span<long> slice = buffer[..count];
            slice.Sort();

            return new LatencyStageSnapshot(
                SampleCount: count,
                TotalSampleCount: copy.TotalCount,
                P50: ComputePercentile(slice, 0.50),
                P95: ComputePercentile(slice, 0.95),
                Min: TimeSpan.FromTicks(slice[0]),
                Max: TimeSpan.FromTicks(slice[count - 1]),
                Last: TimeSpan.FromTicks(copy.LastTicks));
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
