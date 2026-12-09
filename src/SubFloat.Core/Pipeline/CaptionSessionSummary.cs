using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SubFloat.Core.Metrics;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Bounded end-of-session summary snapshot captured by <see cref="CaptionPipeline"/> for <c>Session summary:</c>
/// logging in <c>subfloat.log</c>. Contains counts and millisecond/RTF distributions only — never transcript text.
/// </summary>
public sealed record CaptionSessionSummary(
    long Finals,
    long ForcedFinals,
    LatencyStageSnapshot FinalToTranslation,
    LatencyStageSnapshot PartialInterval,
    LatencyStageSnapshot FirstPartialAfterFinal,
    long CommittedRewrites,
    int MaxChunksBehind,
    long UntranslatedFinals = 0)
{
    public static CaptionSessionSummary Empty { get; } = new(
        Finals: 0,
        ForcedFinals: 0,
        FinalToTranslation: LatencyStageSnapshot.Empty,
        PartialInterval: LatencyStageSnapshot.Empty,
        FirstPartialAfterFinal: LatencyStageSnapshot.Empty,
        CommittedRewrites: 0,
        MaxChunksBehind: 0,
        UntranslatedFinals: 0);
}

/// <summary>
/// Fixed-size, zero-timer tracker for end-of-session caption telemetry (finals, forced finals, all-final translation
/// lag, active partial cadence, first partial after final, committed-word rewrites, and max untranslated chunks
/// behind).
/// </summary>
/// <remarks>
/// Bounds (allocated once per <see cref="CaptionPipeline"/>; zero per-frame heap allocations, zero growth on multi-hour
/// runs): three fixed <c>long[256]</c> sample rings (~6 KiB), one 32-slot pending-final timestamp ring, one 32-slot
/// pending-commit segment array, and a single string reference for the active segment's last committed text.
/// Thread-safe via an internal <see cref="Lock"/>.
/// </remarks>
internal sealed class SessionSummaryTracker
{
    public const int WindowSize = 256;
    private const int PendingFinalSlots = 32;
    private const int PendingSegmentSlots = 32;

    private readonly Lock gate = new();
    private readonly SampleRing finalToTranslation = new(WindowSize);
    private readonly SampleRing partialInterval = new(WindowSize);
    private readonly SampleRing firstPartialAfterFinal = new(WindowSize);
    private readonly PendingFinal[] pendingFinals = new PendingFinal[PendingFinalSlots];
    private readonly int[] untranslatedSegments = new int[PendingSegmentSlots];

    private int pendingFinalNext;
    private int untranslatedCount;
    private int highestTranslatedSegment;
    private int maxChunksBehind;

    private long finals;
    private long forcedFinals;
    private long committedRewrites;
    private long expectedTranslationFinals;
    private long translatedFinals;

    private bool hasLastPartial;
    private long lastPartialTicks;
    private bool awaitingFirstPartialAfterFinal;
    private long lastFinalTicks;

    private int lastCommittedSegmentId;
    private string lastCommittedText = string.Empty;

    /// <summary>Resets per-run transient markers (pause/swap/fresh run) while keeping cumulative session counters.</summary>
    public void ResetRunState()
    {
        lock (gate)
        {
            hasLastPartial = false;
            awaitingFirstPartialAfterFinal = false;
            lastCommittedSegmentId = 0;
            lastCommittedText = string.Empty;
            Array.Clear(pendingFinals);
            pendingFinalNext = 0;
            untranslatedCount = 0;
            highestTranslatedSegment = 0;
        }
    }

    public void RecordPartial(int segmentId, string committed, long timestampTicks, bool dispatchedCommit)
    {
        lock (gate)
        {
            if (hasLastPartial && timestampTicks >= lastPartialTicks)
            {
                partialInterval.Add(timestampTicks - lastPartialTicks);
            }

            hasLastPartial = true;
            lastPartialTicks = timestampTicks;

            if (awaitingFirstPartialAfterFinal)
            {
                if (timestampTicks >= lastFinalTicks)
                {
                    firstPartialAfterFinal.Add(timestampTicks - lastFinalTicks);
                }

                awaitingFirstPartialAfterFinal = false;
            }

            if (committed.Length > 0)
            {
                if (lastCommittedSegmentId == segmentId && lastCommittedText.Length > 0
                    && !IsCommittedCorePrefixPreserved(lastCommittedText.AsSpan(), committed.AsSpan()))
                {
                    committedRewrites++;
                }

                lastCommittedSegmentId = segmentId;
                lastCommittedText = committed;
            }

            if (dispatchedCommit)
            {
                TrackCommittedSegmentLocked(segmentId);
            }
        }
    }

