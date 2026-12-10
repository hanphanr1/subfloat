using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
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
/// after some text publish a sentence final (a pause). Short sessions stay warm via soft endpoints to avoid the ~0.94 s
/// cold-restart stall; once the session has accumulated <see cref="SoftResetSamples"/> (12 s), the next natural pause
/// flushes and resets the native stream cleanly so long sessions never drift into mid-sentence rollovers.
/// <see cref="ResetChunks"/> unchanged chunks with no text at all reset the session silently (music or noise the model
/// hears as nothing, whose state is dropped). Utterance IDs count up from 1 per run.
/// </para>
/// <para>
/// Bounds: for continuous speech with no pause, after <see cref="MaxUtteranceSamples"/> (20 s) of audio in one session,
/// the first chunk that adds no text (a gap between words) rolls the session over; without a gap,
/// <see cref="HardCapSamples"/> (24 s) rolls it over whatever the text. A rollover flushes the model, publishes every
/// word not yet published as a continuation final, and resets the session; the speech continues under a negative
/// continuation ID. Every word is published once, and the native session never holds more than twenty-four seconds of
/// audio state.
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
    /// <summary>Minimum committed characters before a clean sentence-terminal boundary (<c>.</c>/<c>?</c>/<c>!</c>) triggers a warm soft split without resetting the native stream.</summary>
    public const int SoftSplitSentenceMinChars = 15;

    /// <summary>Minimum committed words required before a sentence-terminal warm soft split (avoids splitting single-word abbreviations like <c>Dr.</c>).</summary>
    public const int SoftSplitSentenceMinWords = 3;

    /// <summary>Minimum committed characters before a sentence-terminal warm soft split in a segment that began mid-sentence (after a <see cref="MaxCommittedSegmentChars"/> cut), so short continuation fragments are never published alone.</summary>
    public const int SoftSplitContinuationSentenceMinChars = 80;

    /// <summary>Minimum committed characters on long run-on speech without sentence punctuation before a clean clause boundary (<c>,</c> or <c>;</c>) triggers a warm soft split.</summary>
    public const int SoftSplitClauseMinChars = 120;

    /// <summary>Minimum committed words required before a clause-boundary warm soft split (avoids splitting short comma lists).</summary>
    public const int SoftSplitClauseMinWords = 10;

    /// <summary>Maximum committed characters in one continuous utterance before a warm soft split publishes a bounded segment without resetting the native stream.</summary>
    public const int MaxCommittedSegmentChars = 200;

    /// <summary>Audio after which the next natural pause resets the native stream cleanly instead of staying warm.</summary>
    public const int SoftResetSamples = 12 * AudioFormat.CaptionSampleRate;

    /// <summary>After twenty seconds of audio in one session, the first chunk that adds no text rolls it over at a word gap.</summary>
    public const int MaxUtteranceSamples = 20 * AudioFormat.CaptionSampleRate;

    /// <summary>The session rolls over after twenty-four seconds of audio whatever its text (native left-context stays bounded).</summary>
    public const int HardCapSamples = 24 * AudioFormat.CaptionSampleRate;

    /// <summary>Unchanged chunks after text that end an utterance (about 0.96 s with 320 ms chunks).</summary>
    public const int EndpointChunks = 3;

    /// <summary>Unchanged chunks without any text that reset the session silently (about 2.5 s).</summary>
    public const int ResetChunks = 8;

    /// <summary>Audio after which new stable words are committed for local translation (default 1.5 s).</summary>
    public const int PrefixCommitIntervalSamples = AudioFormat.CaptionSampleRate * 3 / 2;

    /// <summary>Audio after which new stable words are committed for concurrent remote streaming (0.8 s, still requiring >= 3 clean stable words).</summary>
    public const int RemotePrefixCommitIntervalSamples = AudioFormat.CaptionSampleRate * 4 / 5;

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
    private readonly int prefixCommitIntervalSamples;
    private readonly bool allowAgreedTailOnFirstCommit;
    private readonly DigitalSilenceDetector silence = new();
    private readonly PrefixCommitTracker prefixes;
    private readonly StreamingDisplayStabilizer stabilizer = new();
    private readonly float[] preRoll;
    private string publishedRaw = string.Empty;
    private int publishedCoreCharCount;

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
    private string lastSessionRaw = string.Empty;
    private string lastRaw = string.Empty;
    private string lastPartial = string.Empty;
    private string pendingRolloverToken = string.Empty;
    private string rolloverStripLeadingWord = string.Empty;
    private string recentPunctuationContext = string.Empty;
    private int lastTranslatedSegmentId;
    private int lastTranslatedWordCount;
    private int lastPunctuatedWordCount;
    private int lastPublishedCommittedWordCount;
    private long pendingSamples;
    private long pendingTicks;

    private readonly Lock statsGate = new();
    private readonly long[] recentTicks = new long[RecentDecodes];
    private readonly long[] recentSamples = new long[RecentDecodes];
    private readonly long[] chunkTicksRing = new long[ChunkStatsWindow];
    private readonly long[] chunkTicksScratch = new long[ChunkStatsWindow];
    // Whole-session fixed-bin histograms (zero heap allocations per chunk, 2 * 2,804 B = 5,608 B fixed per engine).
    private readonly FixedHistogram sessionChunkMsHistogram = FixedHistogram.CreateChunkMs();
    private readonly FixedHistogram sessionRtfHistogram = FixedHistogram.CreateRtf();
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
        bool hideFillers = true,
        int prefixWordCadenceUnits = SimultaneousPrefixPolicy.WordCadenceUnits,
        int prefixSubsequentDwellMinUnits = PrefixCommitTracker.MinNewWords,
        int prefixCommitIntervalSamples = PrefixCommitIntervalSamples,
        bool allowAgreedTailOnFirstCommit = false)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(time);
        this.recognizer = recognizer;
        this.time = time;
        this.punctuator = punctuator;
        this.prefixes = new PrefixCommitTracker(prefixWordCadenceUnits, prefixSubsequentDwellMinUnits);
        this.glossary = glossary;
        this.ownsPunctuator = ownsPunctuator;
        this.hideFillers = hideFillers;
        this.prefixCommitIntervalSamples = Math.Max(AudioFormat.CaptionSampleRate / 2, prefixCommitIntervalSamples);
        this.allowAgreedTailOnFirstCommit = allowAgreedTailOnFirstCommit;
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
                    chunkMsMax,
                    sessionChunkMsHistogram.Quantile(0.50),
                    sessionChunkMsHistogram.Quantile(0.95),
                    sessionChunkMsHistogram.Max,
                    sessionRtfHistogram.Quantile(0.50),
                    sessionRtfHistogram.Quantile(0.95));
            }
        }
    }

    /// <summary>Whether a native session is open (for tests).</summary>
    internal bool HasSession => session is not null;

    /// <summary>Whether the model is fed (false during digital silence) (for tests).</summary>
    internal bool Accepting => !silence.IsSilent;

    /// <summary>Audio in the current native session, in samples (for tests).</summary>
    internal long SessionSamples => samplesInSession;

    /// <summary>Last prefix recorded by <see cref="PrefixCommitTracker"/> for the current segment (for tests).</summary>
    internal string LastCommittedPrefix => prefixes.LastPrefix;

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
        EndUtterance(flush: true, endSentence: false, continuation: true, forced: true);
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
            EndUtterance(flush: true, endSentence: false, continuation: true, forced: true, holdTrailingWord: true);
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
            EndUtterance(flush: true, endSentence: false, continuation: true, forced: true, holdTrailingWord: true);
            return;
        }

        string sessionRaw;
        try
        {
            sessionRaw = session!.ReadText();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        if (string.Equals(sessionRaw, lastSessionRaw, StringComparison.Ordinal))
        {
            unchangedChunks++;
            if (lastPartial.Length > 0)
            {
                if (unchangedChunks >= EndpointChunks)
                {
                    // A pause after speech: publish the sentence final. Reset the native stream cleanly once the
                    // session reaches SoftResetSamples (12 s) so paused speech never hits mid-sentence 20 s / 24 s rollovers.
                    if (samplesInSession >= SoftResetSamples)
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
                    EndUtterance(flush: true, endSentence: false, continuation: true, forced: true);
                }
                else if (stabilizer.HasHeldTailWord)
                {
                    // The last hypothesis word stayed unchanged for one chunk: release it from the word-completion hold.
                    UpdateAndPublishPartial(lastPartial);
                }
            }
            else if (pendingRolloverToken.Length > 0 && unchangedChunks >= EndpointChunks)
            {
                // Flush a carried rollover token if speech stopped right after the hard-cap rollover.
                EndUtterance(flush: false, endSentence: true, continuation: false);
            }
            else if (unchangedChunks >= ResetChunks)
            {
                // Music or noise the model hears as nothing: drop its state without publishing anything.
                ResetSession();
            }

            return;
        }

        unchangedChunks = 0;
        lastSessionRaw = sessionRaw;
        string raw = NormalizeSessionRaw(ApplyRolloverCarry(sessionRaw));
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

    private void UpdateAndPublishPartial(string text, bool allowWarmSplit = true, bool allowPunctuate = true)
    {
        DisplayStabilizerSnapshot snapshot = stabilizer.Update(text);
        if (!snapshot.Changed)
        {
            return;
        }

        string committed = snapshot.Committed;
        string tail = snapshot.Tail;
        string? prefix = null;

        // P0-E punctuation-aware prefix commits: punctuate the unfrozen committed suffix BEFORE filler filtering and
        // prefix evaluation whenever CommittedWordCount grew by >= 2, or by >= 1 once dwell is reached or committed
        // text is long enough to warm-split. Punctuators only confirm a sentence end once they see the next word, so
        // the every-new-word pass lets Rule 1 split there before that next word is published (zero shrink).
        // Strictly bounded to at most one punctuator call per decoded chunk (skipped on warm-split re-seed via
        // allowPunctuate: false).
        bool dwellReached = samplesSinceCommit >= prefixCommitIntervalSamples;
        if (allowPunctuate
            && snapshot.CommittedWordCount > 0
            && (snapshot.CommittedWordCount >= lastPunctuatedWordCount + 2
                || ((dwellReached || committed.Length >= SoftSplitSentenceMinChars)
                    && snapshot.CommittedWordCount > lastPunctuatedWordCount)))
        {
            lastPunctuatedWordCount = snapshot.CommittedWordCount;
            if (TryFormatUnfrozenCommitted(sentenceStart: !midSentence))
            {
                committed = stabilizer.CommittedText;
            }
        }

        // P0-E Item 12: drop standalone fillers from committed text (never the live changing tail) BEFORE
        // translation keying so word counts and prefix commits stay consistent with displayed committed text.
        string displayCommitted = hideFillers ? StreamingCaptionText.RemoveFillers(committed) : committed;
        if (TryWarmSoftSplit(snapshot, displayCommitted, allowWarmSplit))
        {
            return;
        }

        int keyWordCount = hideFillers ? PunctuationGuard.CountWords(displayCommitted) : snapshot.CommittedWordCount;
        bool tailAttached = snapshot.TailAttached && LastTokenSurvivedFillerFilter(committed, displayCommitted);

        // Key live translation emission by (segmentId, filteredCommittedWordCount) so casing/punctuation-only
        // updates and dropped fillers never re-trigger translation.
        bool hasNewCommittedWords = keyWordCount > 0
            && (publishId != lastTranslatedSegmentId || keyWordCount > lastTranslatedWordCount);
        if (hasNewCommittedWords)
        {
            // Evaluate prefix commit cadence on stabilized, punctuated, filler-filtered committed words directly
            // (zero string allocation on non-committing partials). StreamingDisplayStabilizer already withholds
            // UnstableTailMargin (2-3) newest words in tail; only when tailAttached is true is the rightmost
            // committed word a half-formed subword stem (e.g. "pronoun" + "ciation") that must be held back from MT.
            bool trailingComplete = !tailAttached;
            prefix = prefixes.Evaluate(displayCommitted, language, dwellReached, trailingComplete);

            // For concurrent remote streaming's opening commit, if displayCommitted alone cannot yet form a clean
            // >= 3-word clause (e.g. only 1-2 words committed, or 3-4 words ending in dangling function words such as
            // "Asking questions and" or "Scaffolding is not a") while leading tail word(s) already passed
            // LocalAgreement-2 and are followed by a newer word, evaluate the combined span under the same guard.
            if (prefix is null
                && allowAgreedTailOnFirstCommit
                && prefixes.LastPrefix.Length == 0
                && trailingComplete
                && stabilizer.AgreedTailWordCount > 0)
            {
                string agreedTail = stabilizer.GetAgreedTailWords();
                if (hideFillers)
                {
                    agreedTail = StreamingCaptionText.RemoveFillers(agreedTail);
                }

                if (agreedTail.Length > 0)
                {
                    string extended = string.Concat(displayCommitted, " ", agreedTail);
                    prefix = prefixes.Evaluate(extended, language, dwellReached, trailingWordComplete: true);
                }
            }

            if (prefix is not null)
            {
                samplesSinceCommit = 0;
                lastTranslatedSegmentId = publishId;
                lastTranslatedWordCount = keyWordCount;
            }
        }

        if (displayCommitted.Length == 0 && tail.Length == 0)
        {
            return;
        }

        idUsed = true;
        lastPublishedCommittedWordCount = snapshot.CommittedWordCount;
        Raise(PartialUpdated, new PartialUpdatedEvent(publishId, displayCommitted, tail, language, prefix, tailAttached));
    }

    private bool TryWarmSoftSplit(DisplayStabilizerSnapshot snapshot, string displayCommitted, bool allowWarmSplit)
    {
        if (!allowWarmSplit
            || session is null
            || snapshot.CommittedWordCount == 0
            || displayCommitted.Length < SoftSplitSentenceMinChars
            || CountRawTokens(lastRaw) > MaxPublishedRawWords)
        {
            return false;
        }

        int splitWordCount = 0;
        bool continuation = true;

        // Rule 1: Clean zero-shrink sentence boundary (a committed word at or after the last published committed word
        // ends with '.', '?', or '!' and the resulting sentence slice has >= SoftSplitSentenceMinWords words and
        // >= SoftSplitSentenceMinChars chars). Keeping each live segment to a single sentence prevents single-sentence
        // local NMT models (Opus-MT) from emitting <eos> after the first sentence and dropping the second sentence.
        // A segment that began mid-sentence (after a hard cap or rollover) needs SoftSplitContinuationSentenceMinChars
        // instead, so a short continuation like "or starting the soup." is never published as its own final.
        int minSentenceChars = midSentence ? SoftSplitContinuationSentenceMinChars : SoftSplitSentenceMinChars;
        int minSplitCount = Math.Max(SoftSplitSentenceMinWords, lastPublishedCommittedWordCount);
        int sentenceEndWord = FindLastSentenceTerminalWordIndex(minSplitCount - 1, snapshot.CommittedWordCount);
        if (sentenceEndWord >= 0)
        {
            string candidateSlice = stabilizer.GetCommittedSlice(0, sentenceEndWord + 1);
            string candidateDisplay = hideFillers ? StreamingCaptionText.RemoveFillers(candidateSlice) : candidateSlice;
            if (candidateDisplay.Length >= minSentenceChars
                && PunctuationGuard.CountWords(candidateDisplay) >= SoftSplitSentenceMinWords)
            {
                splitWordCount = sentenceEndWord + 1;
                continuation = false;
            }
        }

        // Rule 1.5: On long run-on speech (120..200 chars without sentence punctuation), prefer splitting at a clean
        // zero-shrink clause boundary (',' or ';') before reaching the forced hard character cap so captions read
        // as coherent clauses and local MT stays inside its fast latency envelope.
        if (splitWordCount == 0 && displayCommitted.Length >= SoftSplitClauseMinChars)
        {
            int minClauseSplitCount = Math.Max(SoftSplitClauseMinWords, lastPublishedCommittedWordCount);
            int clauseEndWord = FindLastClauseBoundaryWordIndex(minClauseSplitCount - 1, snapshot.CommittedWordCount);
            if (clauseEndWord >= 0)
            {
                string candidateSlice = stabilizer.GetCommittedSlice(0, clauseEndWord + 1);
                string candidateDisplay = hideFillers ? StreamingCaptionText.RemoveFillers(candidateSlice) : candidateSlice;
                if (candidateDisplay.Length >= SoftSplitClauseMinChars
                    && PunctuationGuard.CountWords(candidateDisplay) >= SoftSplitClauseMinWords)
                {
                    splitWordCount = clauseEndWord + 1;
                    continuation = true;
                }
            }
        }

        // Rule 2: Hard segment character cap for continuous speech without pauses or sentence/clause punctuation.
        // Defer by at most one chunk (up to +30 chars) if a boundary-merged suffix is mid-glue on the last word.
        bool forcedCap = false;
        if (splitWordCount == 0
            && displayCommitted.Length >= MaxCommittedSegmentChars
            && (!snapshot.TailAttached || displayCommitted.Length >= MaxCommittedSegmentChars + 30))
        {
            splitWordCount = snapshot.CommittedWordCount;
            continuation = !PunctuationGuard.EndsWithTerminal(displayCommitted);
            forcedCap = continuation;
        }

        if (splitWordCount == 0)
        {
            return false;
        }

        int utteranceOffset = FindRawOffsetAfterPublished(lastRaw);
        if (utteranceOffset >= lastRaw.Length)
        {
            return false;
        }

        ReadOnlySpan<char> utteranceSpan = lastRaw.AsSpan(utteranceOffset);
        string rawCommittedToSplit = stabilizer.GetCommittedSlice(0, splitWordCount);
        string finalCommitted = hideFillers ? StreamingCaptionText.RemoveFillers(rawCommittedToSplit) : rawCommittedToSplit;
        int relSplitEnd;
        if (TryFindSliceStartByCoreChars(
                rawCommittedToSplit.AsSpan(),
                utteranceSpan,
                out int alignedEnd,
                out bool endedMidToken,
                out _,
                out int midTokenEnd))
        {
            if (endedMidToken)
            {
                // Never split inside a token (e.g. "artificial Intellig" | "ence").
                // If the partial trailing word has not yet been published as committed on this segment, snap back to
                // the previous clean word boundary so the entire word carries seamlessly into the next segment.
                // Otherwise (already published on this segment, or single unbreakable token), complete the whole token
                // here to preserve 0 committed-character rewrites and avoid stranding a broken suffix fragment.
                if (splitWordCount > lastPublishedCommittedWordCount && splitWordCount > 1)
                {
                    splitWordCount--;
                    rawCommittedToSplit = stabilizer.GetCommittedSlice(0, splitWordCount);
                    finalCommitted = hideFillers ? StreamingCaptionText.RemoveFillers(rawCommittedToSplit) : rawCommittedToSplit;
                    relSplitEnd = TryFindSliceStartByCoreChars(rawCommittedToSplit.AsSpan(), utteranceSpan, out int snappedEnd)
                        ? snappedEnd
                        : FindSliceStartByCoreCharCount(utteranceSpan, CountCoreChars(rawCommittedToSplit.AsSpan()));
                }
                else
                {
                    int suffixLen = midTokenEnd - alignedEnd;
                    if (suffixLen > 0 && finalCommitted.Length > 0)
                    {
                        finalCommitted = AppendTokenSuffix(finalCommitted, lastRaw, utteranceOffset + alignedEnd, suffixLen, utteranceSpan);
                    }

                    relSplitEnd = midTokenEnd;
                    while (relSplitEnd < utteranceSpan.Length && char.IsWhiteSpace(utteranceSpan[relSplitEnd]))
                    {
                        relSplitEnd++;
                    }
                }
            }
            else
            {
                relSplitEnd = alignedEnd;
            }
        }
        else
        {
            relSplitEnd = FindSliceStartByCoreCharCount(utteranceSpan, CountCoreChars(rawCommittedToSplit.AsSpan()));
        }

        string finalText = FinalizeEnding(finalCommitted, endSentence: !continuation);
        if (finalText.Length == 0)
        {
            return false;
        }

        int absoluteSplitEnd = utteranceOffset + relSplitEnd;
        if (absoluteSplitEnd <= utteranceOffset)
        {
            return false;
        }

        int trimmedEnd = Math.Min(absoluteSplitEnd, lastRaw.Length);
        while (trimmedEnd > utteranceOffset && char.IsWhiteSpace(lastRaw[trimmedEnd - 1]))
        {
            trimmedEnd--;
        }

        if (trimmedEnd <= utteranceOffset)
        {
            return false;
        }

        int id = publishId;
        TimeSpan start = utteranceStart;
        UpdatePunctuationContext(finalText);
        RecordPublishedRaw(lastRaw[..trimmedEnd]);
        idUsed = true;
        ResetUtteranceState(continuation);
        ClearFailure();
        Raise(Finalized, new FinalizedEvent(id, finalText, start, audioEnd, language, EndsSentence: !continuation, Forced: forcedCap));

        // Immediately re-seed the next warm segment with the remaining uncommitted words so there is zero display gap.
        // Carry over half the dwell interval because the remaining tail words were already spoken before the split,
        // and skip punctuation on this re-seed so decoded chunks strictly stay <= 1 punctuator call per chunk.
        string remainingRaw = ExtractRawAfterPublished(lastRaw);
        string remainingText = StreamingCaptionText.Format(remainingRaw, 0, sentenceStart: !midSentence, endSentence: false);
        if (remainingText.Length > 0)
        {
            samplesSinceCommit = prefixCommitIntervalSamples / 2;
            lastPartial = remainingText;
            UpdateAndPublishPartial(remainingText, allowWarmSplit: false, allowPunctuate: false);
        }

        return true;
    }

    private int FindLastSentenceTerminalWordIndex(int minWordIndex, int wordCount)
    {
        int start = Math.Max(0, minWordIndex);
        for (int i = wordCount - 1; i >= start; i--)
        {
            if (PunctuationGuard.EndsWithTerminal(stabilizer.GetCommittedWord(i)))
            {
                return i;
            }
        }

        return -1;
    }

    private int FindLastClauseBoundaryWordIndex(int minWordIndex, int wordCount)
    {
        int start = Math.Max(0, minWordIndex);
        for (int i = wordCount - 1; i >= start; i--)
        {
            if (EndsWithClausePunctuation(stabilizer.GetCommittedWord(i)))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool EndsWithClausePunctuation(string word)
    {
        if (string.IsNullOrEmpty(word))
        {
            return false;
        }

        int i = word.Length - 1;
        while (i >= 0 && word[i] is '"' or '\'' or ')' or ']' or '\u201D' or '\u2019')
        {
            i--;
        }

        return i >= 0 && word[i] is ',' or ';';
    }

    /// <summary>
    /// Ends the current utterance: optionally flushes the model's look-ahead, publishes every word not yet published as
    /// a final, and resets the session. A continuation keeps the sentence going under a new negative ID; otherwise the
    /// next utterance starts a sentence under the next positive ID.
    /// </summary>
    private void EndUtterance(bool flush, bool endSentence, bool continuation, bool forced = false, bool holdTrailingWord = false)
    {
        if (session is null)
        {
            ResetState(continuation: false);
            return;
        }

        string sessionRaw;
        long started = time.GetTimestamp();
        try
        {
            if (flush && samplesInSession > 0)
            {
                session.Flush();
            }

            sessionRaw = session.ReadText();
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

        string raw = NormalizeSessionRaw(ApplyRolloverCarry(sessionRaw));
        string utteranceRaw = ExtractRawAfterPublished(raw);
        string carriedToken = string.Empty;
        if (holdTrailingWord
            && forced
            && continuation
            && TrySplitTrailingUncommittedWord(utteranceRaw, stabilizer.CommittedWordCount, out string headRaw, out string trailingToken))
        {
            utteranceRaw = headRaw;
            carriedToken = trailingToken;
        }

        string text = FormatFinalUtterance(utteranceRaw, sentenceStart: !midSentence, endSentence);
        int id = publishId;
        TimeSpan start = utteranceStart;
        bool published = text.Length > 0;
        if (published)
        {
            UpdatePunctuationContext(text);
        }

        string stripWord = string.Empty;
        if (published
            && forced
            && continuation
            && carriedToken.Length == 0
            && CaptionPipeline.SameLanguage(language, "en"))
        {
            stripWord = ExtractTrailingRolloverDedupWord(utteranceRaw);
        }

        idUsed |= published;
        ResetState(continuation: published && continuation);
        if (carriedToken.Length > 0)
        {
            pendingRolloverToken = carriedToken;
        }
        else if (stripWord.Length > 0)
        {
            rolloverStripLeadingWord = stripWord;
        }

        if (published)
        {
            ClearFailure();
            Raise(Finalized, new FinalizedEvent(id, text, start, audioEnd, language, EndsSentence: endSentence, Forced: forced));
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
            RecordPublishedRaw(lastRaw);
        }

        idUsed |= published;
        ResetUtteranceState(continuation: false);
        if (published)
        {
            ClearFailure();
            Raise(Finalized, new FinalizedEvent(id, text, start, audioEnd, language, EndsSentence: true));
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
        lastSessionRaw = string.Empty;
        lastRaw = string.Empty;
        publishedRaw = string.Empty;
        publishedCoreCharCount = 0;
        pendingRolloverToken = string.Empty;
        rolloverStripLeadingWord = string.Empty;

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
        lastPublishedCommittedWordCount = 0;
        utteranceStart = audioEnd;
        midSentence = continuation;
        if (keepId)
        {
            return;
        }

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

    private int FindRawOffsetAfterPublished(string fullRaw)
    {
        if (publishedRaw.Length == 0 || string.IsNullOrEmpty(fullRaw))
        {
            return 0;
        }

        if (TryFindSliceStartByCoreChars(publishedRaw.AsSpan(), fullRaw.AsSpan(), out int sliceStart))
        {
            return sliceStart;
        }

        // Core-char prefix diverged (e.g. a beam substitution inside the already-published span):
        // advance by core-character count to the closest whole-token boundary so neither merges nor splits
        // inside the published region cause trailing new words to be dropped or re-emitted.
        return FindSliceStartByCoreCharCount(fullRaw.AsSpan(), publishedCoreCharCount);
    }

    private string ExtractRawAfterPublished(string fullRaw)
    {
        if (publishedRaw.Length == 0 || string.IsNullOrEmpty(fullRaw))
        {
            return fullRaw;
        }

        int sliceStart = FindRawOffsetAfterPublished(fullRaw);
        if (sliceStart <= 0)
        {
            return fullRaw;
        }

        return sliceStart < fullRaw.Length ? fullRaw[sliceStart..] : string.Empty;
    }

    private void RecordPublishedRaw(string fullRaw)
    {
        publishedRaw = fullRaw;
        publishedCoreCharCount = CountCoreChars(fullRaw.AsSpan());
    }

    private static bool TryFindSliceStartByCoreChars(
        ReadOnlySpan<char> published,
        ReadOnlySpan<char> full,
        out int sliceStart) =>
        TryFindSliceStartByCoreChars(published, full, out sliceStart, out _, out _, out _);

    private static bool TryFindSliceStartByCoreChars(
        ReadOnlySpan<char> published,
        ReadOnlySpan<char> full,
        out int sliceStart,
        out bool endedMidToken,
        out int midTokenStart,
        out int midTokenEnd)
    {
        sliceStart = 0;
        endedMidToken = false;
        midTokenStart = 0;
        midTokenEnd = 0;
        int pPos = 0;
        int fPos = 0;
        int fTokStart = 0;
        int fCoreEnd = 0;
        int fCur = 0;

        while (pPos < published.Length)
        {
            while (pPos < published.Length && char.IsWhiteSpace(published[pPos]))
            {
                pPos++;
            }

            if (pPos >= published.Length)
            {
                break;
            }

            int pTokStart = pPos;
            while (pPos < published.Length && !char.IsWhiteSpace(published[pPos]))
            {
                pPos++;
            }

            StreamingDisplayStabilizer.GetCoreBounds(published[pTokStart..pPos], out int pCoreRelStart, out int pCoreRelEnd);
            if (pCoreRelStart >= pCoreRelEnd)
            {
                return false;
            }

            int pCoreEnd = pTokStart + pCoreRelEnd;
            for (int pCur = pTokStart + pCoreRelStart; pCur < pCoreEnd; pCur++)
            {
                while (fCur >= fCoreEnd)
                {
                    while (fPos < full.Length && char.IsWhiteSpace(full[fPos]))
                    {
                        fPos++;
                    }

                    if (fPos >= full.Length)
                    {
                        return false;
                    }

                    fTokStart = fPos;
                    while (fPos < full.Length && !char.IsWhiteSpace(full[fPos]))
                    {
                        fPos++;
                    }

                    StreamingDisplayStabilizer.GetCoreBounds(full[fTokStart..fPos], out int fCoreRelStart, out int fCoreRelEnd);
                    if (fCoreRelStart >= fCoreRelEnd)
                    {
                        return false;
                    }

                    fCur = fTokStart + fCoreRelStart;
                    fCoreEnd = fTokStart + fCoreRelEnd;
                }

                char pChar = published[pCur];
                char fChar = full[fCur];
                if (pChar != fChar && char.ToUpperInvariant(pChar) != char.ToUpperInvariant(fChar))
                {
                    return false;
                }

                fCur++;
            }
        }

        // If alignment stopped mid-token (boundary merge such as "BUZZ" -> "BUZZWORD NEXT"),
        // slice directly from the first unmatched core character inside that token and report the token bounds
        // so warm splits can snap to a clean word boundary instead of splitting mid-word.
        if (fCur < fCoreEnd)
        {
            sliceStart = fCur;
            endedMidToken = true;
            midTokenStart = fTokStart;
            midTokenEnd = fPos;
            return true;
        }

        while (fPos < full.Length && char.IsWhiteSpace(full[fPos]))
        {
            fPos++;
        }

        sliceStart = fPos;
        return true;
    }

    private string NormalizeSessionRaw(string raw) =>
        CaptionPipeline.SameLanguage(language, "en")
            ? StreamingCaptionText.NormalizeEnglishStreamingHypothesis(raw)
            : raw;

    private static string ExtractTrailingRolloverDedupWord(string utteranceRaw)
    {
        ReadOnlySpan<char> span = utteranceRaw.AsSpan().TrimEnd();
        if (span.IsEmpty)
        {
            return string.Empty;
        }

        int start = span.Length;
        while (start > 0 && !char.IsWhiteSpace(span[start - 1]))
        {
            start--;
        }

        ReadOnlySpan<char> lastToken = span[start..];
        StreamingDisplayStabilizer.GetCoreBounds(lastToken, out int coreStart, out int coreEnd);
        ReadOnlySpan<char> core = lastToken[coreStart..coreEnd];
        if (core.IsEmpty)
        {
            return string.Empty;
        }

        for (int i = 0; i < core.Length; i++)
        {
            if (!char.IsAsciiLetter(core[i]) && core[i] is not ('\'' or '\u2019'))
            {
                return string.Empty;
            }
        }

        return core.ToString();
    }

    private string ApplyRolloverCarry(string sessionRaw)
    {
        if (pendingRolloverToken.Length == 0)
        {
            if (rolloverStripLeadingWord.Length == 0 || string.IsNullOrWhiteSpace(sessionRaw))
            {
                return sessionRaw;
            }

            ReadOnlySpan<char> rawSpan = sessionRaw.AsSpan();
            int leadStart = 0;
            while (leadStart < rawSpan.Length && char.IsWhiteSpace(rawSpan[leadStart]))
            {
                leadStart++;
            }

            int leadEnd = leadStart;
            while (leadEnd < rawSpan.Length && !char.IsWhiteSpace(rawSpan[leadEnd]))
            {
                leadEnd++;
            }

            if (leadEnd > leadStart)
            {
                ReadOnlySpan<char> leadToken = rawSpan[leadStart..leadEnd];
                StreamingDisplayStabilizer.GetCoreBounds(leadToken, out int leadCoreStart, out int leadCoreEnd);
                ReadOnlySpan<char> leadCore = leadToken[leadCoreStart..leadCoreEnd];
                if (!leadCore.IsEmpty && leadCore.Equals(rolloverStripLeadingWord.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    int next = leadEnd;
                    while (next < rawSpan.Length && char.IsWhiteSpace(rawSpan[next]))
                    {
                        next++;
                    }

                    return next < rawSpan.Length ? sessionRaw[next..] : string.Empty;
                }
            }

            return sessionRaw;
        }

        ReadOnlySpan<char> span = sessionRaw.AsSpan();
        int firstStart = 0;
        while (firstStart < span.Length && char.IsWhiteSpace(span[firstStart]))
        {
            firstStart++;
        }

        if (firstStart >= span.Length)
        {
            return pendingRolloverToken;
        }

        int firstEnd = firstStart;
        while (firstEnd < span.Length && !char.IsWhiteSpace(span[firstEnd]))
        {
            firstEnd++;
        }

        int secondStart = firstEnd;
        while (secondStart < span.Length && char.IsWhiteSpace(span[secondStart]))
        {
            secondStart++;
        }

        int secondEnd = secondStart;
        while (secondEnd < span.Length && !char.IsWhiteSpace(span[secondEnd]))
        {
            secondEnd++;
        }

        ReadOnlySpan<char> pendingSpan = pendingRolloverToken.AsSpan();
        StreamingDisplayStabilizer.GetCoreBounds(pendingSpan, out int pCoreStart, out int pCoreEnd);
        ReadOnlySpan<char> pendingCore = pendingSpan[pCoreStart..pCoreEnd];

        ReadOnlySpan<char> firstToken = span[firstStart..firstEnd];
        StreamingDisplayStabilizer.GetCoreBounds(firstToken, out int fCoreStart, out int fCoreEnd);
        ReadOnlySpan<char> firstCore = firstToken[fCoreStart..fCoreEnd];

        if (!pendingCore.IsEmpty && firstCore.Equals(pendingCore, StringComparison.OrdinalIgnoreCase))
        {
            // Fresh session re-heard the whole carried word ("TODAY" + "TODAY AND THAT'S"): keep it once.
            return firstStart == 0 ? sessionRaw : sessionRaw[firstStart..];
        }

        if (secondEnd > secondStart && pendingCore.Length >= 3 && firstCore.Length >= 2)
        {
            ReadOnlySpan<char> secondToken = span[secondStart..secondEnd];
            StreamingDisplayStabilizer.GetCoreBounds(secondToken, out int sCoreStart, out int sCoreEnd);
            ReadOnlySpan<char> secondCore = secondToken[sCoreStart..sCoreEnd];
            if (secondCore.Length == pendingCore.Length + firstCore.Length
                && secondCore.StartsWith(pendingCore, StringComparison.OrdinalIgnoreCase)
                && secondCore.EndsWith(firstCore, StringComparison.OrdinalIgnoreCase))
            {
                // Rollover cut a word in half (e.g. "INTELLIG" + "ENCE") and the fresh session emitted both the broken
                // tail and the recovered whole word ("ENCE INTELLIGENCE"): keep only the whole word once.
                return sessionRaw[secondStart..];
            }
        }

        if (pendingCore.Length >= 5
            && firstCore.Length > pendingCore.Length
            && firstCore.StartsWith(pendingCore, StringComparison.OrdinalIgnoreCase)
            && IsNonStandaloneSuffix(firstCore[pendingCore.Length..]))
        {
            // Fresh session recovered the complete word on its own ("INTELLIG" -> "INTELLIGENCE"): drop partial prefix.
            return firstStart == 0 ? sessionRaw : sessionRaw[firstStart..];
        }

        if (TryResumeAfterCarryJunk(sessionRaw, firstEnd, pendingSpan, pendingCore, firstToken, firstCore) is { } resumed)
        {
            return resumed;
        }

        if (pendingCore.Length >= 2 && IsNonStandaloneSuffix(firstCore))
        {
            // Fresh session emitted only the trailing syllable ("INTELLIG" + "ENCE"): glue cleanly into one word.
            return string.Concat(pendingSpan, span[firstStart..]);
        }

        return string.Concat(pendingSpan, " ", span[firstStart..]);
    }

    /// <summary>
    /// After a rollover cut a word ("INTELLIG"), the fresh session may emit its broken tail and then revise its opening
    /// ("ENCE INTELL", "ENCE AND INTELLIGENCE BECAUSE"). Resumes from the recovered whole word when it follows at most
    /// <see cref="MaxCarryJunkTokens"/> short junk tokens, and drops a partial re-emission of the glued word, so the
    /// mapped text stays prefix-stable and words the stabilizer already committed are never repeated. Returns
    /// <see langword="null"/> when no such recovery applies (no allocation).
    /// </summary>
    private static string? TryResumeAfterCarryJunk(
        string sessionRaw,
        int firstEnd,
        ReadOnlySpan<char> pendingSpan,
        ReadOnlySpan<char> pendingCore,
        ReadOnlySpan<char> firstToken,
        ReadOnlySpan<char> firstCore)
    {
        if (pendingCore.Length < 4 || firstCore.Length > MaxCarryJunkChars)
        {
            return null;
        }

        ReadOnlySpan<char> span = sessionRaw.AsSpan();
        int pos = firstEnd;
        for (int t = 1; t <= MaxCarryJunkTokens; t++)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                return null;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            ReadOnlySpan<char> token = span[start..pos];
            StreamingDisplayStabilizer.GetCoreBounds(token, out int coreStart, out int coreEnd);
            ReadOnlySpan<char> core = token[coreStart..coreEnd];

            // The recovered whole word, whose remainder is the broken tail ("INTELLIG" -> "INTELLIGENCE").
            if (core.Length > pendingCore.Length
                && core.StartsWith(pendingCore, StringComparison.OrdinalIgnoreCase)
                && IsNonStandaloneSuffix(core[pendingCore.Length..]))
            {
                return sessionRaw[start..];
            }

            // A partial re-emission right after the tail ("ENCE INTELL"): keep the glued word once.
            if (t == 1 && IsNonStandaloneSuffix(firstCore) && core.Length >= 3 && IsPrefixOfGlued(core, pendingCore, firstCore))
            {
                int rest = pos;
                while (rest < span.Length && char.IsWhiteSpace(span[rest]))
                {
                    rest++;
                }

                return rest >= span.Length
                    ? string.Concat(pendingSpan, firstToken)
                    : string.Concat(pendingSpan, firstToken, " ", span[rest..]);
            }

            if (core.Length > MaxCarryJunkChars)
            {
                return null;
            }
        }

        return null;
    }

    private static bool IsPrefixOfGlued(ReadOnlySpan<char> core, ReadOnlySpan<char> pendingCore, ReadOnlySpan<char> tailCore) =>
        core.Length <= pendingCore.Length
            ? pendingCore.StartsWith(core, StringComparison.OrdinalIgnoreCase)
            : core.Length < pendingCore.Length + tailCore.Length
                && core.StartsWith(pendingCore, StringComparison.OrdinalIgnoreCase)
                && tailCore.StartsWith(core[pendingCore.Length..], StringComparison.OrdinalIgnoreCase);

    private static bool TrySplitTrailingUncommittedWord(
        string utteranceRaw,
        int committedWordCount,
        out string headRaw,
        out string trailingToken)
    {
        headRaw = string.Empty;
        trailingToken = string.Empty;
        if (string.IsNullOrWhiteSpace(utteranceRaw))
        {
            return false;
        }

        ReadOnlySpan<char> span = utteranceRaw.AsSpan().TrimEnd();
        int totalWords = 0;
        int lastWordStart = -1;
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

            lastWordStart = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            totalWords++;
        }

        // Only hold back the trailing word if it is strictly beyond already-committed words (0 committed rewrites)
        // and leaves at least one word in the finalized segment.
        if (totalWords < 2 || totalWords <= committedWordCount || lastWordStart <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> lastWord = span[lastWordStart..];
        if (!lastWord.IsEmpty && lastWord[^1] is '.' or '?' or '!')
        {
            return false;
        }

        int headEnd = lastWordStart;
        while (headEnd > 0 && char.IsWhiteSpace(span[headEnd - 1]))
        {
            headEnd--;
        }

        if (headEnd <= 0)
        {
            return false;
        }

        headRaw = span[..headEnd].ToString();
        trailingToken = lastWord.ToString();
        return true;
    }

    private static string AppendTokenSuffix(
        string committed,
        string rawSource,
        int suffixStart,
        int suffixLength,
        ReadOnlySpan<char> utteranceSpan)
    {
        bool lowerSuffix = !HasAnyLowerCase(utteranceSpan);
        return string.Create(committed.Length + suffixLength, (committed, rawSource, suffixStart, suffixLength, lowerSuffix), static (dst, state) =>
        {
            state.committed.AsSpan().CopyTo(dst);
            ReadOnlySpan<char> suffix = state.rawSource.AsSpan(state.suffixStart, state.suffixLength);
            if (state.lowerSuffix)
            {
                for (int i = 0; i < suffix.Length; i++)
                {
                    dst[state.committed.Length + i] = char.ToLowerInvariant(suffix[i]);
                }
            }
            else
            {
                suffix.CopyTo(dst[state.committed.Length..]);
            }
        });
    }

    private static bool HasAnyLowerCase(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (char.IsLower(span[i]))
            {
                return true;
            }
        }

        return false;
    }

    // A fresh session may put at most this many short tokens before the word a rollover cut ("ENCE AND INTELLIGENCE").
    private const int MaxCarryJunkTokens = 2;
    private const int MaxCarryJunkChars = 4;

    private static readonly string[] NonStandaloneSuffixes =
    [
        "ence", "ences", "ance", "ances", "tion", "tions", "sion", "sions",
        "ation", "ations", "ition", "itions", "ution", "utions",
        "ment", "ments", "ness", "nesses", "ity", "ities", "ible", "ibly",
        "ical", "ically", "ology", "ologies", "ized", "izing", "ised", "ising",
        "ative", "atively", "ously", "fully", "lessly", "ture", "tures",
        "eous", "ious", "uous", "ual", "ually", "ial", "ially",
        "ing", "ings", "ingly", "ified", "ifying",
    ];

    private static bool IsNonStandaloneSuffix(ReadOnlySpan<char> core)
    {
        if (core.Length < 3)
        {
            return false;
        }

        for (int i = 0; i < NonStandaloneSuffixes.Length; i++)
        {
            if (core.Equals(NonStandaloneSuffixes[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int FindSliceStartByCoreCharCount(ReadOnlySpan<char> full, int targetCoreChars)
    {
        if (targetCoreChars <= 0)
        {
            int start = 0;
            while (start < full.Length && char.IsWhiteSpace(full[start]))
            {
                start++;
            }

            return start;
        }

        int pos = 0;
        int cumulative = 0;
        while (pos < full.Length)
        {
            while (pos < full.Length && char.IsWhiteSpace(full[pos]))
            {
                pos++;
            }

            if (pos >= full.Length)
            {
                return full.Length;
            }

            int tokStart = pos;
            while (pos < full.Length && !char.IsWhiteSpace(full[pos]))
            {
                pos++;
            }

            StreamingDisplayStabilizer.GetCoreBounds(full[tokStart..pos], out int coreStart, out int coreEnd);
            int nextCumulative = cumulative + (coreEnd - coreStart);

            // Stop before this token if taking it overshoots targetCoreChars further than stopping now.
            if (cumulative > 0 && Math.Abs(nextCumulative - targetCoreChars) > Math.Abs(targetCoreChars - cumulative))
            {
                return tokStart;
            }

            cumulative = nextCumulative;
            if (cumulative >= targetCoreChars)
            {
                while (pos < full.Length && char.IsWhiteSpace(full[pos]))
                {
                    pos++;
                }

                return pos;
            }
        }

        return full.Length;
    }

    private static int CountCoreChars(ReadOnlySpan<char> text)
    {
        int total = 0;
        int pos = 0;
        while (pos < text.Length)
        {
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            {
                pos++;
            }

            if (pos >= text.Length)
            {
                break;
            }

            int tokStart = pos;
            while (pos < text.Length && !char.IsWhiteSpace(text[pos]))
            {
                pos++;
            }

            StreamingDisplayStabilizer.GetCoreBounds(text[tokStart..pos], out int coreStart, out int coreEnd);
            total += coreEnd - coreStart;
        }

        return total;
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

            double chunkMs = ticks * 1_000.0 / TimeSpan.TicksPerSecond;
            long audioTicks = SampleTime(samples).Ticks;
            double chunkRtf = audioTicks > 0 ? (double)ticks / audioTicks : 0;
            sessionChunkMsHistogram.Add(chunkMs);
            sessionRtfHistogram.Add(chunkRtf);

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

    /// <summary>Returns false when filler removal dropped the final committed word so a glued tail suffix must not attach to the preceding word.</summary>
    private static bool LastTokenSurvivedFillerFilter(string original, string filtered)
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

    /// <summary>
    /// Fixed-size, zero-allocation piecewise-linear histogram for whole-session percentile reporting across multi-hour
    /// runs. Each instance holds a single <c>int[701]</c> array (2,804 bytes) plus exact <see cref="Max"/> and
    /// <see cref="Count"/>; never allocates after construction.
    /// </summary>
    private sealed class FixedHistogram
    {
        private const int TotalBins = 701;
        private readonly int[] bins = new int[TotalBins];
        private readonly double tier1Limit;
        private readonly double tier1Step;
        private readonly int tier1Bins;
        private readonly double tier2Limit;
        private readonly double tier2Step;
        private readonly int tier2Bins;
        private readonly double tier3Step;
        private readonly int tier3Bins;
        private long count;
        private double max;

        private FixedHistogram(
            double tier1Limit, double tier1Step, int tier1Bins,
            double tier2Limit, double tier2Step, int tier2Bins,
            double tier3Step, int tier3Bins)
        {
            this.tier1Limit = tier1Limit;
            this.tier1Step = tier1Step;
            this.tier1Bins = tier1Bins;
            this.tier2Limit = tier2Limit;
            this.tier2Step = tier2Step;
            this.tier2Bins = tier2Bins;
            this.tier3Step = tier3Step;
            this.tier3Bins = tier3Bins;
        }

        public double Max => max;

        /// <summary>
        /// Chunk decode duration in ms: 0..250 ms at 0.5 ms (500 bins), 250..1,000 ms at 5 ms (150 bins),
        /// 1,000..3,500 ms at 50 ms (50 bins), &gt;= 3,500 ms overflow (1 bin).
        /// </summary>
        public static FixedHistogram CreateChunkMs() => new(
            tier1Limit: 250.0, tier1Step: 0.5, tier1Bins: 500,
            tier2Limit: 1_000.0, tier2Step: 5.0, tier2Bins: 150,
            tier3Step: 50.0, tier3Bins: 50);

        /// <summary>
        /// Chunk RTF (decode/audio): 0..1.0 at 0.002 (500 bins), 1.0..5.0 at 0.02 (200 bins), &gt;= 5.0 overflow (1 bin).
        /// </summary>
        public static FixedHistogram CreateRtf() => new(
            tier1Limit: 1.0, tier1Step: 0.002, tier1Bins: 500,
            tier2Limit: 5.0, tier2Step: 0.02, tier2Bins: 200,
            tier3Step: 1.0, tier3Bins: 0);

        public void Add(double value)
        {
            if (double.IsNaN(value) || value < 0)
            {
                value = 0;
            }

            count++;
            if (value > max)
            {
                max = value;
            }

            bins[BinIndex(value)]++;
        }

        public double Quantile(double q)
        {
            if (count == 0)
            {
                return 0;
            }

            long target = Math.Max(1, (long)Math.Ceiling(count * q));
            long acc = 0;
            for (int i = 0; i < bins.Length; i++)
            {
                acc += bins[i];
                if (acc >= target)
                {
                    return Math.Min(BinUpperBound(i), max);
                }
            }

            return max;
        }

        private int BinIndex(double value)
        {
            if (value < tier1Limit)
            {
                return Math.Clamp((int)(value / tier1Step), 0, tier1Bins - 1);
            }

            if (value < tier2Limit)
            {
                return tier1Bins + Math.Clamp((int)((value - tier1Limit) / tier2Step), 0, tier2Bins - 1);
            }

            if (tier3Bins > 0)
            {
                double tier3Limit = tier2Limit + tier3Bins * tier3Step;
                if (value < tier3Limit)
                {
                    return tier1Bins + tier2Bins + Math.Clamp((int)((value - tier2Limit) / tier3Step), 0, tier3Bins - 1);
                }
            }

            return TotalBins - 1;
        }

        private double BinUpperBound(int index)
        {
            if (index < tier1Bins)
            {
                return (index + 1) * tier1Step;
            }

            int idx2 = index - tier1Bins;
            if (idx2 < tier2Bins)
            {
                return tier1Limit + (idx2 + 1) * tier2Step;
            }

            int idx3 = idx2 - tier2Bins;
            if (idx3 < tier3Bins)
            {
                return tier2Limit + (idx3 + 1) * tier3Step;
            }

            return max;
        }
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
