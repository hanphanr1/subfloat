using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Captions a run with a streaming recognizer: every audio frame goes to the model, each model chunk is decoded once
/// as it completes, so partials follow the model's chunk cadence (about 320 ms for the shipped English model) whether
/// the speech has pauses, music under it, or neither.
/// </summary>
/// <remarks>
/// <para>
/// Threading: the pipeline's processing loop calls <see cref="FeedAudio"/> and the other feeds, one at a time, and
/// disposes the engine only after that loop has ended, so the session needs no lock. Decoding runs inline on that
/// loop; it is bounded by the pipeline's audio queue (two seconds, oldest dropped), so a stalled decode can never grow
/// memory. Events are raised on the feeding thread, outside any lock. <see cref="DecodeStats"/> may be read from any
/// thread.
/// </para>
/// <para>
/// Utterances end where the decoder says, not where the audio gets quieter (the deterministic equivalent of sherpa-onnx
/// endpoint rules, with native endpointing off): <see cref="EndpointChunks"/> model chunks in a row that add no text
/// after some text publish a sentence final and reset the session (a pause); <see cref="ResetChunks"/> such chunks
/// with no text at all reset it silently (music or noise the model hears as nothing, whose state is dropped). Utterance
/// IDs count up from 1 per run.
/// </para>
/// <para>
/// Bounds: after <see cref="MaxUtteranceSamples"/> (20 s) of audio in one session, the first chunk that adds no text
/// (a gap between words) rolls the session over; without a gap, <see cref="HardCapSamples"/> (24 s) rolls it over
/// whatever the text. A rollover flushes the model, publishes every word not yet published as a continuation final,
/// and resets the session; the speech continues under a negative continuation ID. Every word is published once, and
/// the native session never holds more than twenty-four seconds of audio state.
/// </para>
/// <para>
/// Translation: the stable words of a partial (all but the last) are committed for translation by
/// <see cref="PrefixCommitTracker"/> at punctuation, every six new words, or every <see cref="PrefixCommitInterval"/>
/// of audio with at least two new words. A committed partial carries <see cref="PartialUpdatedEvent.CommittedPrefix"/>.
/// </para>
/// <para>
/// CPU guard: a <see cref="DigitalSilenceDetector"/> stops feeding the model after two seconds below about -70 dBFS
/// (a paused player), after flushing and publishing the utterance, and resumes on the first audible frame with the
/// 320 ms before it. A queue overflow (<see cref="SkipAudio"/>) commits what was heard and resets the session.
/// </para>
/// <para>
/// Errors: a failing session reports <see cref="CaptionEngineState.Error"/>, is disposed, and a new one is opened after
/// <see cref="RetryDelaySamples"/> of audio, so the engine recovers by itself without retrying on every frame. Slow is
/// reported when the recent decode time exceeds 0.8 of the audio it covered and clears below 0.7.
/// </para>
/// <para>
/// Memory: one native session per run (opened on the first audible frame, so a silent run allocates nothing native),
/// the detector's 320 ms pre-roll ring and a matching scratch buffer, one ring of <see cref="RecentDecodes"/> decode
/// records, and the last model text (the words of at most twenty-four seconds). Frames between model chunks allocate nothing;
/// a decoded chunk reads the text once and allocates partial strings only when the text changed. No timers, no
/// worker, no queue.
/// </para>
/// </remarks>
internal sealed class StreamingCaptionEngine : ICaptionRunEngine
{
    /// <summary>After twenty seconds of audio in one session, the first chunk that adds no text rolls it over at a word gap.</summary>
    public const int MaxUtteranceSamples = 20 * AudioFormat.CaptionSampleRate;

    /// <summary>The session rolls over after twenty-four seconds of audio whatever its text (native left-context stays bounded).</summary>
    public const int HardCapSamples = 24 * AudioFormat.CaptionSampleRate;

    /// <summary>Unchanged chunks after text that end an utterance (about 0.96 s with 320 ms chunks).</summary>
    public const int EndpointChunks = 3;

    /// <summary>Unchanged chunks without any text that reset the session silently (about 2.5 s).</summary>
    public const int ResetChunks = 8;

    /// <summary>Audio after which two new stable words are committed for translation.</summary>
    public const int PrefixCommitIntervalSamples = AudioFormat.CaptionSampleRate * 3 / 2;

    /// <summary>Audio to wait before reopening a session that failed.</summary>
    public const int RetryDelaySamples = AudioFormat.CaptionSampleRate;