    public void RecordFinal(int segmentId, string text, long timestampTicks, bool forced, bool expectsTranslation)
    {
        lock (gate)
        {
            finals++;
            if (forced)
            {
                forcedFinals++;
            }

            if (lastCommittedSegmentId == segmentId && lastCommittedText.Length > 0
                && !IsCommittedCorePrefixPreserved(lastCommittedText.AsSpan(), text.AsSpan()))
            {
                committedRewrites++;
            }

            lastCommittedSegmentId = 0;
            lastCommittedText = string.Empty;

            awaitingFirstPartialAfterFinal = true;
            lastFinalTicks = timestampTicks;

            if (expectsTranslation)
            {
                expectedTranslationFinals++;
                pendingFinals[pendingFinalNext] = new PendingFinal(segmentId, timestampTicks, Occupied: true);
                pendingFinalNext = (pendingFinalNext + 1) % PendingFinalSlots;
                TrackCommittedSegmentLocked(segmentId);
            }
        }
    }

    /// <summary>
    /// Records a translation delivery. Returns the measured <c>finalToTranslationMs</c> when this notice completes a
    /// tracked final (non-refinement), or <see langword="null"/> otherwise.
    /// </summary>
    public double? RecordTranslation(
        int segmentId,
        long timestampTicks,
        bool isFinal,
        bool isRefinement,
        bool historyOnly,
        bool hasText)
    {
        lock (gate)
        {
            // Per-segment freshness frontier (matching P0-D): any non-refinement translation for segment N clears N
            // and earlier committed segments from the pending-segment backlog.
            if (!historyOnly && !isRefinement && hasText)
            {
                if (segmentId > highestTranslatedSegment)
                {
                    highestTranslatedSegment = segmentId;
                }

                ClearUntranslatedUpToLocked(segmentId);
            }

            if (!isFinal || isRefinement || !hasText)
            {
                return null;
            }

            double? elapsedMs = null;
            for (int i = 0; i < pendingFinals.Length; i++)
            {
                ref PendingFinal slot = ref pendingFinals[i];
                if (!slot.Occupied || slot.SegmentId != segmentId)
                {
                    continue;
                }

                translatedFinals++;
                if (timestampTicks >= slot.AtTicks)
                {
                    long deltaTicks = timestampTicks - slot.AtTicks;
                    finalToTranslation.Add(deltaTicks);
                    elapsedMs = deltaTicks * 1_000.0 / TimeSpan.TicksPerSecond;
                }

                slot = default;
                break;
            }

            return elapsedMs;
        }
    }

    public CaptionSessionSummary GetSnapshot()
    {
        long[]? finalBuf = null;
        long[]? partialBuf = null;
        long[]? afterFinalBuf = null;
        try
        {
            finalBuf = ArrayPool<long>.Shared.Rent(WindowSize);
            partialBuf = ArrayPool<long>.Shared.Rent(WindowSize);
            afterFinalBuf = ArrayPool<long>.Shared.Rent(WindowSize);

            SampleCopy finalCopy;
            SampleCopy partialCopy;
            SampleCopy afterFinalCopy;
            long totalFinals;
            long totalForced;
            long totalRewrites;
            int maxBehind;
            long untranslatedFinals;

            lock (gate)
            {
                finalCopy = finalToTranslation.CopyTo(finalBuf);
                partialCopy = partialInterval.CopyTo(partialBuf);
                afterFinalCopy = firstPartialAfterFinal.CopyTo(afterFinalBuf);
                totalFinals = finals;
                totalForced = forcedFinals;
                totalRewrites = committedRewrites;
                maxBehind = maxChunksBehind;
                untranslatedFinals = Math.Max(0, expectedTranslationFinals - translatedFinals);
            }

            return new CaptionSessionSummary(
                Finals: totalFinals,
                ForcedFinals: totalForced,
                FinalToTranslation: SampleRing.BuildSnapshot(finalBuf, finalCopy),
                PartialInterval: SampleRing.BuildSnapshot(partialBuf, partialCopy),
                FirstPartialAfterFinal: SampleRing.BuildSnapshot(afterFinalBuf, afterFinalCopy),
                CommittedRewrites: totalRewrites,
                MaxChunksBehind: maxBehind,
                UntranslatedFinals: untranslatedFinals);
        }
        finally
        {
            if (finalBuf is not null)
            {
                ArrayPool<long>.Shared.Return(finalBuf);
            }

            if (partialBuf is not null)
            {
                ArrayPool<long>.Shared.Return(partialBuf);
            }

            if (afterFinalBuf is not null)
            {
                ArrayPool<long>.Shared.Return(afterFinalBuf);
            }
        }
    }

