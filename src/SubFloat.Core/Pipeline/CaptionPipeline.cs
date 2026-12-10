using System.Globalization;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.History;
using SubFloat.Core.Metrics;
using SubFloat.Core.Text;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Runs captions end to end: audio source → resampler → segmenter → caption engine → presenter, with translation and
/// history, and publishes the SPEC §5.3 state stream.
/// </summary>
/// <remarks>
/// <para>
/// Lifecycle calls are serialised and idempotent: <see cref="StartAsync"/> while running or paused, and
/// <see cref="StopAsync"/>, <see cref="PauseAsync"/> or <see cref="ResumeAsync"/> in the wrong state, do nothing.
/// Each start, resume, source swap or recognition-option change begins a new run with a fresh segmenter, caption engine,
/// translation scheduler and latency window. Stopping a run awaits its capture and processing loops and its scheduler,
/// but never a provider call that ignores cancellation: such calls are abandoned, cannot publish, and are reported by
/// <see cref="WhenProviderCallsDrained"/>. Decodes from all runs are serialised and translator calls are capped at the
/// scheduler's slot count, so abandoned calls never pile up. The caller owns the sources, transcriber, translators
/// and history store; the pipeline owns <see cref="Presenter"/>.
/// </para>
/// <para>
/// A transcriber that also implements <see cref="IStreamingRecognizer"/> captions runs in its language with a
/// <see cref="StreamingCaptionEngine"/>: each chunk is decoded once on the run's processing loop, so no growing window
/// is ever decoded again, and the run's native session is closed before its loops are reported stopped. Runs in other
/// languages (including auto-detect) use the growing-window engine over the same transcriber. Either way every audio
/// frame reaches the engine, which decides where utterances end; the energy segmenter only drives the
/// Listening/Silence state and latency onsets, so speech over music is never withheld. Translation follows the stable
/// prefixes the engine commits (<see cref="PartialUpdatedEvent.CommittedPrefix"/>) as well as its finals. An
/// auto-detect run reports the language it identified once in <see cref="CaptionPipelineState.DetectedLanguage"/>.
/// </para>
/// <para>
/// Presenter updates, history writes and <see cref="StateChanged"/> all run on one notification worker, outside any lock.
/// A handler may call any lifecycle method, including blocking on it: a call made on the worker does not wait for the
/// worker, and its effect is applied right after the handler returns.
/// </para>
/// <para>
/// Bounds: the audio queue holds <see cref="AudioQueueCapacity"/> 20 ms frames (2 s) and drops the oldest when full;
/// the frame pool never exceeds that plus two frames (about 130 KiB). The notification queue holds
/// <see cref="NoticeCapacity"/> caption notices; when a slow subscriber lets it fill, superseded updates (partials,
/// partial translations, speech edges) are shed first, and finals, final translation outcomes and engine states are
/// discarded only when the whole queue holds them. Every discarded notice is counted in
/// <see cref="CaptionPipelineMetrics.DroppedNotices"/>. Lifecycle notices (one per call) and the first terminal
/// source notice of each run (end or failure) are never discarded, so a run can never end unreported. A discarded
/// speech edge only delays the Listening/Silence state until the run's next notice. History goes to disk, not memory.
/// Abandoned provider calls are capped by the provider gates (one decode, at most two
/// translations), so the list behind <see cref="WhenProviderCallsDrained"/> stays a few entries long. Engine, scheduler,
/// presenter and latency tracker keep their own documented bounds. The pipeline creates no timers; while stopped or
/// paused no loop, worker or component timer runs, and the run's engine buffers, segmenter and translation cache are
/// released. Latency statistics restart with each run because its segmenter restarts segment IDs.
/// </para>
/// </remarks>
public sealed class CaptionPipeline : IAsyncDisposable
{
    public const int AudioQueueCapacity = AudioPath.DefaultCapacity;
    public const int NoticeCapacity = 256;

    private const int OnsetSlots = 16;
    private static readonly TimeSpan MaxOnsetAge = TimeSpan.FromSeconds(10);
    private const long FrameTicks = TimeSpan.TicksPerSecond * AudioFormat.CaptionFrameSize / AudioFormat.CaptionSampleRate;

    private readonly TimeProvider time;
    private readonly long origin;
    private readonly HistoryStore? history;
    private readonly ProviderCalls calls = new();
    private readonly SerialTranscriber transcriber;
    private readonly IStreamingRecognizer? streaming;
    private readonly Func<IOnlinePunctuator?>? punctuatorFactory;
    private readonly GatedTranslator? localTranslator;
    private readonly GatedTranslator? remoteTranslator;
    private readonly AudioFramePool frames = new(AudioQueueCapacity + 2);
    private readonly LatencyTracker latency;
    private readonly SessionSummaryTracker sessionSummary = new();
    private readonly TranscriptDumpWriter? transcriptDump;

    // Lifecycle state, changed only while holding the lifecycle semaphore.
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private Phase phase;
    private bool disposed;
    private Task? disposal;
    private IAudioSource? source;
    private Session? session;
    private volatile CaptionPipelineOptions options;
    private int runningLoops;

    private readonly Lock metricsGate = new();
    private Run? run;
    private long retiredProcessed;
    private long retiredDropped;
    private long retiredDroppedFinals;
    private CaptionDecodeStats retiredDecodes;
    private TranslationSchedulerMetrics retiredTranslations;
    private long translationFailures;

    private readonly Lock drainGate = new();
    private readonly List<Task> drains = [];

    private readonly Lock noticeGate = new();
    private readonly NoticeQueue<Notice> notices = new(NoticeCapacity);
    private long droppedNotices;
    private long emittedFinals;
    private bool pumping;
    private int pumpThread;