    /// <summary>Decode records in the recent real-time factor.</summary>
    public const int RecentDecodes = 16;

    /// <summary>Bounded ring size for live-chunk latency p95/max reporting (zero heap allocations).</summary>
    public const int ChunkStatsWindow = 64;

    /// <summary><see cref="PrefixCommitIntervalSamples"/> as a duration.</summary>
    public static readonly TimeSpan PrefixCommitInterval = SampleTime(PrefixCommitIntervalSamples);

    private const double SlowFactor = 0.8;
    private const double RecoveredFactor = 0.7;
    private const int MaxPublishedRawWords = 256;

    private readonly IStreamingRecognizer recognizer;
    private readonly TimeProvider time;
    private readonly string language;
    private readonly IOnlinePunctuator? punctuator;
    private readonly bool ownsPunctuator;
    private readonly Glossary? glossary;
    private readonly bool hideFillers;
    private readonly DigitalSilenceDetector silence = new();
    private readonly PrefixCommitTracker prefixes = new();
    private readonly StreamingDisplayStabilizer stabilizer = new();
    private readonly float[] preRoll;
    private readonly string[] publishedRawWords = new string[MaxPublishedRawWords];
    private readonly string[] rawTokensScratch = new string[MaxPublishedRawWords + StreamingDisplayStabilizer.MaxWords];
    private readonly StringBuilder rawSliceBuilder = new(256);
    private int publishedRawWordCount;

    // Owned by the feeding thread.
    private IStreamingRecognizerSession? session;
    private bool running;
    private bool disposed;
    private bool failed;
    private int publishId;
    private int nextUtterance = 1;
    private int nextContinuation = -1;
    private TimeSpan utteranceStart;
    private TimeSpan audioEnd;
    private long samplesInSession;
    private long samplesSinceCommit;
    private long retryAfter;
    private long fedSamples;
    private int unchangedChunks;
    private bool midSentence;
    private bool idUsed;
    private string lastRaw = string.Empty;
    private string lastPartial = string.Empty;
    private string recentPunctuationContext = string.Empty;
    private int lastTranslatedSegmentId;
    private int lastTranslatedWordCount;
    private int lastPunctuatedWordCount;
    private long pendingSamples;
    private long pendingTicks;

    private readonly Lock statsGate = new();
    private readonly long[] recentTicks = new long[RecentDecodes];
    private readonly long[] recentSamples = new long[RecentDecodes];
    private readonly long[] chunkTicksRing = new long[ChunkStatsWindow];
    private readonly long[] chunkTicksScratch = new long[ChunkStatsWindow];
    private int recentCount;
    private int recentNext;
    private int chunkCount;
    private int chunkNext;
    private bool warmedUp;
    private bool slow;
    private long decodes;
    private long decodeTicks;
    private long decodedSamples;
    private long lastTicks;
    private long lastSamples;
    private long flushes;
    private long flushTicks;
    private double recentFactor;