    private void TrackCommittedSegmentLocked(int segmentId)
    {
        if (segmentId <= highestTranslatedSegment)
        {
            return;
        }

        for (int i = 0; i < untranslatedCount; i++)
        {
            if (untranslatedSegments[i] == segmentId)
            {
                return;
            }
        }

        if (untranslatedCount == untranslatedSegments.Length)
        {
            Array.Copy(untranslatedSegments, 1, untranslatedSegments, 0, untranslatedSegments.Length - 1);
            untranslatedCount--;
        }

        untranslatedSegments[untranslatedCount++] = segmentId;
        if (untranslatedCount > maxChunksBehind)
        {
            maxChunksBehind = untranslatedCount;
        }
    }

    private void ClearUntranslatedUpToLocked(int segmentId)
    {
        int write = 0;
        for (int read = 0; read < untranslatedCount; read++)
        {
            if (untranslatedSegments[read] > segmentId)
            {
                untranslatedSegments[write++] = untranslatedSegments[read];
            }
        }

        untranslatedCount = write;
    }

    /// <summary>
    /// Zero-allocation check that every alphanumeric character of <paramref name="previous"/> appears in order as a
    /// prefix of <paramref name="current"/> (case-insensitive), allowing punctuation/case formatting updates and glued
    /// suffix continuation on the last committed word while detecting any word deletion or replacement.
    /// </summary>
    internal static bool IsCommittedCorePrefixPreserved(ReadOnlySpan<char> previous, ReadOnlySpan<char> current)
    {
        int p = 0;
        int c = 0;
        while (true)
        {
            while (p < previous.Length && !char.IsLetterOrDigit(previous[p]))
            {
                p++;
            }

            if (p >= previous.Length)
            {
                return true;
            }

            while (c < current.Length && !char.IsLetterOrDigit(current[c]))
            {
                c++;
            }

            if (c >= current.Length)
            {
                return false;
            }

            if (char.ToUpperInvariant(previous[p]) != char.ToUpperInvariant(current[c]))
            {
                return false;
            }

            p++;
            c++;
        }
    }

    private readonly record struct PendingFinal(int SegmentId, long AtTicks, bool Occupied);

    private readonly record struct SampleCopy(int Count, long TotalCount, long LastTicks);

    private sealed class SampleRing(int capacity)
    {
        private readonly long[] samples = new long[capacity];
        private int next;
        private int count;
        private long total;
        private long last;

        public void Add(long ticks)
        {
            samples[next] = ticks;
            next = next + 1 == samples.Length ? 0 : next + 1;
            if (count < samples.Length)
            {
                count++;
            }

            total++;
            last = ticks;
        }

        public SampleCopy CopyTo(Span<long> destination)
        {
            if (count > 0)
            {
                samples.AsSpan(0, count).CopyTo(destination);
            }

            return new SampleCopy(count, total, last);
        }

        public static LatencyStageSnapshot BuildSnapshot(Span<long> buffer, SampleCopy copy)
        {
            if (copy.Count == 0)
            {
                return LatencyStageSnapshot.Empty;
            }

            Span<long> slice = buffer[..copy.Count];
            slice.Sort();
            return new LatencyStageSnapshot(
                SampleCount: copy.Count,
                TotalSampleCount: copy.TotalCount,
                P50: ComputePercentile(slice, 0.50),
                P95: ComputePercentile(slice, 0.95),
                Min: TimeSpan.FromTicks(slice[0]),
                Max: TimeSpan.FromTicks(slice[copy.Count - 1]),
                Last: TimeSpan.FromTicks(copy.LastTicks));
        }