    // Owned by the notification worker.
    private Run? activeRun;
    private Session? activeSession;
    private Phase shownPhase;
    private bool speech;
    private bool slow;
    private bool sourceEnded;
    private CaptionPipelineError error;
    private TranslationUnavailableReason? translationIssue;
    private string? detectedLanguage;
    private int lastSegment;
    private bool presenterDisposed;
    private volatile CaptionPipelineState state = new(CaptionPipelineStatus.Stopped);

    public CaptionPipeline(
        ITranscriber transcriber,
        TimeProvider timeProvider,
        CaptionPipelineOptions? options = null,
        ITranslator? localTranslator = null,
        ITranslator? remoteTranslator = null,
        HistoryStore? history = null,
        Func<IOnlinePunctuator?>? punctuatorFactory = null,
        TranscriptDumpWriter? transcriptDump = null)
    {
        ArgumentNullException.ThrowIfNull(transcriber);
        ArgumentNullException.ThrowIfNull(timeProvider);
        options ??= new CaptionPipelineOptions();
        options.Validate();

        time = timeProvider;
        origin = timeProvider.GetTimestamp();
        this.options = options;
        this.history = history;
        this.transcriptDump = transcriptDump;
        this.transcriber = new SerialTranscriber(transcriber, calls);
        streaming = transcriber as IStreamingRecognizer;
        this.punctuatorFactory = punctuatorFactory;
        this.localTranslator = localTranslator is null ? null : new GatedTranslator(localTranslator, calls);
        this.remoteTranslator = remoteTranslator is null ? null : new GatedTranslator(remoteTranslator, calls);
        latency = new LatencyTracker(timeProvider);
        Presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = options.Mode,
                CellsPerLine = options.CellsPerLine,
                TargetLanguage = options.TargetLanguage,
            },
            timeProvider);
        Presenter.SetStatus(CaptionOverlayStatus.Hidden);
    }

    /// <summary>Raised on the notification worker whenever <see cref="State"/> changes, in order.</summary>
    public event Action<CaptionPipelineState>? StateChanged;

    public CaptionPresenter Presenter { get; }

    public CaptionPipelineState State => state;

    public CaptionPipelineOptions Options => options;

    internal int RunningLoops => Volatile.Read(ref runningLoops);

    internal int AudioBuffersCreated => frames.Created;

    /// <summary>Finals the engines of all runs emitted (for tests).</summary>
    internal long EmittedFinals => Interlocked.Read(ref emittedFinals);

    internal Action? BeforeApplyNotice { get; set; }

    /// <summary>Starts a session on <paramref name="source"/>; <paramref name="title"/> labels its history.</summary>
    public Task StartAsync(IAudioSource source, string? title = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ChangeAsync(() => StartLocked(source, title), rejectWhenDisposed: true);
    }

    /// <summary>Stops the session, clears the captions and closes its history.</summary>
    public Task StopAsync() => ChangeAsync(StopLockedAsync, rejectWhenDisposed: false);

    /// <summary>Stops reading and decoding, clears the captions and keeps the session for <see cref="ResumeAsync"/>.</summary>
    public Task PauseAsync() => ChangeAsync(PauseLockedAsync, rejectWhenDisposed: false);

    public Task ResumeAsync() => ChangeAsync(ResumeLocked, rejectWhenDisposed: true);

    /// <summary>Replaces the source of a running or paused session; frames from the old source are never shown.</summary>
    public Task SwapSourceAsync(IAudioSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ChangeAsync(() => SwapLockedAsync(source), rejectWhenDisposed: true);
    }

    /// <summary>
    /// Applies new options. Mode, width and target language update the presenter in place; a change of languages,
    /// endpoint silence, translator or glossary restarts a running session on the same source.
    /// </summary>
    public Task ApplyOptionsAsync(CaptionPipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return ChangeAsync(() => ApplyLockedAsync(options), rejectWhenDisposed: true);
    }

    internal int PendingTranslationFinalCount
    {
        get
        {
            lock (metricsGate)
            {
                return run?.Scheduler?.PendingFinalCount ?? 0;
            }
        }
    }

    public CaptionPipelineMetrics GetMetrics()
    {
        long processed;
        long dropped;
        long droppedFinals;
        CaptionDecodeStats decodes;
        TranslationSchedulerMetrics translations;
        lock (metricsGate)
        {
            processed = retiredProcessed + (run?.Path.Processed ?? 0);
            dropped = retiredDropped + (run?.Path.Dropped ?? 0);
            droppedFinals = retiredDroppedFinals + (run?.Engine.DroppedFinalCount ?? 0);
            decodes = run is null ? retiredDecodes : retiredDecodes + run.Engine.DecodeStats;
            translations = retiredTranslations + (run?.Scheduler?.GetMetrics() ?? default);
        }

        return new CaptionPipelineMetrics(latency.GetSnapshot(), processed, dropped, droppedFinals,
            Interlocked.Read(ref droppedNotices), decodes, Interlocked.Read(ref translationFailures),
            translations.DroppedStaleChunks, translations.MergedStaleChunks,
            translations.DroppedRefinements, translations.CompletedRefinements,
            translations.CompletedPrefixes, translations.CompletedFinals,
            sessionSummary.GetSnapshot());
    }

    /// <summary>
    /// Completes once every transcriber and translator call started by any run has returned. Await it before
    /// unloading a model. It never faults and does not complete while a provider call never returns.
    /// </summary>
    public Task WhenProviderCallsDrained()
    {
        Task[] pending;
        lock (drainGate)
        {
            drains.RemoveAll(static task => task.IsCompleted);
            pending = [.. drains, calls.WhenDrained()];
        }

        // Observe any fault so the returned task only reports completion.
        return Task.WhenAll(pending).ContinueWith(static all => _ = all.Exception, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Stops the session and disposes <see cref="Presenter"/>. Every call, including concurrent and repeated ones,
    /// returns after disposal has completed, except a call made on the notification worker, which cannot wait for it.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        bool onWorker = OnNotificationWorker();
        Task? done;
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!disposed)
            {
                disposed = true;
                await RetireRunAsync().ConfigureAwait(false);
                disposal = Post(new Transition
                {
                    Phase = Phase.Stopped,
                    Fresh = true,
                    EndSession = session is not null,
                    Dispose = true,
                }).Done.Task;
                phase = Phase.Stopped;
                session = null;
                source = null;
            }

            done = disposal;
        }
        finally
        {
            lifecycle.Release();
        }

        if (!onWorker && done is not null)
        {
            await done.ConfigureAwait(false);
        }
    }

    /// <summary>Completes once every notice queued before the call has been applied.</summary>
    internal Task WhenNoticesAppliedAsync() => Post(new Transition()).Done.Task;

    private async Task ChangeAsync(Func<ValueTask<Transition?>> change, bool rejectWhenDisposed)
    {
        bool onWorker = OnNotificationWorker();
        Transition? transition;
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                ObjectDisposedException.ThrowIf(rejectWhenDisposed, this);
                return;
            }

            transition = await change().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }

        // A call made by a handler on the notification worker cannot wait for that worker.
        if (transition is not null && !onWorker)
        {
            await transition.Done.Task.ConfigureAwait(false);
        }
    }

    private bool OnNotificationWorker() => Volatile.Read(ref pumpThread) == Environment.CurrentManagedThreadId;

    private ValueTask<Transition?> StartLocked(IAudioSource newSource, string? title)
    {
        if (phase != Phase.Stopped)
        {
            return ValueTask.FromResult<Transition?>(null);
        }

        session = new Session(title, time.GetTimestamp());
        source = newSource;
        phase = Phase.Running;
        return ValueTask.FromResult<Transition?>(BeginRun(new Transition { Begin = session }));
    }

    private async ValueTask<Transition?> StopLockedAsync()
    {
        if (phase == Phase.Stopped)
        {
            return null;
        }

        await RetireRunAsync().ConfigureAwait(false);
        phase = Phase.Stopped;
        session = null;
        source = null;
        return Post(new Transition { Phase = Phase.Stopped, Fresh = true, EndSession = true });
    }

    private async ValueTask<Transition?> PauseLockedAsync()
    {
        if (phase != Phase.Running)
        {
            return null;
        }

        await RetireRunAsync().ConfigureAwait(false);
        phase = Phase.Paused;
        return Post(new Transition { Phase = Phase.Paused, Fresh = true });
    }

    private ValueTask<Transition?> ResumeLocked()
    {
        if (phase != Phase.Paused)
        {
            return ValueTask.FromResult<Transition?>(null);
        }

        phase = Phase.Running;
        return ValueTask.FromResult<Transition?>(BeginRun(new Transition()));
    }

    private async ValueTask<Transition?> SwapLockedAsync(IAudioSource newSource)
    {
        if (phase == Phase.Stopped)
        {
            return null;
        }

        source = newSource;
        if (phase == Phase.Paused)
        {
            return null;
        }

        await RetireRunAsync().ConfigureAwait(false);
        return BeginRun(new Transition());
    }

    private async ValueTask<Transition?> ApplyLockedAsync(CaptionPipelineOptions next)
    {
        var previous = options;
        options = next;
        if (phase == Phase.Running && previous.RecognitionDiffers(next))
        {
            await RetireRunAsync().ConfigureAwait(false);
            return BeginRun(new Transition { Options = next });
        }

        return Post(new Transition { Options = next });
    }

    /// <summary>Creates a run on the current source, announces it, then starts it so its notices follow the announcement.</summary>
    private Transition BeginRun(Transition transition)
    {
        if (!StartHistory(session!, out var writer))
        {
            transition.InitialError = CaptionPipelineError.HistoryFailed;
        }

        transition.Writer = writer;
        var next = CreateRun(source!, session!);
        lock (metricsGate)
        {
            run = next;
        }

        transition.Phase = Phase.Running;
        transition.Run = next;
        transition.Fresh = true;
        Post(transition);

        next.Engine.Start();
        Interlocked.Add(ref runningLoops, 2);
        next.Capture = Task.Run(() => CaptureAsync(next));
        next.Processing = Task.Run(() => ProcessAsync(next));
        return transition;
    }

    /// <summary>
    /// Opens the session's history file unless it is already open. Every new run retries a failed start, so history
    /// is never silently off: until a start succeeds, each run begins in <see cref="CaptionPipelineError.HistoryFailed"/>.
    /// </summary>
    private bool StartHistory(Session owner, out HistorySessionWriter? writer)
    {
        writer = null;
        if (history is null || owner.HistoryStarted)
        {
            return true;
        }

        try
        {
            writer = history.StartSession(owner.Title, options.SourceLanguage, options.TargetLanguage);
            owner.HistoryStarted = true;
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private Run CreateRun(IAudioSource audio, Session owner)
    {
        var settings = options;
        var vad = new VadOptions { EndSilenceMs = settings.VadEndSilenceMs };

        // The segmenter only reports whether someone is speaking (the status pill and latency onsets): every frame
        // reaches the engine whatever it decides, so its chunks are never consumed.
        var segmenter = new SpeechSegmenter(vad);
        ICaptionRunEngine engine;
        AutoLanguageTranscriber? detector = null;
        if (streaming is not null && SameLanguage(streaming.Language, settings.SourceLanguage))
        {
            IOnlinePunctuator? punctuator = null;
            if (punctuatorFactory is not null)
            {
                try
                {
                    punctuator = punctuatorFactory();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    punctuator = null;
                }
            }

            bool localTranslation = settings.Translator == TranslatorKind.Local;
            engine = new StreamingCaptionEngine(
                streaming,
                time,
                punctuator,
                settings.Glossary,
                ownsPunctuator: punctuator is not null,
                hideFillers: settings.HideFillers,
                prefixWordCadenceUnits: localTranslation
                    ? SimultaneousPrefixPolicy.LocalWordCadenceUnits
                    : SimultaneousPrefixPolicy.WordCadenceUnits,
                prefixSubsequentDwellMinUnits: localTranslation
                    ? SimultaneousPrefixPolicy.LocalSubsequentDwellMinUnits
                    : PrefixCommitTracker.MinNewWords,
                prefixCommitIntervalSamples: localTranslation
                    ? StreamingCaptionEngine.PrefixCommitIntervalSamples
                    : StreamingCaptionEngine.RemotePrefixCommitIntervalSamples,
                allowAgreedTailOnFirstCommit: !localTranslation);
        }
        else
        {
            // Auto-detect pins the detected language per run: detecting on every partial costs a full encoder pass.
            ITranscriber decoder = transcriber;
            if (settings.SourceLanguage is null)
            {
                detector = new AutoLanguageTranscriber(transcriber, time,
                    AutoLanguageTranscriber.FallbackFor(settings.TargetLanguage));
                decoder = detector;
            }

            engine = new WindowedCaptionEngine(
                new CaptionEngine(decoder, time, new TranscriptionOptions(settings.SourceLanguage), vad,
                    new CaptionEngineOptions { VisibleCellsPerLine = settings.CellsPerLine }),
                settings.VadEndSilenceMs);
        }

        ITranslator? translator = settings.Translator switch
        {
            TranslatorKind.Local => localTranslator,
            TranslatorKind.Remote => remoteTranslator,
            _ => null,
        };
        var scheduler = translator is null
            ? null
            : new TranslationScheduler(translator, settings.TargetLanguage.Trim(), settings.Glossary, time);

        // History offsets continue the session timeline across pauses and swaps.
        var elapsed = time.GetElapsedTime(owner.StartedAt);
        var offset = owner.Timeline > elapsed ? owner.Timeline : elapsed;
        var next = new Run(audio, settings, new AudioPath(frames, segmenter, engine: engine), engine, scheduler, owner, offset);

        segmenter.SpeechStarted += value =>
        {
            next.Speaking = true;
            Post(new Notice(NoticeKind.SpeechStarted, next, value.SegmentId, At: Elapsed()));
        };
        segmenter.SpeechEnded += _ =>
        {
            next.Speaking = false;
            Post(new Notice(NoticeKind.SpeechEnded, next));
        };
        if (detector is not null)
        {
            detector.LanguagePinned += language => Post(new Notice(NoticeKind.LanguageDetected, next, Language: language));
        }

        engine.PartialUpdated += value =>
            Post(new Notice(NoticeKind.Partial, next, value.SegmentId, value.Committed, value.Tail, value.Language,
                Prefix: value.CommittedPrefix, TailAttached: value.TailAttached));
        engine.Finalized += value =>
        {
            Interlocked.Increment(ref emittedFinals);
            Post(new Notice(NoticeKind.Final, next, value.SegmentId, value.Text, Language: value.Language,
                Start: value.Start, End: value.End, EndsSentence: value.EndsSentence, Forced: value.Forced));
        };
        engine.StateChanged += value => Post(new Notice(NoticeKind.EngineState, next, Code: (int)value.State));
        if (scheduler is not null)
        {
            scheduler.TranslationUpdated += value =>
                Post(new Notice(NoticeKind.Translation, next, value.SegmentId, value.Text, IsFinal: value.IsFinal, HistoryOnly: value.HistoryOnly,
                    IsRefinement: value.IsRefinement, RefinementStartSegmentId: value.RefinementStartSegmentId));
            scheduler.TranslationUnavailable += value =>
            {
                // A failed partial is retried by later text and never changes the state.
                if (value.IsFinal)
                {
                    Interlocked.Increment(ref translationFailures);
                    Post(new Notice(NoticeKind.TranslationUnavailable, next, value.SegmentId, Code: (int)value.Reason,
                        IsFinal: true));
                }
            };
        }

        return next;
    }

    /// <summary>
    /// Whether runs in <paramref name="sourceLanguage"/> on <paramref name="transcriber"/> use the streaming engine
    /// (<see cref="StreamingCaptionEngine"/>) rather than the windowed Whisper engine.
    /// </summary>
    public static bool UsesStreaming(ITranscriber transcriber, string? sourceLanguage) =>
        transcriber is IStreamingRecognizer recognizer && SameLanguage(recognizer.Language, sourceLanguage);

    /// <summary>
    /// True when <paramref name="source"/> is <paramref name="model"/>'s language, comparing primary subtags
    /// (<c>en-US</c> is <c>en</c>). Auto-detect (<see langword="null"/>) never matches.
    /// </summary>
    internal static bool SameLanguage(string? model, string? source)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        return Primary(model).Equals(Primary(source), StringComparison.OrdinalIgnoreCase);

        static ReadOnlySpan<char> Primary(string code)
        {
            ReadOnlySpan<char> trimmed = code.AsSpan().Trim();
            int separator = trimmed.IndexOfAny('-', '_');
            return separator < 0 ? trimmed : trimmed[..separator];
        }
    }

    /// <summary>Stops the current run: its loops are awaited, its provider calls are abandoned and tracked.</summary>
    private async Task RetireRunAsync()
    {
        if (run is not { } current)
        {
            return;
        }

        try
        {
            current.Cancellation.Cancel();
        }
        catch (AggregateException)
        {
            // A source's cancellation callback threw; the loops still observe the cancelled token.
        }

        current.Path.Abort();
        await Task.WhenAll(current.Capture!, current.Processing!).ConfigureAwait(false);
        current.Path.Discard();

        Task engineDrain = current.Engine.DisposeAsync().AsTask();
        Track(engineDrain);
        if (current.Scheduler is { } scheduler)
        {
            await scheduler.DisposeAsync().ConfigureAwait(false);
            Track(scheduler.WhenProviderCallsDrained());
        }

        current.Cancellation.Dispose();
        // Dropped frames count: the segmenter skipped them, so the next run must continue after them.
        current.Owner.Timeline = current.Offset + TimeSpan.FromTicks(current.Path.Consumed * FrameTicks);
        lock (metricsGate)
        {
            run = null;
            retiredProcessed += current.Path.Processed;
            retiredDropped += current.Path.Dropped;
            retiredDroppedFinals += current.Engine.DroppedFinalCount;
            retiredDecodes += current.Engine.DecodeStats;
            retiredTranslations += current.Scheduler?.GetMetrics() ?? default;
        }
    }

    internal void Track(Task drain)
    {
        lock (drainGate)
        {
            drains.RemoveAll(static task => task.IsCompleted);
            if (!drain.IsCompleted)
            {
                drains.Add(drain);
            }
        }
    }

    private async Task CaptureAsync(Run current)
    {
        try
        {
            await foreach (var frame in current.Source.ReadFramesAsync(current.Token).ConfigureAwait(false))
            {
                current.Path.Write(frame);
            }

            current.Path.Complete();
        }
        catch (OperationCanceledException) when (current.Token.IsCancellationRequested)
        {
            // Retired.
        }
        catch (Exception failure)
        {
            Post(new Notice(NoticeKind.SourceFailed, current, Code: (int)Classify(failure)));
        }
        finally
        {
            current.Path.Abort();
            current.Path.ReleasePending();
            Interlocked.Decrement(ref runningLoops);
        }
    }

    private async Task ProcessAsync(Run current)
    {
        try
        {
            while (await current.Path.WaitToReadAsync().ConfigureAwait(false))
            {
                while (!current.Token.IsCancellationRequested && current.Path.ProcessNext())
                {
                }

                if (current.Token.IsCancellationRequested)
                {
                    return;
                }
            }

            if (!current.Token.IsCancellationRequested)
            {
                current.Path.EndOfInput();
                Post(new Notice(NoticeKind.SourceEnded, current));
            }
        }
        catch (Exception)
        {
            Post(new Notice(NoticeKind.SourceFailed, current, Code: (int)CaptionPipelineError.SourceFailed));
        }
        finally
        {
            Interlocked.Decrement(ref runningLoops);
        }
    }

    private static CaptionPipelineError Classify(Exception failure) =>
        failure is WavFormatException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
            ? CaptionPipelineError.SourceUnreadable
            : CaptionPipelineError.SourceFailed;

    private TimeSpan Elapsed() => time.GetElapsedTime(origin);

    private Transition Post(Transition transition)
    {
        Post(new Notice(NoticeKind.Transition, null, Transition: transition));
        return transition;
    }

    private void Post(in Notice notice)
    {
        lock (noticeGate)
        {
            var result = notices.Enqueue(notice, Priority(notice), out var shed);
            if (result != NoticeEnqueueResult.Queued)
            {
                Interlocked.Increment(ref droppedNotices);
                MarkSpeechStale(result == NoticeEnqueueResult.Dropped ? notice : shed);
                if (result == NoticeEnqueueResult.Dropped)
                {
                    return;
                }
            }

            if (pumping)
            {
                return;
            }

            pumping = true;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static pipeline => pipeline.Pump(), this, preferLocal: false);
    }

    /// <summary>
    /// Lifecycle notices and the first terminal source notice of each run are never discarded (each lifecycle call
    /// posts one, each run at most one exempt terminal). Superseded updates (partials, partial translations, speech
    /// edges) are shed before finals, final translation outcomes and engine states.
    /// </summary>
    private static NoticePriority Priority(in Notice notice) => notice.Kind switch
    {
        NoticeKind.Transition => NoticePriority.Exempt,
        NoticeKind.SourceEnded or NoticeKind.SourceFailed when notice.Run!.ClaimTerminal() => NoticePriority.Exempt,
        NoticeKind.Partial when notice.Prefix is null => NoticePriority.Disposable,
        NoticeKind.SpeechStarted or NoticeKind.SpeechEnded => NoticePriority.Disposable,
        NoticeKind.Translation when !notice.IsFinal => NoticePriority.Disposable,
        _ => NoticePriority.Kept,
    };

    /// <summary>A discarded speech edge makes the worker re-read the run's speech flag on its next notice.</summary>
    private static void MarkSpeechStale(in Notice discarded)
    {
        if (discarded.Kind is NoticeKind.SpeechStarted or NoticeKind.SpeechEnded)
        {
            discarded.Run!.MarkSpeechStale();
        }
    }

    private void Pump()
    {
        Volatile.Write(ref pumpThread, Environment.CurrentManagedThreadId);
        while (true)
        {
            Notice notice;
            lock (noticeGate)
            {
                if (!notices.TryDequeue(out notice))
                {
                    pumping = false;
                    Volatile.Write(ref pumpThread, 0);
                    return;
                }
            }

            try
            {
                if (notice.Transition is { } transition)
                {
                    Apply(transition);
                }
                else if (ReferenceEquals(notice.Run, activeRun))
                {
                    BeforeApplyNotice?.Invoke();
                    Apply(notice);
                }
            }
            catch (Exception)
            {
                // A failing component must not stop captions or later lifecycle notices.
            }
            finally
            {
                notice.Transition?.Done.TrySetResult();
            }
        }
    }

    private void Apply(Transition transition)
    {
        if (transition.EndSession)
        {
            activeSession?.Writer?.Dispose();
            activeSession = null;
            transcriptDump?.Flush();
        }

        if (transition.Begin is { } begun)
        {
            activeSession = begun;
        }

        if (transition.Writer is { } opened)
        {
            activeSession!.Writer = opened;
        }

        if (transition.Phase is { } next)
        {
            shownPhase = next;
            activeRun = transition.Run;
        }

        if (transition.Options is { } changed && !presenterDisposed)
        {
            Presenter.SetMode(changed.Mode);
            Presenter.SetCellsPerLine(changed.CellsPerLine);
            Presenter.SetTargetLanguage(changed.TargetLanguage);
        }

        if (transition.Fresh)
        {
            speech = slow = sourceEnded = false;
            error = transition.InitialError;
            translationIssue = null;
            detectedLanguage = null;
            if (transition.Run is not null)
            {
                // The run's segmenter starts its segment IDs again.
                latency.Reset();
            }

            sessionSummary.ResetRunState();

            if (!presenterDisposed)
            {
                Presenter.Reset();
            }
        }

        PublishState();
        if (transition.Dispose && !presenterDisposed)
        {
            presenterDisposed = true;
            transcriptDump?.Dispose();
            Presenter.Dispose();
        }
    }

    private void Apply(in Notice notice)
    {
        var current = notice.Run!;
        switch (notice.Kind)
        {
            case NoticeKind.SpeechStarted:
                speech = true;
                current.RememberOnset(notice.Id, notice.At);
                break;
            case NoticeKind.SpeechEnded:
                speech = false;
                break;
            case NoticeKind.SourceEnded:
                sourceEnded = true;
                break;
            case NoticeKind.SourceFailed:
                error = (CaptionPipelineError)notice.Code;
                break;
            case NoticeKind.EngineState:
                ApplyEngineState((CaptionEngineState)notice.Code);
                break;
            case NoticeKind.Partial:
                ApplyPartial(current, notice);
                break;
            case NoticeKind.Final:
                ApplyFinal(current, notice);
                break;
            case NoticeKind.Translation:
                ApplyTranslation(current, notice);
                break;
            case NoticeKind.TranslationUnavailable:
                // A failure for a segment older than one already showing its translation is superseded: no badge.
                if (notice.Id >= current.LatestTranslatedSegment)
                {
                    translationIssue = (TranslationUnavailableReason)notice.Code;
                }

                break;
            case NoticeKind.LanguageDetected:
                detectedLanguage = notice.Language;
                break;
        }

        if (current.TakeSpeechStale())
        {
            speech = current.Speaking;
        }

        PublishState();
    }

    private void ApplyEngineState(CaptionEngineState engineState)
    {
        switch (engineState)
        {
            case CaptionEngineState.Error:
                SetError(CaptionPipelineError.TranscriptionFailed);
                break;
            case CaptionEngineState.Slow:
                slow = true;
                break;
            case CaptionEngineState.Listening:
                slow = false;
                break;
        }
    }

    private void ApplyPartial(Run current, in Notice notice)
    {
        int segment = SegmentFor(current, notice.Id);
        TimeSpan now = Elapsed();
        if (current.LastSegmentTracked && current.FirstPartialSegment != segment)
        {
            current.FirstPartialSegment = segment;
            latency.RecordFirstPartial(segment, now);
        }

        ClearError(CaptionPipelineError.TranscriptionFailed);
        var result = Presenter.UpdatePartial(new CaptionPartialUpdate(segment, notice.Text!, notice.Tail!, notice.Language, notice.TailAttached));
        bool dispatchedCommit = result.RequiresTranslation
            && notice.Prefix is { Length: > 0 }
            && current.Scheduler is not null
            && SimultaneousPrefixPolicy.MeetsMinimumPartialLength(notice.Prefix.AsSpan(), notice.Language);
        sessionSummary.RecordPartial(segment, notice.Text!, now.Ticks, dispatchedCommit);
        if (dispatchedCommit)
        {
            // The engine committed a stable prefix: translate it now, so translation never waits for a final.
            latency.RecordCommit(segment, now);
            transcriptDump?.RecordCommit(segment, now.Ticks);
            current.Scheduler!.OnPartial(segment, notice.Prefix!, notice.Language);
        }
    }

    private void ApplyFinal(Run current, in Notice notice)
    {
        int segment = SegmentFor(current, notice.Id);
        TimeSpan now = Elapsed();
        if (current.LastSegmentTracked)
        {
            latency.RecordFinal(segment, now);
        }

        ClearError(CaptionPipelineError.TranscriptionFailed);

        string text = notice.Text!;
        string? language = notice.Language;
        var start = current.Offset + notice.Start;
        var end = current.Offset + notice.End;
        string? target = current.Scheduler is null ? null : current.Options.TargetLanguage;

        // Show and dispatch first: the history write is disk I/O on this worker. Its translation is a later notice, so
        // the history row still precedes the translation patch.
        Presenter.ApplyFinal(new CaptionFinalUpdate(segment, text, notice.Start, notice.End, language));
        bool expectsTranslation = current.Scheduler is not null;
        sessionSummary.RecordFinal(segment, text, now.Ticks, notice.Forced, expectsTranslation);
        transcriptDump?.RecordFinal(segment, start, end, text, notice.Forced, now.Ticks);
        if (current.Scheduler is { } scheduler)
        {
            latency.RecordCommit(segment, now);
            scheduler.OnFinal(segment, text, notice.Start, notice.End, language,
                endsUtterance: notice.EndsSentence || (current.Engine is WindowedCaptionEngine && notice.Id >= 0));
        }

        WriteHistory(writer => writer.Append(start, end, text, language, null, target, Key(segment)));
    }

    private void ApplyTranslation(Run current, in Notice notice)
    {
        string text = notice.Text!;
        TimeSpan now = Elapsed();
        if (!notice.IsRefinement && text.Length > 0 && notice.Id > current.LatestTranslatedSegment)
        {
            current.LatestTranslatedSegment = notice.Id;
        }

        double? finalToTrMs = sessionSummary.RecordTranslation(
            notice.Id,
            now.Ticks,
            notice.IsFinal,
            notice.IsRefinement,
            notice.HistoryOnly,
            text.Length > 0);
        transcriptDump?.RecordTranslation(
            notice.Id,
            text,
            notice.IsFinal,
            notice.IsRefinement,
            now.Ticks,
            finalToTrMs,
            notice.RefinementStartSegmentId);

        if (notice.IsFinal)
        {
            if (!notice.IsRefinement && current.IsTracked(notice.Id))
            {
                latency.RecordTranslation(notice.Id, now);
            }

            if (!notice.HistoryOnly && !notice.IsRefinement)
            {
                translationIssue = null;
            }
        }

        // Render before the history write so the overlay never waits on disk I/O.
        if (!notice.HistoryOnly)
        {
            if (!notice.IsRefinement && text.Length > 0)
            {
                latency.RecordCommitTranslation(notice.Id, now);
            }

            Presenter.UpdateTranslation(new CaptionTranslationUpdate(notice.Id, text, notice.IsFinal,
                notice.IsRefinement, notice.RefinementStartSegmentId), replaceOlderProvisional: true);
        }

        if (notice.IsFinal)
        {
            int segment = notice.Id;
            string target = current.Options.TargetLanguage;
            WriteHistory(writer => writer.AppendTranslation(Key(segment), text, target));
        }
    }

    /// <summary>
    /// Maps engine segment IDs (restarting at 1 per run, negative for continuations) to IDs that increase for the
    /// pipeline's lifetime, as the presenter and scheduler require. Engine events arrive in segment order.
    /// </summary>
    private int SegmentFor(Run current, int engineSegment)
    {
        if (current.LastSegment == 0 || current.LastEngineSegment != engineSegment)
        {
            current.LastEngineSegment = engineSegment;
            current.LastSegment = ++lastSegment;

            // A new utterance takes the newest speech onset not yet claimed. Continuations (negative IDs) and
            // utterances with no onset since the last one have none, so their later events are not recorded.
            bool tracked = engineSegment > 0 && current.TakeOnset(Elapsed()) is { } onset &&
                latency.RecordOnset(current.LastSegment, onset);
            current.Track(current.LastSegment, tracked);
        }

        return current.LastSegment;
    }

    private static string Key(int segment) => segment.ToString(CultureInfo.InvariantCulture);

    /// <summary>Appends to history; a failure is reported as state and never stops captions.</summary>
    private void WriteHistory(Action<HistorySessionWriter> write)
    {
        if (activeSession?.Writer is not { } writer)
        {
            return;
        }

        bool failed;
        try
        {
            if (writer.IsFaulted)
            {
                writer.TryRecover();
            }

            if (!writer.IsFaulted)
            {
                write(writer);
            }

            failed = writer.IsFaulted;
        }
        catch (Exception)
        {
            failed = true;
        }

        if (failed)
        {
            SetError(CaptionPipelineError.HistoryFailed);
        }
        else
        {
            ClearError(CaptionPipelineError.HistoryFailed);
        }
    }

    private void SetError(CaptionPipelineError value)
    {
        if (error is not (CaptionPipelineError.SourceUnreadable or CaptionPipelineError.SourceFailed))
        {
            error = value;
        }
    }

    private void ClearError(CaptionPipelineError value)
    {
        if (error == value)
        {
            error = CaptionPipelineError.None;
        }
    }

    private void PublishState()
    {
        bool running = shownPhase == Phase.Running;
        var status = shownPhase switch
        {
            Phase.Running when error != CaptionPipelineError.None => CaptionPipelineStatus.Error,
            Phase.Running when sourceEnded => CaptionPipelineStatus.SourceEnded,
            Phase.Running when slow => CaptionPipelineStatus.Slow,
            Phase.Running when speech => CaptionPipelineStatus.Listening,
            Phase.Running => CaptionPipelineStatus.Silence,
            Phase.Paused => CaptionPipelineStatus.Paused,
            _ => CaptionPipelineStatus.Stopped,
        };
        var shownError = running ? error : CaptionPipelineError.None;
        var shownIssue = running ? translationIssue : null;
        var shownLanguage = running ? detectedLanguage : null;
        var current = state;
        if (current.Status == status && current.Error == shownError && current.TranslationIssue == shownIssue &&
            string.Equals(current.DetectedLanguage, shownLanguage, StringComparison.Ordinal))
        {
            return;
        }

        var next = new CaptionPipelineState(status, shownError, shownIssue, shownLanguage);
        state = next;
        if (!presenterDisposed)
        {
            (CaptionOverlayStatus Overlay, string? Reason) shown = status switch
            {
                CaptionPipelineStatus.Stopped => (CaptionOverlayStatus.Hidden, null),
                CaptionPipelineStatus.Paused => (CaptionOverlayStatus.Paused, null),
                CaptionPipelineStatus.Error => (CaptionOverlayStatus.Error, shownError.ToString()),
                _ when shownIssue is { } issue => (CaptionOverlayStatus.TranslationUnavailable, issue.ToString()),
                CaptionPipelineStatus.Slow => (CaptionOverlayStatus.Slow, null),
                CaptionPipelineStatus.Listening => (CaptionOverlayStatus.Listening, null),
                _ => (CaptionOverlayStatus.Silence, null),
            };
            Presenter.SetStatus(shown.Overlay, shown.Reason);
        }

        if (StateChanged is { } handlers)
        {
            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                try
                {
                    handler(next);
                }
                catch (Exception)
                {
                    // One subscriber must not stop the others or the pipeline.
                }
            }
        }
    }

    private enum Phase
    {
        Stopped,
        Running,
        Paused,
    }

    private enum NoticeKind
    {
        Transition,
        SpeechStarted,
        SpeechEnded,
        SourceEnded,
        SourceFailed,
        EngineState,
        Partial,
        Final,
        Translation,
        TranslationUnavailable,
        LanguageDetected,
    }

    private readonly record struct Notice(
        NoticeKind Kind,
        Run? Run,
        int Id = 0,
        string? Text = null,
        string? Tail = null,
        string? Language = null,
        TimeSpan Start = default,
        TimeSpan End = default,
        int Code = 0,
        bool IsFinal = false,
        TimeSpan At = default,
        Transition? Transition = null,
        string? Prefix = null,
        bool HistoryOnly = false,
        bool IsRefinement = false,
        int? RefinementStartSegmentId = null,
        bool TailAttached = false,
        bool EndsSentence = false,
        bool Forced = false);

    /// <summary>A lifecycle change applied on the notification worker; an empty one is a barrier.</summary>
    private sealed class Transition
    {
        public Phase? Phase { get; set; }
        public Run? Run { get; set; }
        public bool Fresh { get; set; }
        public Session? Begin { get; init; }
        public bool EndSession { get; init; }
        public CaptionPipelineOptions? Options { get; init; }
        public CaptionPipelineError InitialError { get; set; }

        /// <summary>A history file opened for the active session by this transition's run.</summary>
        public HistorySessionWriter? Writer { get; set; }

        public bool Dispose { get; init; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Session(string? title, long startedAt)
    {
        public string? Title { get; } = title;
        public long StartedAt { get; } = startedAt;

        /// <summary>Changed only under the lifecycle semaphore.</summary>
        public bool HistoryStarted { get; set; }

        /// <summary>Changed only on the notification worker.</summary>
        public HistorySessionWriter? Writer { get; set; }

        /// <summary>End of the audio processed by earlier runs, relative to the session start.</summary>
        public TimeSpan Timeline { get; set; }
    }

    private sealed class Run(
        IAudioSource source,
        CaptionPipelineOptions options,
        AudioPath path,
        ICaptionRunEngine engine,
        TranslationScheduler? scheduler,
        Session owner,
        TimeSpan offset)
    {
        private readonly int[] onsetSegments = new int[OnsetSlots];
        private readonly TimeSpan[] onsetTimes = new TimeSpan[OnsetSlots];
        private readonly int[] trackedSegments = new int[OnsetSlots];
        private int nextOnset;
        private int nextTracked;
        private int terminalClaimed;
        private volatile bool speaking;
        private int speechStale;

        public IAudioSource Source { get; } = source;
        public CaptionPipelineOptions Options { get; } = options;
        public AudioPath Path { get; } = path;
        public ICaptionRunEngine Engine { get; } = engine;
        public TranslationScheduler? Scheduler { get; } = scheduler;
        public Session Owner { get; } = owner;

        /// <summary>Session time at which this run's audio starts.</summary>
        public TimeSpan Offset { get; } = offset;

        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationToken Token => Cancellation.Token;
        public Task? Capture { get; set; }
        public Task? Processing { get; set; }
        public int LastEngineSegment { get; set; }
        public int LastSegment { get; set; }

        /// <summary>Whether <see cref="LastSegment"/> has a recorded onset, so its latency events count.</summary>
        public bool LastSegmentTracked { get; private set; }

        /// <summary>The last segment whose first partial was recorded; later partials of it are not latency events.</summary>
        public int FirstPartialSegment { get; set; }

        /// <summary>The newest segment whose translation (provisional or final) reached the presenter.</summary>
        public int LatestTranslatedSegment { get; set; }

        /// <summary>The segmenter's view of speech, written on the processing loop.</summary>
        public bool Speaking
        {
            get => speaking;
            set => speaking = value;
        }

        /// <summary>Marks speech state stale when a speech edge of this run is discarded under overload.</summary>
        public void MarkSpeechStale() => Interlocked.Exchange(ref speechStale, 1);

        /// <summary>Atomically consumes the stale marker so the worker can resync from <see cref="Speaking"/>.</summary>
        public bool TakeSpeechStale() => Interlocked.Exchange(ref speechStale, 0) != 0;

        /// <summary>True for the first terminal source notice of the run only.</summary>
        public bool ClaimTerminal() => Interlocked.Exchange(ref terminalClaimed, 1) == 0;

        public void Track(int segment, bool tracked)
        {
            LastSegmentTracked = tracked;
            if (tracked)
            {
                trackedSegments[nextTracked] = segment;
                nextTracked = (nextTracked + 1) % OnsetSlots;
            }
        }

        /// <summary>Whether <paramref name="segment"/> is one of the last 16 segments with a recorded onset.</summary>
        public bool IsTracked(int segment) => segment > 0 && Array.IndexOf(trackedSegments, segment) >= 0;

        /// <summary>Keeps the onset time of the last 16 segmenter segments until their first caption.</summary>
        public void RememberOnset(int segment, TimeSpan at)
        {
            onsetSegments[nextOnset] = segment;
            onsetTimes[nextOnset] = at;
            nextOnset = (nextOnset + 1) % OnsetSlots;
        }

        /// <summary>
        /// The newest onset not claimed yet; older unclaimed ones are dropped with it (the engine's utterances do not
        /// follow the segmenter's segments one to one).
        /// </summary>
        public TimeSpan? TakeOnset(TimeSpan now)
        {
            int newest = -1;
            for (int index = 0; index < OnsetSlots; index++)
            {
                if (onsetSegments[index] > 0 && (newest < 0 || onsetSegments[index] > onsetSegments[newest]))
                {
                    newest = index;
                }
            }

            if (newest < 0)
            {
                return null;
            }

            TimeSpan at = onsetTimes[newest];
            Array.Clear(onsetSegments);

            // Speech detected long before the utterance (a music bed the detector counts as speech) is not its onset.
            return now - at <= MaxOnsetAge ? at : null;
        }
    }
}
