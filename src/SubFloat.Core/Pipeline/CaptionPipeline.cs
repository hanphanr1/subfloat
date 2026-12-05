using System.Globalization;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.History;
using SubFloat.Core.Metrics;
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
/// Presenter updates, history writes and <see cref="StateChanged"/> all run on one notification worker, outside any lock.
/// A handler may call any lifecycle method, including blocking on it: a call made on the worker does not wait for the
/// worker, and its effect is applied right after the handler returns.
/// </para>
/// <para>
/// Bounds: the audio queue holds <see cref="AudioQueueCapacity"/> 20 ms frames (2 s) and drops the oldest when full;
/// the frame pool never exceeds that plus two frames (about 130 KiB). The notification queue holds
/// <see cref="NoticeCapacity"/> notices and drops new ones when full (counted in
/// <see cref="CaptionPipelineMetrics.DroppedNotices"/>); lifecycle notices are always kept, at most one per call.
/// History goes to disk, not memory. Abandoned provider calls are capped by the provider gates (one decode, at most two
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
    private const long FrameTicks = TimeSpan.TicksPerSecond * AudioFormat.CaptionFrameSize / AudioFormat.CaptionSampleRate;

    private readonly TimeProvider time;
    private readonly long origin;
    private readonly HistoryStore? history;
    private readonly ProviderCalls calls = new();
    private readonly SerialTranscriber transcriber;
    private readonly GatedTranslator? localTranslator;
    private readonly GatedTranslator? remoteTranslator;
    private readonly AudioFramePool frames = new(AudioQueueCapacity + 2);
    private readonly LatencyTracker latency;

    // Lifecycle state, changed only while holding the lifecycle semaphore.
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private Phase phase;
    private bool disposed;
    private IAudioSource? source;
    private Session? session;
    private volatile CaptionPipelineOptions options;
    private int runningLoops;

    private readonly Lock metricsGate = new();
    private Run? run;
    private long retiredProcessed;
    private long retiredDropped;
    private long retiredDroppedFinals;

    private readonly Lock drainGate = new();
    private readonly List<Task> drains = [];

    private readonly Lock noticeGate = new();
    private readonly Queue<Notice> notices = new();
    private int queuedNotices;
    private long droppedNotices;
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
    private int lastSegment;
    private bool presenterDisposed;
    private volatile CaptionPipelineState state = new(CaptionPipelineStatus.Stopped);

    public CaptionPipeline(
        ITranscriber transcriber,
        TimeProvider timeProvider,
        CaptionPipelineOptions? options = null,
        ITranslator? localTranslator = null,
        ITranslator? remoteTranslator = null,
        HistoryStore? history = null)
    {
        ArgumentNullException.ThrowIfNull(transcriber);
        ArgumentNullException.ThrowIfNull(timeProvider);
        options ??= new CaptionPipelineOptions();
        options.Validate();

        time = timeProvider;
        origin = timeProvider.GetTimestamp();
        this.options = options;
        this.history = history;
        this.transcriber = new SerialTranscriber(transcriber, calls);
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

    public CaptionPipelineMetrics GetMetrics()
    {
        long processed;
        long dropped;
        long droppedFinals;
        lock (metricsGate)
        {
            processed = retiredProcessed + (run?.Path.Processed ?? 0);
            dropped = retiredDropped + (run?.Path.Dropped ?? 0);
            droppedFinals = retiredDroppedFinals + (run?.Engine.DroppedFinalCount ?? 0);
        }

        return new CaptionPipelineMetrics(latency.GetSnapshot(), processed, dropped, droppedFinals,
            Interlocked.Read(ref droppedNotices));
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

        return Task.WhenAll(pending);
    }

    public async ValueTask DisposeAsync()
    {
        bool onWorker = OnNotificationWorker();
        Transition transition;
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            await RetireRunAsync().ConfigureAwait(false);
            transition = Post(new Transition
            {
                Phase = Phase.Stopped,
                Fresh = true,
                EndSession = session is not null,
                Dispose = true,
            });
            phase = Phase.Stopped;
            session = null;
            source = null;
        }
        finally
        {
            lifecycle.Release();
        }

        if (!onWorker)
        {
            await transition.Done.Task.ConfigureAwait(false);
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

        var initialError = CaptionPipelineError.None;
        HistorySessionWriter? writer = null;
        if (history is not null)
        {
            try
            {
                writer = history.StartSession(title, options.SourceLanguage, options.TargetLanguage);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                initialError = CaptionPipelineError.HistoryFailed;
            }
        }

        session = new Session(writer, time.GetTimestamp());
        source = newSource;
        phase = Phase.Running;
        return ValueTask.FromResult<Transition?>(BeginRun(new Transition { Begin = session, InitialError = initialError }));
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

    private Run CreateRun(IAudioSource audio, Session owner)
    {
        var settings = options;
        var vad = new VadOptions { EndSilenceMs = settings.VadEndSilenceMs };
        var segmenter = new SpeechSegmenter(vad);
        var engine = new CaptionEngine(transcriber, time, new TranscriptionOptions(settings.SourceLanguage), vad,
            new CaptionEngineOptions { VisibleCellsPerLine = settings.CellsPerLine });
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
        var next = new Run(audio, settings, new AudioPath(frames, segmenter), engine, scheduler, owner, offset);

        segmenter.SpeechStarted += value =>
        {
            Post(new Notice(NoticeKind.SpeechStarted, next, value.SegmentId, At: Elapsed()));
            engine.Feed(value);
        };
        segmenter.SpeechChunk += engine.Feed;
        segmenter.SpeechEnded += value =>
        {
            engine.Feed(value);
            Post(new Notice(NoticeKind.SpeechEnded, next));
        };
        engine.PartialUpdated += value =>
            Post(new Notice(NoticeKind.Partial, next, value.SegmentId, value.Committed, value.Tail, value.Language));
        engine.Finalized += value =>
            Post(new Notice(NoticeKind.Final, next, value.SegmentId, value.Text, Language: value.Language,
                Start: value.Start, End: value.End));
        engine.StateChanged += value => Post(new Notice(NoticeKind.EngineState, next, Code: (int)value.State));
        if (scheduler is not null)
        {
            scheduler.TranslationUpdated += value =>
                Post(new Notice(NoticeKind.Translation, next, value.SegmentId, value.Text, IsFinal: value.IsFinal));
            scheduler.TranslationUnavailable += value =>
                Post(new Notice(NoticeKind.TranslationUnavailable, next, value.SegmentId, Code: (int)value.Reason,
                    IsFinal: value.IsFinal));
        }

        return next;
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
        current.Owner.Timeline = current.Offset + TimeSpan.FromTicks(current.Path.Processed * FrameTicks);
        lock (metricsGate)
        {
            run = null;
            retiredProcessed += current.Path.Processed;
            retiredDropped += current.Path.Dropped;
            retiredDroppedFinals += current.Engine.DroppedFinalCount;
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
            if (notice.Transition is null)
            {
                if (queuedNotices == NoticeCapacity)
                {
                    Interlocked.Increment(ref droppedNotices);
                    return;
                }

                queuedNotices++;
            }

            notices.Enqueue(notice);
            if (pumping)
            {
                return;
            }

            pumping = true;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static pipeline => pipeline.Pump(), this, preferLocal: false);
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

                if (notice.Transition is null)
                {
                    queuedNotices--;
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
        }

        if (transition.Begin is { } begun)
        {
            activeSession = begun;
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
            if (transition.Run is not null)
            {
                // The run's segmenter starts its segment IDs again.
                latency.Reset();
            }

            if (!presenterDisposed)
            {
                Presenter.Reset();
            }
        }

        PublishState();
        if (transition.Dispose && !presenterDisposed)
        {
            presenterDisposed = true;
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
            case NoticeKind.TranslationUnavailable when notice.IsFinal:
                // Only a final failure degrades the state; a failed partial is retried by later text.
                translationIssue = (TranslationUnavailableReason)notice.Code;
                break;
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
        latency.RecordFirstPartial(segment, Elapsed());
        ClearError(CaptionPipelineError.TranscriptionFailed);
        var result = Presenter.UpdatePartial(new CaptionPartialUpdate(segment, notice.Text!, notice.Tail!, notice.Language));
        if (result.RequiresTranslation)
        {
            current.Scheduler?.OnPartial(segment, notice.Text!, notice.Language);
        }
    }

    private void ApplyFinal(Run current, in Notice notice)
    {
        int segment = SegmentFor(current, notice.Id);
        latency.RecordFinal(segment, Elapsed());
        ClearError(CaptionPipelineError.TranscriptionFailed);

        string text = notice.Text!;
        string? language = notice.Language;
        var start = current.Offset + notice.Start;
        var end = current.Offset + notice.End;
        string? target = current.Scheduler is null ? null : current.Options.TargetLanguage;
        WriteHistory(writer => writer.Append(start, end, text, language, null, target, Key(segment)));

        Presenter.ApplyFinal(new CaptionFinalUpdate(segment, text, notice.Start, notice.End, language));
        current.Scheduler?.OnFinal(segment, text, notice.Start, notice.End, language);
    }

    private void ApplyTranslation(Run current, in Notice notice)
    {
        string text = notice.Text!;
        if (notice.IsFinal)
        {
            int segment = notice.Id;
            latency.RecordTranslation(segment, Elapsed());
            string target = current.Options.TargetLanguage;
            WriteHistory(writer => writer.AppendTranslation(Key(segment), text, target));
            translationIssue = null;
        }

        Presenter.UpdateTranslation(new CaptionTranslationUpdate(notice.Id, text, notice.IsFinal));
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
            if (current.TakeOnset(engineSegment) is { } onset)
            {
                latency.RecordOnset(current.LastSegment, onset);
            }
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
        var current = state;
        if (current.Status == status && current.Error == shownError && current.TranslationIssue == shownIssue)
        {
            return;
        }

        var next = new CaptionPipelineState(status, shownError, shownIssue);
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
        Transition? Transition = null);

    /// <summary>A lifecycle change applied on the notification worker; an empty one is a barrier.</summary>
    private sealed class Transition
    {
        public Phase? Phase { get; set; }
        public Run? Run { get; set; }
        public bool Fresh { get; set; }
        public Session? Begin { get; init; }
        public bool EndSession { get; init; }
        public CaptionPipelineOptions? Options { get; init; }
        public CaptionPipelineError InitialError { get; init; }
        public bool Dispose { get; init; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Session(HistorySessionWriter? writer, long startedAt)
    {
        public HistorySessionWriter? Writer { get; } = writer;
        public long StartedAt { get; } = startedAt;

        /// <summary>End of the audio processed by earlier runs, relative to the session start.</summary>
        public TimeSpan Timeline { get; set; }
    }

    private sealed class Run(
        IAudioSource source,
        CaptionPipelineOptions options,
        AudioPath path,
        CaptionEngine engine,
        TranslationScheduler? scheduler,
        Session owner,
        TimeSpan offset)
    {
        private readonly int[] onsetSegments = new int[OnsetSlots];
        private readonly TimeSpan[] onsetTimes = new TimeSpan[OnsetSlots];
        private int nextOnset;

        public IAudioSource Source { get; } = source;
        public CaptionPipelineOptions Options { get; } = options;
        public AudioPath Path { get; } = path;
        public CaptionEngine Engine { get; } = engine;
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

        /// <summary>Keeps the onset time of the last 16 segmenter segments until their first caption.</summary>
        public void RememberOnset(int segment, TimeSpan at)
        {
            onsetSegments[nextOnset] = segment;
            onsetTimes[nextOnset] = at;
            nextOnset = (nextOnset + 1) % OnsetSlots;
        }

        public TimeSpan? TakeOnset(int segment)
        {
            for (int index = 0; index < OnsetSlots; index++)
            {
                if (onsetSegments[index] == segment && segment > 0)
                {
                    onsetSegments[index] = 0;
                    return onsetTimes[index];
                }
            }

            return null;
        }
    }
}