        private static TimeSpan ComputePercentile(ReadOnlySpan<long> sorted, double quantile)
        {
            int lastIndex = sorted.Length - 1;
            if (lastIndex == 0)
            {
                return TimeSpan.FromTicks(sorted[0]);
            }

            double position = quantile * lastIndex;
            int lower = (int)position;
            int upper = lower < lastIndex ? lower + 1 : lastIndex;
            double fraction = position - lower;
            long lo = sorted[lower];
            long hi = sorted[upper];
            if (lo == hi || fraction <= 0.0)
            {
                return TimeSpan.FromTicks(lo);
            }

            if (fraction >= 1.0)
            {
                return TimeSpan.FromTicks(hi);
            }

            long delta = hi - lo;
            long offset = Math.Min(delta, (long)Math.Round(delta * fraction, MidpointRounding.AwayFromZero));
            return TimeSpan.FromTicks(lo + offset);
        }
    }
}

/// <summary>
/// One JSONL line emitted by the opt-in <c>--dump-transcript</c> diagnostic hook. <see cref="TranslationIsPrefix"/>
/// marks Vietnamese that came only from a live prefix of the segment (its final translation never arrived); such a
/// line counts as untranslated, exactly like <see cref="CaptionSessionSummary.UntranslatedFinals"/>.
/// </summary>
public sealed record TranscriptDumpRecord(
    [property: JsonPropertyName("segmentId")] int SegmentId,
    [property: JsonPropertyName("audioStartMs")] long AudioStartMs,
    [property: JsonPropertyName("audioEndMs")] long AudioEndMs,
    [property: JsonPropertyName("sourceText")] string SourceText,
    [property: JsonPropertyName("translationText")] string? TranslationText,
    [property: JsonPropertyName("forced")] bool Forced,
    [property: JsonPropertyName("refined")] bool Refined,
    [property: JsonPropertyName("commitToTranslationMs")] double? CommitToTranslationMs,
    [property: JsonPropertyName("finalToTranslationMs")] double? FinalToTranslationMs,
    [property: JsonPropertyName("refinementStartSegmentId")] int? RefinementStartSegmentId = null,
    [property: JsonPropertyName("translationIsPrefix")] bool TranslationIsPrefix = false)
{
    /// <summary>True when the segment has its own final (or refined) translation, not just a prefix-only fill.</summary>
    [JsonIgnore]
    public bool HasFinalTranslation => !TranslationIsPrefix && !string.IsNullOrWhiteSpace(TranslationText);
}