    public StreamingCaptionEngine(
        IStreamingRecognizer recognizer,
        TimeProvider time,
        IOnlinePunctuator? punctuator = null,
        Glossary? glossary = null,
        bool ownsPunctuator = false,
        bool hideFillers = true)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(time);
        this.recognizer = recognizer;
        this.time = time;
        this.punctuator = punctuator;
        this.glossary = glossary;
        this.ownsPunctuator = ownsPunctuator;
        this.hideFillers = hideFillers;
        language = string.IsNullOrWhiteSpace(recognizer.Language) ? "en" : recognizer.Language.Trim();
        preRoll = new float[silence.PreRollSamples];
        publishId = nextUtterance++;
    }

    public event Action<PartialUpdatedEvent>? PartialUpdated;

    public event Action<FinalizedEvent>? Finalized;

    public event Action<CaptionEngineStateChange>? StateChanged;

    public long DroppedFinalCount => 0;

    public CaptionDecodeStats DecodeStats
    {
        get
        {
            lock (statsGate)
            {
                ComputeChunkPercentilesLocked(out double chunkMsP95, out double chunkMsMax);
                return new CaptionDecodeStats(
                    decodes,
                    TimeSpan.FromTicks(decodeTicks),
                    SampleTime(decodedSamples),
                    TimeSpan.FromTicks(lastTicks),
                    SampleTime(lastSamples),
                    recentFactor,
                    flushes,
                    TimeSpan.FromTicks(flushTicks),
                    chunkMsP95,
                    chunkMsMax);
            }
        }
    }

    /// <summary>Whether a native session is open (for tests).</summary>
    internal bool HasSession => session is not null;

    /// <summary>Whether the model is fed (false during digital silence) (for tests).</summary>
    internal bool Accepting => !silence.IsSilent;

    /// <summary>Audio in the current native session, in samples (for tests).</summary>
    internal long SessionSamples => samplesInSession;

    public void Start()
    {
        if (disposed || running)
        {
            return;
        }

        running = true;
        Raise(StateChanged, new CaptionEngineStateChange(CaptionEngineState.Listening));
    }

    public void FeedAudio(ReadOnlySpan<float> frame, TimeSpan start)
    {
        if (!running || disposed || frame.IsEmpty)
        {
            return;
        }

        audioEnd = start + SampleTime(frame.Length);
        fedSamples += frame.Length;
        DigitalSilenceTransition transition = silence.Process(frame);
        if (transition == DigitalSilenceTransition.Entered)
        {
            // The player paused (or the source went silent): publish what was said and stop feeding the model.
            EndUtterance(flush: true, endSentence: true, continuation: false);
            return;
        }

        if (silence.IsSilent || fedSamples < retryAfter)
        {
            return;
        }

        if (session is null && !TryOpenSession())
        {
            return;
        }

        if (transition == DigitalSilenceTransition.Resumed)
        {
            int count = silence.DrainPreRoll(preRoll);
            if (count > 0)
            {
                if (samplesInSession == 0)
                {
                    utteranceStart = start - SampleTime(count);
                }

                if (!Accept(preRoll.AsSpan(0, count)))
                {
                    return;
                }
            }
        }

        if (samplesInSession == 0 && lastRaw.Length == 0)
        {
            utteranceStart = start;
        }

        Accept(frame);
    }

    public void SkipAudio(long samples)
    {
        if (!running || disposed || samples <= 0)
        {
            return;
        }

        // Audio was lost: commit what was heard, and never splice the model's state across the gap.
        EndUtterance(flush: true, endSentence: false, continuation: true);
        audioEnd += SampleTime(samples);
        utteranceStart = audioEnd;

        // Nor the pre-roll: the next audible frame resumes with nothing from before the gap.
        silence.Reset();
    }

    public void EndAudio()
    {
        if (running && !disposed)
        {
            EndUtterance(flush: true, endSentence: true, continuation: false);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            disposed = true;
            running = false;
            CloseSession();
            stabilizer.Reset();
            recentPunctuationContext = string.Empty;
            if (ownsPunctuator)
            {
                try
                {
                    punctuator?.Dispose();
                }
                catch (Exception)
                {
                    // Punctuator disposal must never prevent engine shutdown.
                }
            }

            Raise(StateChanged, new CaptionEngineStateChange(CaptionEngineState.Stopped));
        }

        return ValueTask.CompletedTask;
    }

    private bool TryOpenSession()
    {
        try
        {
            session = recognizer.CreateSession();
            return true;
        }
        catch (Exception error)
        {
            retryAfter = fedSamples + RetryDelaySamples;
            ReportError(publishId, error);
            return false;
        }
    }

    /// <summary>Feeds samples to the model and handles a completed chunk. False when the session failed.</summary>
    private bool Accept(ReadOnlySpan<float> samples)
    {
        if (samplesInSession > 0 && samplesInSession + samples.Length > HardCapSamples)
        {
            // Never let the native state cover more than the hard cap, even between model chunks.
            EndUtterance(flush: true, endSentence: false, continuation: true);
            if (session is null)
            {
                return false;
            }
        }

        samplesInSession += samples.Length;
        samplesSinceCommit += samples.Length;
        pendingSamples += samples.Length;
        bool decoded;
        long started = time.GetTimestamp();
        try
        {
            decoded = session!.Accept(samples);
        }
        catch (Exception error)
        {
            Fail(error);
            return false;
        }

        // Feature extraction between model chunks costs CPU too: it counts towards the next decode.
        pendingTicks += time.GetElapsedTime(started).Ticks;
        if (decoded)
        {
            RecordDecode(recent: true);
            OnChunk();
        }

        return session is not null;
    }

    /// <summary>Reads the model text after a decoded chunk and applies the endpoint, rollover and partial rules.</summary>
    private void OnChunk()
    {
        if (samplesInSession >= HardCapSamples)
        {
            // Also when the text stopped changing (noise the model hears as nothing), so the stream stays bounded.
            EndUtterance(flush: true, endSentence: false, continuation: true);
            return;
        }

        string raw;
        try
        {
            raw = session!.ReadText();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        if (string.Equals(raw, lastRaw, StringComparison.Ordinal))
        {
            unchangedChunks++;
            if (lastPartial.Length > 0)
            {
                if (unchangedChunks >= EndpointChunks)
                {
                    // A pause after speech: publish the sentence final and keep the native stream warm unless at hard cap.
                    if (samplesInSession >= HardCapSamples)
                    {
                        EndUtterance(flush: true, endSentence: true, continuation: false);
                    }
                    else
                    {
                        EndSoftUtterance();
                    }
                }
                else if (samplesInSession >= MaxUtteranceSamples)
                {
                    // A gap between words in long speech: the best place to roll over and reset the native stream.
                    EndUtterance(flush: true, endSentence: false, continuation: true);
                }
                else if (stabilizer.HasHeldTailWord)
                {
                    // The last hypothesis word stayed unchanged for one chunk: release it from the word-completion hold.
                    UpdateAndPublishPartial(lastPartial);
                }
            }
            else if (unchangedChunks >= ResetChunks)
            {
                // Music or noise the model hears as nothing: drop its state without publishing anything.
                ResetSession();
            }

            return;
        }

        unchangedChunks = 0;
        lastRaw = raw;
        string utteranceRaw = ExtractRawAfterPublished(raw);
        string text = StreamingCaptionText.Format(utteranceRaw, 0, sentenceStart: !midSentence, endSentence: false);
        if (text.Length == 0)
        {
            return;
        }

        if (string.Equals(text, lastPartial, StringComparison.Ordinal))
        {
            if (stabilizer.HasHeldTailWord)
            {
                UpdateAndPublishPartial(lastPartial);
            }

            return;
        }

        lastPartial = text;
        ClearFailure();
        UpdateAndPublishPartial(text);
    }

    private void UpdateAndPublishPartial(string text)
    {
        DisplayStabilizerSnapshot snapshot = stabilizer.Update(text);
        if (!snapshot.Changed)
        {
            return;
        }

        string committed = snapshot.Committed;
        string tail = snapshot.Tail;
        string? prefix = null;

        // P0-E punctuation-aware prefix commits: punctuate the unfrozen committed suffix whenever CommittedWordCount
        // grew by >= 2 BEFORE prefix evaluation so SimultaneousPrefixPolicy sees real clause/sentence punctuation.
        // Strictly bounded to at most one punctuator call per decoded chunk.
        bool punctuatedThisChunk = false;
        if (snapshot.CommittedWordCount > 0 && snapshot.CommittedWordCount >= lastPunctuatedWordCount + 2)
        {
            lastPunctuatedWordCount = snapshot.CommittedWordCount;
            punctuatedThisChunk = true;
            if (TryFormatUnfrozenCommitted(sentenceStart: !midSentence))
            {
                committed = stabilizer.CommittedText;
            }
        }

        // P0-E Item 12: drop standalone fillers from committed text (never the live changing tail) BEFORE
        // translation keying so word counts and prefix commits stay consistent with displayed committed text.
        string displayCommitted = hideFillers ? StreamingCaptionText.RemoveFillers(committed) : committed;
        int keyWordCount = hideFillers ? PunctuationGuard.CountWords(displayCommitted) : snapshot.CommittedWordCount;
        bool tailAttached = snapshot.TailAttached && PreservesFinalToken(committed, displayCommitted);

        // Key live translation emission by (segmentId, filteredCommittedWordCount) so casing/punctuation-only
        // updates and dropped fillers never re-trigger translation.
        bool hasNewCommittedWords = keyWordCount > 0
            && (publishId != lastTranslatedSegmentId || keyWordCount > lastTranslatedWordCount);
        if (hasNewCommittedWords)
        {
            // Evaluate prefix commit cadence on stabilized, punctuated, filler-filtered committed words only.
            string committedWithBoundary = string.Concat(displayCommitted, " ");
            prefix = prefixes.Evaluate(committedWithBoundary.AsSpan(), displayCommitted, language,
                samplesSinceCommit >= PrefixCommitIntervalSamples);
            if (prefix is not null)
            {
                samplesSinceCommit = 0;
                lastTranslatedSegmentId = publishId;
                lastTranslatedWordCount = keyWordCount;

                // If a dwell commit fired after only +1 committed word (so punctuation did not run above),
                // format the unfrozen suffix once (still <= 1 punctuator call per decoded chunk).
                if (!punctuatedThisChunk && TryFormatUnfrozenCommitted(sentenceStart: !midSentence))
                {
                    lastPunctuatedWordCount = snapshot.CommittedWordCount;
                    committed = stabilizer.CommittedText;
                    displayCommitted = hideFillers ? StreamingCaptionText.RemoveFillers(committed) : committed;
                    tailAttached = snapshot.TailAttached && PreservesFinalToken(committed, displayCommitted);
                    if (PunctuationGuard.CountWords(prefix) == keyWordCount)
                    {
                        prefix = displayCommitted;
                    }
                }
            }
        }

        if (displayCommitted.Length == 0 && tail.Length == 0)
        {
            return;
        }

        idUsed = true;
        Raise(PartialUpdated, new PartialUpdatedEvent(publishId, displayCommitted, tail, language, prefix, tailAttached));
    }

    /// <summary>
    /// Ends the current utterance: optionally flushes the model's look-ahead, publishes every word not yet published as
    /// a final, and resets the session. A continuation keeps the sentence going under a new negative ID; otherwise the
    /// next utterance starts a sentence under the next positive ID.
    /// </summary>
    private void EndUtterance(bool flush, bool endSentence, bool continuation)
    {
        if (session is null)
        {
            ResetState(continuation: false);
            return;
        }

        string raw;
        long started = time.GetTimestamp();
        try
        {
            if (flush && samplesInSession > 0)
            {
                session.Flush();
            }

            raw = session.ReadText();
            session.Reset();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        if (flush)
        {
            // The flush decodes look-ahead padding, not live audio: it counts in the totals but not in the speed check.
            pendingTicks += time.GetElapsedTime(started).Ticks;
            RecordDecode(recent: false);
        }

        string utteranceRaw = ExtractRawAfterPublished(raw);
        string text = FormatFinalUtterance(utteranceRaw, sentenceStart: !midSentence, endSentence);
        int id = publishId;
        TimeSpan start = utteranceStart;
        bool published = text.Length > 0;
        if (published)
        {
            UpdatePunctuationContext(text);
        }

        idUsed |= published;
        ResetState(continuation: published && continuation);
        if (published)
        {
            ClearFailure();
            Raise(Finalized, new FinalizedEvent(id, text, start, audioEnd, language));
        }
    }

    /// <summary>
    /// Publishes a sentence final at a natural pause without resetting the native stream, recording the published raw
    /// prefix so subsequent utterances slice cleanly after it and avoid the ~0.94 s cold-restart stall.
    /// Falls back to a hard reset if the published raw word buffer would overflow <see cref="MaxPublishedRawWords"/>.
    /// </summary>
    private void EndSoftUtterance()
    {
        if (session is null)
        {
            ResetState(continuation: false);
            return;
        }

        int totalRawTokens = CountRawTokens(lastRaw);
        if (totalRawTokens > MaxPublishedRawWords)
        {
            EndUtterance(flush: true, endSentence: true, continuation: false);
            return;
        }

        string utteranceRaw = ExtractRawAfterPublished(lastRaw);
        string text = FormatFinalUtterance(utteranceRaw, sentenceStart: !midSentence, endSentence: true);
        int id = publishId;
        TimeSpan start = utteranceStart;
        bool published = text.Length > 0;
        if (published)
        {
            UpdatePunctuationContext(text);
            RecordPublishedRawWords(lastRaw);
        }

        idUsed |= published;
        ResetUtteranceState(continuation: false);
        if (published)
        {
            ClearFailure();
            Raise(Finalized, new FinalizedEvent(id, text, start, audioEnd, language));
        }
    }

    /// <summary>Drops the session's state without publishing (nothing was recognised).</summary>
    private void ResetSession()
    {
        try
        {
            session!.Reset();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        ResetState(continuation: false, keepId: true);
    }

    private void ResetState(bool continuation, bool keepId = false)
    {
        samplesInSession = 0;
        lastRaw = string.Empty;
        if (publishedRawWordCount > 0)
        {
            Array.Clear(publishedRawWords, 0, publishedRawWordCount);
            publishedRawWordCount = 0;
        }

        ResetUtteranceState(continuation, keepId);
    }

    private void ResetUtteranceState(bool continuation, bool keepId = false)
    {
        samplesSinceCommit = 0;
        unchangedChunks = 0;
        lastPartial = string.Empty;
        prefixes.Reset();
        stabilizer.Reset();
        lastTranslatedSegmentId = 0;
        lastTranslatedWordCount = 0;
        lastPunctuatedWordCount = 0;
        utteranceStart = audioEnd;
        if (keepId)
        {
            return;
        }

        midSentence = continuation;
        if (continuation)
        {
            publishId = nextContinuation;
            nextContinuation = nextContinuation == int.MinValue ? -1 : nextContinuation - 1;
        }
        else if (idUsed)
        {
            // An ID that never reached a subscriber is reused, so silence and music do not burn IDs.
            publishId = nextUtterance;
            nextUtterance = nextUtterance == int.MaxValue ? 1 : nextUtterance + 1;
        }

        idUsed = false;
    }

    private string ExtractRawAfterPublished(string fullRaw)
    {
        if (publishedRawWordCount == 0 || string.IsNullOrEmpty(fullRaw))
        {
            return fullRaw;
        }

        int tokenCount = TokenizeRaw(fullRaw, rawTokensScratch, publishedRawWords, publishedRawWordCount);
        if (tokenCount == 0)
        {
            return string.Empty;
        }

        string? boundarySuffix;
        int startIndex;
        if (!StreamingDisplayStabilizer.TryAlignPrefixByCoreCharacters(
                publishedRawWords,
                publishedRawWordCount,
                rawTokensScratch,
                tokenCount,
                reusableFirstTail: null,
                out startIndex,
                out boundarySuffix))
        {
            startIndex = Math.Min(publishedRawWordCount, tokenCount);
            boundarySuffix = null;
        }

        rawSliceBuilder.Clear();
        if (!string.IsNullOrEmpty(boundarySuffix))
        {
            rawSliceBuilder.Append(boundarySuffix);
        }

        for (int i = startIndex; i < tokenCount; i++)
        {
            if (rawSliceBuilder.Length > 0)
            {
                rawSliceBuilder.Append(' ');
            }

            rawSliceBuilder.Append(rawTokensScratch[i]);
        }

        Array.Clear(rawTokensScratch, 0, tokenCount);
        return rawSliceBuilder.ToString();
    }

    private void RecordPublishedRawWords(string fullRaw)
    {
        int previous = publishedRawWordCount;
        int count = TokenizeRaw(fullRaw, publishedRawWords, publishedRawWords, previous);
        if (previous > count)
        {
            Array.Clear(publishedRawWords, count, previous - count);
        }

        publishedRawWordCount = count;
    }

    private static int CountRawTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        ReadOnlySpan<char> span = text.AsSpan();
        int count = 0;
        int pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            count++;
        }

        return count;
    }

    private static int TokenizeRaw(string text, string[] destination, string[] existingPrefix, int existingCount)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        int count = 0;
        int pos = 0;
        while (pos < span.Length && count < destination.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            ReadOnlySpan<char> token = span[start..pos];
            destination[count] = count < existingCount && token.Equals(existingPrefix[count].AsSpan(), StringComparison.Ordinal)
                ? existingPrefix[count]
                : token.ToString();
            count++;
        }

        return count;
    }

    /// <summary>Reports the failure as state and drops the session; a new one opens after a short delay.</summary>
    private void Fail(Exception error)
    {
        int segment = publishId;
        CloseSession();
        ResetState(continuation: false);
        pendingSamples = 0;
        pendingTicks = 0;
        retryAfter = fedSamples + RetryDelaySamples;
        ReportError(segment, error);
    }

    private void ReportError(int segment, Exception error)
    {
        failed = true;
        Raise(StateChanged, new CaptionEngineStateChange(CaptionEngineState.Error, segment, error));
    }

    private void ClearFailure()
    {
        if (failed)
        {
            failed = false;
            Raise(StateChanged, new CaptionEngineStateChange(slow ? CaptionEngineState.Slow : CaptionEngineState.Listening));
        }
    }

    private void CloseSession()
    {
        var closing = session;
        session = null;
        try
        {
            closing?.Dispose();
        }
        catch (Exception)
        {
            // A session that cannot close cleanly has nothing left to report.
        }
    }

    /// <summary>
    /// Counts one decode: live chunks (<paramref name="recent"/> = true) update live totals, last RTF, recent speed
    /// check, and the 64-slot chunk latency ring; flushes (<paramref name="recent"/> = false) are tracked separately so
    /// tail-padding flushes never inflate average or last RTF.
    /// </summary>
    private void RecordDecode(bool recent)
    {
        long samples = pendingSamples;
        long ticks = pendingTicks;
        pendingSamples = 0;
        pendingTicks = 0;
        CaptionEngineState? change = null;
        lock (statsGate)
        {
            if (!recent)
            {
                flushes++;
                flushTicks += ticks;
                return;
            }

            decodes++;
            decodeTicks += ticks;
            decodedSamples += samples;
            lastTicks = ticks;
            lastSamples = samples;

            chunkTicksRing[chunkNext] = ticks;
            chunkNext = (chunkNext + 1) % ChunkStatsWindow;
            if (chunkCount < ChunkStatsWindow)
            {
                chunkCount++;
            }

            if (!warmedUp)
            {
                // The first decode pays for first-touch paging, like the windowed engine's warm-up decode.
                warmedUp = true;
                return;
            }

            recentTicks[recentNext] = ticks;
            recentSamples[recentNext] = samples;
            recentNext = (recentNext + 1) % RecentDecodes;
            recentCount = Math.Min(recentCount + 1, RecentDecodes);
            long tickSum = 0;
            long sampleSum = 0;
            for (int i = 0; i < recentCount; i++)
            {
                tickSum += recentTicks[i];
                sampleSum += recentSamples[i];
            }

            recentFactor = sampleSum > 0 ? (double)tickSum / SampleTime(sampleSum).Ticks : 0;
            if (!slow && recentCount >= RecentDecodes / 2 && recentFactor > SlowFactor)
            {
                slow = true;
                change = CaptionEngineState.Slow;
            }
            else if (slow && recentFactor < RecoveredFactor)
            {
                slow = false;
                change = CaptionEngineState.Listening;
            }
        }

        if (change is { } state && !failed)
        {
            Raise(StateChanged, new CaptionEngineStateChange(state));
        }
    }

    private bool TryFormatUnfrozenCommitted(bool sentenceStart)
    {
        int committedCount = stabilizer.CommittedWordCount;
        if (committedCount == 0)
        {
            return false;
        }

        int freezeEnd = stabilizer.FrozenWordCount;
        string frozenPrefix = freezeEnd > 0 ? stabilizer.GetCommittedSlice(0, freezeEnd) : string.Empty;
        string unfrozenSuffix = stabilizer.GetCommittedSlice(freezeEnd, committedCount - freezeEnd);
        if (string.IsNullOrWhiteSpace(unfrozenSuffix))
        {
            return false;
        }

        string leftContext = CombinePunctuationContext(recentPunctuationContext, frozenPrefix);
        bool suffixSentenceStart = freezeEnd == 0 ? sentenceStart : PunctuationGuard.EndsWithTerminal(frozenPrefix);
        string formatted = punctuator is not null
            ? punctuator.Restore(unfrozenSuffix, leftContext, suffixSentenceStart, glossary)
            : StreamingCaptionText.ApplyCommittedRewrites(unfrozenSuffix, glossary);

        // Non-endpoint committed prefixes must never show a provisional sentence-final period/question/exclamation
        // on the final word (it would flip once subsequent words arrive in the same utterance).
        string stripped = PunctuationGuard.StripTrailingTerminalPunctuation(formatted);
        return stabilizer.TryApplyCommittedSuffixFormatting(freezeEnd, stripped);
    }

    private string FormatFinalUtterance(string raw, bool sentenceStart, bool endSentence)
    {
        string formatted = StreamingCaptionText.Format(raw, 0, sentenceStart, endSentence: false);
        if (formatted.Length == 0)
        {
            return string.Empty;
        }

        // Preserve already-displayed committed words so a late beam flip never rewrites committed text on the overlay.
        string aligned = stabilizer.BuildFinalText(formatted);
        int freezeEnd = stabilizer.FrozenWordCount;
        if (freezeEnd > 0)
        {
            string frozenPrefix = stabilizer.GetCommittedSlice(0, freezeEnd);
            string unfrozenPart = SliceWordsFrom(aligned, freezeEnd);
            if (unfrozenPart.Length == 0)
            {
                string filteredFrozen = hideFillers ? StreamingCaptionText.RemoveFillers(frozenPrefix) : frozenPrefix;
                return FinalizeEnding(filteredFrozen, endSentence);
            }

            string leftContext = CombinePunctuationContext(recentPunctuationContext, frozenPrefix);
            bool tailSentenceStart = PunctuationGuard.EndsWithTerminal(frozenPrefix);
            string restoredTail = punctuator is not null
                ? punctuator.Restore(unfrozenPart, leftContext, tailSentenceStart, glossary)
                : StreamingCaptionText.ApplyCommittedRewrites(unfrozenPart, glossary);

            string combined = restoredTail.Length > 0 ? string.Concat(frozenPrefix, " ", restoredTail) : frozenPrefix;
            if (hideFillers)
            {
                combined = StreamingCaptionText.RemoveFillers(combined);
            }

            return FinalizeEnding(combined, endSentence);
        }

        string restored = punctuator is not null
            ? punctuator.Restore(aligned, recentPunctuationContext, sentenceStart, glossary)
            : StreamingCaptionText.ApplyCommittedRewrites(aligned, glossary);
        if (hideFillers)
        {
            restored = StreamingCaptionText.RemoveFillers(restored);
        }

        return FinalizeEnding(restored, endSentence);
    }

    private static bool PreservesFinalToken(string original, string filtered)
    {
        if (original.Length == 0 || filtered.Length == 0)
        {
            return false;
        }

        ReadOnlySpan<char> origSpan = original.AsSpan().TrimEnd();
        ReadOnlySpan<char> filtSpan = filtered.AsSpan().TrimEnd();
        int origSpace = origSpan.LastIndexOf(' ');
        ReadOnlySpan<char> lastOrig = origSpace >= 0 ? origSpan[(origSpace + 1)..] : origSpan;
        int filtSpace = filtSpan.LastIndexOf(' ');
        ReadOnlySpan<char> lastFilt = filtSpace >= 0 ? filtSpan[(filtSpace + 1)..] : filtSpan;
        return lastOrig.Equals(lastFilt, StringComparison.OrdinalIgnoreCase);
    }

    private static string FinalizeEnding(string restored, bool endSentence)
    {
        if (!endSentence)
        {
            return PunctuationGuard.StripTrailingTerminalPunctuation(restored);
        }

        if (restored.Length > 0 && !char.IsPunctuation(restored[^1]))
        {
            return string.Concat(restored, ".");
        }

        return restored;
    }

    private static string CombinePunctuationContext(string priorContext, string frozenPrefix)
    {
        if (string.IsNullOrEmpty(frozenPrefix))
        {
            return priorContext;
        }

        string combined = string.IsNullOrEmpty(priorContext)
            ? frozenPrefix
            : string.Concat(priorContext, " ", frozenPrefix);
        return PunctuationGuard.BoundLeftContext(combined);
    }

    private static string SliceWordsFrom(string text, int skipWords)
    {
        if (skipWords <= 0 || string.IsNullOrEmpty(text))
        {
            return text;
        }

        ReadOnlySpan<char> span = text.AsSpan();
        int pos = 0;
        int seen = 0;
        while (pos < span.Length && seen < skipWords)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                return string.Empty;
            }

            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            seen++;
        }

        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
        {
            pos++;
        }

        return pos < span.Length ? text[pos..] : string.Empty;
    }

    private void UpdatePunctuationContext(string finalizedText)
    {
        string combined = string.IsNullOrEmpty(recentPunctuationContext)
            ? finalizedText
            : string.Concat(recentPunctuationContext, " ", finalizedText);
        recentPunctuationContext = PunctuationGuard.BoundLeftContext(combined);
    }

    private void ComputeChunkPercentilesLocked(out double p95Ms, out double maxMs)
    {
        int count = chunkCount;
        if (count == 0)
        {
            p95Ms = 0;
            maxMs = 0;
            return;
        }

        Array.Copy(chunkTicksRing, chunkTicksScratch, count);
        Array.Sort(chunkTicksScratch, 0, count);
        int p95Index = Math.Clamp((int)Math.Ceiling(count * 0.95) - 1, 0, count - 1);
        p95Ms = chunkTicksScratch[p95Index] * 1_000.0 / TimeSpan.TicksPerSecond;
        maxMs = chunkTicksScratch[count - 1] * 1_000.0 / TimeSpan.TicksPerSecond;
    }

    private static TimeSpan SampleTime(long samples) =>
        TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);

    /// <summary>Raises an event; one failing subscriber never stops the others or the engine.</summary>
    private static void Raise<T>(Action<T>? handlers, T value)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (Action<T> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(value);
            }
            catch (Exception)
            {
                // Isolated: see the summary.
            }
        }
    }
}