/// <summary>
/// Strictly opt-in diagnostic JSONL transcript dumper (<c>--dump-transcript &lt;file&gt;</c>).
/// Never instantiated unless explicitly configured (zero overhead when off). Bounded to
/// <see cref="MaxDuration"/> (10 minutes) and <see cref="MaxEntries"/> (1,024 finals). Records live updates in memory
/// with zero disk I/O on the audio/notification hot path, then flushes atomically on session end/disposal and swallows
/// I/O failures into a one-time warning callback so diagnostics never stall or crash captions.
/// </summary>
public sealed class TranscriptDumpWriter : IDisposable
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(10);
    public const int MaxEntries = 1_024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    private readonly string outputPath;
    private readonly Action<string>? onWarning;
    private readonly Lock gate = new();
    private readonly List<MutableEntry> entries = [];
    private readonly Dictionary<int, int> indexBySegment = [];
    private readonly Dictionary<int, long> firstCommitTicksBySegment = [];

    private bool capLogged;
    private bool faulted;
    private bool flushed;

    public TranscriptDumpWriter(string outputPath, Action<string>? onWarning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        this.outputPath = outputPath;
        this.onWarning = onWarning;
    }

    public int RecordedCount
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    public void RecordCommit(int segmentId, long timestampTicks)
    {
        lock (gate)
        {
            if (faulted || entries.Count >= MaxEntries || firstCommitTicksBySegment.Count >= MaxEntries * 2)
            {
                return;
            }

            firstCommitTicksBySegment.TryAdd(segmentId, timestampTicks);
        }
    }

    public void RecordFinal(int segmentId, TimeSpan audioStart, TimeSpan audioEnd, string sourceText, bool forced, long timestampTicks)
    {
        lock (gate)
        {
            if (faulted || string.IsNullOrWhiteSpace(sourceText))
            {
                return;
            }

            if (audioEnd > MaxDuration || entries.Count >= MaxEntries)
            {
                if (!capLogged)
                {
                    capLogged = true;
                    onWarning?.Invoke("Diagnostic --dump-transcript reached its safety cap (10 min / 1024 segments); stopping further recording.");
                }

                return;
            }

            if (firstCommitTicksBySegment.Count < MaxEntries * 2)
            {
                firstCommitTicksBySegment.TryAdd(segmentId, timestampTicks);
            }

            long startMs = Math.Max(0, (long)Math.Round(audioStart.TotalMilliseconds));
            long endMs = Math.Max(startMs, (long)Math.Round(audioEnd.TotalMilliseconds));
            if (indexBySegment.TryGetValue(segmentId, out int existingIndex))
            {
                MutableEntry existing = entries[existingIndex];
                existing.AudioStartMs = startMs;
                existing.AudioEndMs = endMs;
                existing.SourceText = sourceText;
                existing.Forced = forced;
                return;
            }

            indexBySegment[segmentId] = entries.Count;
            entries.Add(new MutableEntry(segmentId, startMs, endMs, sourceText, forced));
        }
    }

    public void RecordTranslation(
        int segmentId,
        string translationText,
        bool isFinal,
        bool isRefinement,
        long timestampTicks,
        double? finalToTranslationMs,
        int? refinementStartSegmentId = null)
    {
        lock (gate)
        {
            if (faulted || string.IsNullOrWhiteSpace(translationText))
            {
                return;
            }

            double? commitToTrMs = null;
            if (!isRefinement && firstCommitTicksBySegment.Remove(segmentId, out long commitTicks) && timestampTicks >= commitTicks)
            {
                commitToTrMs = Math.Round((timestampTicks - commitTicks) * 1_000.0 / TimeSpan.TicksPerSecond, 1);
            }

            if (!indexBySegment.TryGetValue(segmentId, out int idx))
            {
                return;
            }

            MutableEntry entry = entries[idx];
            if (isFinal)
            {
                entry.TranslationText = translationText;
                entry.TranslationIsPrefix = false;
            }
            else if (string.IsNullOrEmpty(entry.TranslationText))
            {
                entry.TranslationText = translationText;
                entry.TranslationIsPrefix = true;
            }

            if (isRefinement)
            {
                entry.Refined = true;
                entry.RefinementStartSegmentId = refinementStartSegmentId ?? segmentId;
            }
            else
            {
                if (commitToTrMs is not null)
                {
                    entry.CommitToTranslationMs = commitToTrMs;
                }

                if (finalToTranslationMs is not null && entry.FinalToTranslationMs is null)
                {
                    entry.FinalToTranslationMs = Math.Round(finalToTranslationMs.Value, 1);
                }
            }
        }
    }

    /// <summary>
    /// Writes all recorded entries as UTF-8 JSONL (idempotent; catches I/O faults cleanly). Runs synchronously once
    /// at session stop on the pipeline notification worker and is strictly bounded to <see cref="MaxEntries"/>
    /// (1,024 lines, opt-in only).
    /// </summary>
    public void Flush()
    {
        TranscriptDumpRecord[] snapshot;
        lock (gate)
        {
            if (faulted)
            {
                return;
            }

            snapshot = new TranscriptDumpRecord[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                MutableEntry e = entries[i];
                snapshot[i] = new TranscriptDumpRecord(
                    e.SegmentId,
                    e.AudioStartMs,
                    e.AudioEndMs,
                    e.SourceText,
                    e.TranslationText,
                    e.Forced,
                    e.Refined,
                    e.CommitToTranslationMs,
                    e.FinalToTranslationMs,
                    e.RefinementStartSegmentId,
                    e.TranslationIsPrefix);
            }

            flushed = true;
        }

        try
        {
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = fullPath + ".tmp";
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16 * 1024))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    writer.WriteLine(JsonSerializer.Serialize(snapshot[i], JsonOptions));
                }
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            lock (gate)
            {
                faulted = true;
            }

            onWarning?.Invoke($"Diagnostic --dump-transcript could not write its output ({ex.GetType().Name}).");
        }
    }

    public void Dispose()
    {
        bool needsFlush;
        lock (gate)
        {
            needsFlush = !flushed && !faulted;
        }

        if (needsFlush)
        {
            Flush();
        }
    }

    private sealed class MutableEntry(int segmentId, long audioStartMs, long audioEndMs, string sourceText, bool forced)
    {
        public int SegmentId { get; } = segmentId;
        public long AudioStartMs { get; set; } = audioStartMs;
        public long AudioEndMs { get; set; } = audioEndMs;
        public string SourceText { get; set; } = sourceText;
        public string? TranslationText { get; set; }
        public bool Forced { get; set; } = forced;
        public bool Refined { get; set; }
        public double? CommitToTranslationMs { get; set; }
        public double? FinalToTranslationMs { get; set; }
        public int? RefinementStartSegmentId { get; set; }
        public bool TranslationIsPrefix { get; set; }
    }
}
