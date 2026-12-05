using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;

namespace SubFloat.App.Features.Controller;

/// <summary>
/// Runs the SPEC §5.3 state machine: checks models, downloads what is missing, loads the speech model only while
/// subtitles are on, hosts the caption pipeline, and turns every failure into a state with one fix.
/// </summary>
/// <remarks>
/// <para>
/// Threading: every command is asynchronous, runs its work off the caller's thread and never blocks it, and commands are
/// serialised (one at a time, in arrival order). Commands are idempotent: starting a running session, pausing a paused
/// one, or setting the current mode does nothing. <see cref="StopAsync"/> and <see cref="DisposeAsync"/> cancel a load
/// or download in progress first, so they never wait for a model to finish loading.
/// </para>
/// <para>
/// <see cref="StateChanged"/> is raised outside every lock, on the thread that caused the change (a command, the
/// pipeline's notification worker, or the download). Snapshots carry an increasing <see cref="AppState.Version"/>;
/// a subscriber that dispatches to the UI thread keeps the highest version it has seen. Handlers must not block on a
/// controller command. A throwing handler is logged and never reaches the pipeline or the caller.
/// </para>
/// <para>
/// Resources (SPEC §4.9): nothing is loaded until captions start; stopping releases the speech model, the translator,
/// the audio source and the pipeline. A provider call that ignores cancellation delays only the release of its model,
/// on a background task, never a command. Pausing keeps the model (resume is instant). The controller owns no timer and
/// no loop: idle cost is zero. Bounds: one session, one download batch (at most one speech model plus two packs), and
/// a fixed set of issue codes; states carry ids and numbers only, never transcript text, paths or exception messages.
/// </para>
/// </remarks>
public sealed class AppController : IAsyncDisposable
{
    /// <summary>How long stop waits for in-flight decodes before releasing the model on a background task instead.</summary>
    public static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan DisposeBudget = TimeSpan.FromSeconds(4);

    private readonly IControllerSettings settingsStore;
    private readonly IModelInventory models;
    private readonly ModelCatalog catalog;
    private readonly ITranscriberFactory transcribers;
    private readonly ITranslatorFactory translators;
    private readonly IAudioSourceFactory sources;
    private readonly ICaptionPipelineFactory pipelines;
    private readonly ILogger logger;

    // Command state: changed only while holding `gate`.
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private AppSettings settings = new();
    private bool initialized;
    private bool disposed;
    private Session? session;
    private DownloadJob? download;
    private int cellsPerLine = new CaptionPipelineOptions().CellsPerLine;

    // Cancels the load or download a command is running; replaced after each cancel.
    private CancellationTokenSource operation = new();

    // Published state.
    private readonly Lock stateGate = new();
    private AppState state = new(0, AppStatus.Off, null, null, null, CaptionMode.Dual, OverlayVisible: true, OverlayLocked: true);
    private long epoch;

    // Releases waiting for abandoned provider calls.
    private readonly Lock backgroundGate = new();
    private readonly List<Task> background = [];

    public AppController(
        IControllerSettings settings,
        IModelInventory models,
        ModelCatalog catalog,
        ITranscriberFactory transcribers,
        ITranslatorFactory translators,
        IAudioSourceFactory sources,
        ICaptionPipelineFactory pipelines,
        ILogger<AppController>? logger = null)
    {
        settingsStore = settings ?? throw new ArgumentNullException(nameof(settings));
        this.models = models ?? throw new ArgumentNullException(nameof(models));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.transcribers = transcribers ?? throw new ArgumentNullException(nameof(transcribers));
        this.translators = translators ?? throw new ArgumentNullException(nameof(translators));
        this.sources = sources ?? throw new ArgumentNullException(nameof(sources));
        this.pipelines = pipelines ?? throw new ArgumentNullException(nameof(pipelines));
        this.logger = logger ?? NullLogger<AppController>.Instance;
    }

    /// <summary>Raised with every new snapshot. See the class remarks for threading.</summary>
    public event Action<AppState>? StateChanged;

    /// <summary>Raised when captions start or stop, with the overlay's caption model (or <see langword="null"/>).</summary>
    public event Action<CaptionPresenter?>? PresenterChanged;

    public AppState State
    {
        get
        {
            lock (stateGate)
            {
                return state;
            }
        }
    }

    /// <summary>The caption model of the running session, for the overlay.</summary>
    public CaptionPresenter? Presenter => Volatile.Read(ref session)?.Pipeline?.Presenter;

    /// <summary>A copy of the settings the controller applies. Edit them through <see cref="UpdateSettingsAsync"/>.</summary>
    public async Task<AppSettings> GetSettingsAsync()
    {
        AppSettings copy = new();
        await RunAsync(() =>
        {
            copy = Clone(settings);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return copy;
    }

    /// <summary>Loads settings and checks the speech model (file sizes only; nothing is loaded).</summary>
    public Task InitializeAsync() => RunAsync(() => Task.CompletedTask);

    /// <summary>Switches subtitles on (or resumes a paused session).</summary>
    public Task StartAsync() => RunAsync(StartCoreAsync);

    /// <summary>Switches subtitles off and releases every model, the source and the pipeline.</summary>
    public Task StopAsync()
    {
        CancelOperation();
        return RunAsync(StopCoreAsync, rejectWhenDisposed: false);
    }

    public Task PauseAsync() => RunAsync(PauseCoreAsync, rejectWhenDisposed: false);

    public Task ResumeAsync() => RunAsync(ResumeCoreAsync);

    /// <summary>Pause ↔ resume; starts captions when they are off (the pause hotkey).</summary>
    public Task TogglePauseAsync() => RunAsync(() => session switch
    {
        null => StartCoreAsync(),
        { Paused: true } => ResumeCoreAsync(),
        _ => PauseCoreAsync(),
    });

    public Task SetModeAsync(CaptionMode mode) => UpdateSettingsAsync(s => s.Captions.Mode = mode);

    /// <summary>Source → Translation → Dual → Source (the mode hotkey).</summary>
    public Task CycleModeAsync() => UpdateSettingsAsync(s => s.Captions.Mode = s.Captions.Mode switch
    {
        CaptionMode.Source => CaptionMode.Translation,
        CaptionMode.Translation => CaptionMode.Dual,
        _ => CaptionMode.Source,
    });

    public Task SetLockedAsync(bool locked) => UpdateSettingsAsync(s => s.Overlay.Locked = locked);

    public Task ToggleLockAsync() => UpdateSettingsAsync(s => s.Overlay.Locked = !s.Overlay.Locked);

    public Task SetOverlayVisibleAsync(bool visible) => RunAsync(() =>
    {
        Publish(s => s with { OverlayVisible = visible });
        return Task.CompletedTask;
    });

    public Task ToggleOverlayAsync() => RunAsync(() =>
    {
        Publish(s => s with { OverlayVisible = !s.OverlayVisible });
        return Task.CompletedTask;
    });

    /// <summary>The overlay's width in display cells (computed by the overlay from its size and font).</summary>
    public Task SetCellsPerLineAsync(int cells)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cells, 2);
        return RunAsync(async () =>
        {
            if (cells == cellsPerLine)
            {
                return;
            }

            cellsPerLine = cells;
            if (session?.Pipeline is { } pipeline)
            {
                session.Options = session.Options with { CellsPerLine = cells };
                await pipeline.ApplyOptionsAsync(session.Options).ConfigureAwait(false);
            }
        });
    }

    /// <summary>
    /// Edits a copy of the settings, saves it and applies it without a restart of the app: mode, width, lock and caption
    /// options update in place; a new audio source is swapped in; a language or translator change rebuilds the pipeline
    /// on the loaded speech model; a speech-model or compute change reloads the model. While paused, changes that need
    /// a rebuild or reload are applied on resume. An edit that changes nothing does nothing.
    /// </summary>
    public Task UpdateSettingsAsync(Action<AppSettings> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        return RunAsync(() =>
        {
            AppSettings next = Clone(settings);
            edit(next);
            return ApplySettingsCoreAsync(next);
        });
    }

    /// <summary>
    /// Downloads every missing model for the current settings: the speech model first (status Downloading, then
    /// captions start: Loading, Listening), then the translation packs in the background while captions run.
    /// </summary>
    public Task DownloadModelsAsync() => RunAsync(DownloadCoreAsync);

    /// <summary>
    /// Records that the user accepted the licences of <paramref name="modelIds"/> (shown before download, SPEC §4.5).
    /// Unknown ids are ignored. Downloads only start for accepted models.
    /// </summary>
    public Task AcceptLicencesAsync(IEnumerable<string> modelIds)
    {
        ArgumentNullException.ThrowIfNull(modelIds);
        string[] ids = [.. modelIds];
        return RunAsync(() =>
        {
            AppSettings next = Clone(settings);
            var licences = new LicenceAcceptanceStore(next);
            foreach (string id in ids)
            {
                if (catalog.FindById(id) is { } entry && !licences.HasAccepted(entry))
                {
                    licences.RecordAcceptance(entry);
                }
            }

            return ApplySettingsCoreAsync(next);
        });
    }

    /// <summary>Stops the download; the partial file is kept, so the next download resumes.</summary>
    public Task CancelDownloadAsync() => RunAsync(() =>
    {
        CancelDownload();
        return Task.CompletedTask;
    }, rejectWhenDisposed: false);

    /// <summary>The slow hint's fix: switch to the suggested smaller speech model (downloading it when missing).</summary>
    public Task UseSmallerModelAsync() => RunAsync(UseSmallerModelCoreAsync);

    /// <summary>
    /// Runs the fixes the controller owns. Returns <see langword="false"/> for navigation fixes (setup window, audio
    /// source, privacy, history or translation settings, free disk space), which the window showing the issue handles.
    /// </summary>
    public async Task<bool> ExecuteFixAsync(AppFixAction fix)
    {
        bool handled = false;
        await RunAsync(async () =>
        {
            switch (fix)
            {
                case AppFixAction.Retry:
                    handled = true;
                    await RestartCoreAsync().ConfigureAwait(false);
                    break;
                case AppFixAction.DownloadModel or AppFixAction.RetryDownload:
                    handled = true;
                    await DownloadCoreAsync().ConfigureAwait(false);
                    break;
                case AppFixAction.RedownloadModel:
                    handled = true;
                    string id = State.Issue?.ModelId ?? settings.Asr.ModelId;
                    await StopCoreAsync().ConfigureAwait(false);
                    TryDelete(id);
                    await DownloadCoreAsync().ConfigureAwait(false);
                    break;
                case AppFixAction.UseSmallerModel:
                    handled = SuggestSmallerModel(settings.Asr.ModelId) is not null;
                    await UseSmallerModelCoreAsync().ConfigureAwait(false);
                    break;
            }
        }).ConfigureAwait(false);
        return handled;
    }

    public async ValueTask DisposeAsync()
    {
        CancelOperation();
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
            lifetime.Cancel();
        }
        finally
        {
            gate.Release();
        }

        Task[] pending;
        lock (backgroundGate)
        {
            pending = [.. background];
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(DisposeBudget).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Model release still waits for a provider call after {BudgetMs} ms.", (int)DisposeBudget.TotalMilliseconds);
        }
    }

    /// <summary>Runs a command on the thread pool (never inline on the caller's UI thread), serialised by the gate.</summary>
    private Task RunAsync(Func<Task> command, bool rejectWhenDisposed = true) =>
        Task.Run(() => RunCoreAsync(command, rejectWhenDisposed));

    private async Task RunCoreAsync(Func<Task> command, bool rejectWhenDisposed)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                if (rejectWhenDisposed)
                {
                    throw new ObjectDisposedException(nameof(AppController));
                }

                return;
            }

            if (!initialized)
            {
                initialized = true;
                Initialize();
            }

            await command().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private void Initialize()
    {
        try
        {
            settings = settingsStore.Load() ?? new AppSettings();
        }
        catch (Exception ex)
        {
            logger.LogWarning("Settings could not be read ({Error}); using defaults.", ex.GetType().Name);
            settings = new AppSettings();
        }

        Publish(s => s with { Mode = settings.Captions.Mode, OverlayLocked = settings.Overlay.Locked });
        PublishIdle();
    }

    /// <summary>
    /// Off when the speech model is on disk, otherwise SetupRequired. Readiness is read before taking the state lock,
    /// so no file access or external code runs under it.
    /// </summary>
    private void PublishIdle(bool clearDownload = false)
    {
        string asrId = settings.Asr.ModelId;
        bool ready = IsReady(asrId);
        Publish(s =>
        {
            AppState idle = ready
                ? s with { Status = AppStatus.Off, Issue = null, TranslationIssue = null }
                : s with { Status = AppStatus.SetupRequired, Issue = AppIssue.For(AppIssueCode.ModelMissing, asrId), TranslationIssue = null };
            return clearDownload ? idle with { Download = null } : idle;
        });
    }

    private async Task StartCoreAsync()
    {
        if (session is { } running)
        {
            if (running.Paused)
            {
                await ResumeCoreAsync().ConfigureAwait(false);
            }
            else if (State.Status == AppStatus.Error)
            {
                await RestartCoreAsync().ConfigureAwait(false);
            }

            return;
        }

        if (download is { SpeechPending: true })
        {
            return;
        }

        string asrId = settings.Asr.ModelId;
        switch (Readiness(asrId))
        {
            case ModelReadiness.Ready:
                break;
            case ModelReadiness.Corrupt:
                PublishError(AppIssue.For(AppIssueCode.ModelCorrupt, asrId));
                return;
            default:
                Publish(s => s with { Status = AppStatus.SetupRequired, Issue = AppIssue.For(AppIssueCode.ModelMissing, asrId), TranslationIssue = null });
                return;
        }

        Publish(s => s with { Status = AppStatus.Loading, Issue = null, TranslationIssue = null });
        CancellationToken token = operation.Token;
        LoadedTranscriber asr;
        try
        {
            asr = await transcribers.LoadAsync(asrId, Clone(settings).Compute, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            PublishIdle();
            return;
        }
        catch (Exception ex)
        {
            AppIssueCode code = ex is ControllerIssueException typed ? typed.Code : AppIssueCode.ModelLoadFailed;
            logger.LogWarning("Speech model load failed: {Code} ({Error}).", code, ex.GetType().Name);
            PublishError(AppIssue.For(code, asrId));
            return;
        }

        if (asr.UpdatedProbe is { } probe)
        {
            settings.Compute.GpuProbe = probe;
            Save();
        }

        var created = new Session(asr, AsrKey(settings), SuggestSmallerModel(asrId));
        session = created;
        try
        {
            await BuildPipelineAsync(created, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await EndSessionAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException && token.IsCancellationRequested)
            {
                PublishIdle();
                return;
            }

            AppIssueCode code = ex is ControllerIssueException typed ? typed.Code : AppIssueCode.AudioDeviceLost;
            logger.LogWarning("Captions could not start: {Code} ({Error}).", code, ex.GetType().Name);
            PublishError(AppIssue.For(code));
        }
    }

    /// <summary>Loads the translator the settings ask for, opens the source and starts a pipeline.</summary>
    private async Task BuildPipelineAsync(Session s, CancellationToken token)
    {
        CaptionPipelineOptions options = CaptionPipelineOptions.FromSettings(settings) with { CellsPerLine = cellsPerLine };
        TranslatorKind? kind = options.Translator;
        s.TranslationIssue = null;
        if (options.SourceLanguage is { } spoken && string.Equals(spoken, options.TargetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            kind = null;
        }

        if (kind == TranslatorKind.Local)
        {
            string? missing = null;
            foreach (string pack in TranslationPacks.Required(settings.Translation.ModelId, options.SourceLanguage, options.TargetLanguage, catalog))
            {
                if (!IsReady(pack))
                {
                    missing = pack;
                    break;
                }
            }

            if (missing is not null)
            {
                s.TranslationIssue = AppIssue.For(AppIssueCode.TranslationModelMissing, missing);
                kind = null;
            }
        }

        if (kind is { } translatorKind)
        {
            try
            {
                LoadedTranslator loaded = await translators.LoadAsync(translatorKind, Clone(settings), options.SourceLanguage, token).ConfigureAwait(false);
                if (translatorKind == TranslatorKind.Local)
                {
                    s.Local = loaded;
                }
                else
                {
                    s.Remote = loaded;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppIssueCode code = ex is ControllerIssueException typed ? typed.Code
                    : translatorKind == TranslatorKind.Remote ? AppIssueCode.EndpointUnreachable : AppIssueCode.TranslationFailed;
                logger.LogWarning("Translator unavailable: {Code} ({Error}); showing source captions.", code, ex.GetType().Name);
                s.TranslationIssue = AppIssue.For(code);
                kind = null;
            }
        }

        options = options with { Translator = kind };
        s.Options = options;
        s.TranslationKey = TranslationKey(settings);
        s.SourceKey = SourceKey(settings);
        token.ThrowIfCancellationRequested();

        ObservedAudioSource source = OpenSource();
        ICaptionPipeline pipeline;
        try
        {
            pipeline = pipelines.Create(s.Asr.Transcriber, options, s.Local?.Translator, s.Remote?.Translator, Clone(settings).History);
        }
        catch
        {
            await SafeDisposeAsync(source).ConfigureAwait(false);
            throw;
        }

        long current;
        lock (stateGate)
        {
            current = ++epoch;
        }

        s.Pipeline = pipeline;
        s.Source = source;
        pipeline.StateChanged += pipelineState => OnPipelineState(s, current, pipelineState);
        Publish(st => st with { TranslationIssue = s.TranslationIssue });
        RaisePresenterChanged(pipeline.Presenter);
        await pipeline.StartAsync(source, title: null).ConfigureAwait(false);
    }

    private ObservedAudioSource OpenSource()
    {
        try
        {
            return new ObservedAudioSource(sources.Create(Clone(settings).Audio));
        }
        catch (Exception ex)
        {
            throw new ControllerIssueException(SafeClassify(ex), "The audio source could not be opened.", ex);
        }
    }

    private async Task StopCoreAsync()
    {
        CancelDownload();
        await EndSessionAsync().ConfigureAwait(false);
        PublishIdle(clearDownload: true);
    }

    private async Task PauseCoreAsync()
    {
        if (session is not { Paused: false, Pipeline: { } pipeline } s)
        {
            return;
        }

        await pipeline.PauseAsync().ConfigureAwait(false);
        s.Paused = true;
        Publish(st => st with { Status = AppStatus.Paused, Issue = null });
    }

    private async Task ResumeCoreAsync()
    {
        if (session is not { Paused: true } s)
        {
            return;
        }

        s.Paused = false;
        if (s.PendingReload)
        {
            await RestartCoreAsync().ConfigureAwait(false);
            return;
        }

        if (s.PendingRebuild)
        {
            await RebuildPipelineAsync(s).ConfigureAwait(false);
            return;
        }

        if (s.Pipeline is { } pipeline)
        {
            await pipeline.ResumeAsync().ConfigureAwait(false);
        }
    }

    private async Task RestartCoreAsync()
    {
        await EndSessionAsync().ConfigureAwait(false);
        PublishIdle();
        await StartCoreAsync().ConfigureAwait(false);
    }

    private async Task RebuildPipelineAsync(Session s)
    {
        s.PendingRebuild = false;
        Task drained = await TearDownPipelineAsync(s).ConfigureAwait(false);
        await ReleaseAfterAsync(drained, s.Local, s.Remote).ConfigureAwait(false);
        s.Local = null;
        s.Remote = null;
        CancellationToken token = operation.Token;
        try
        {
            await BuildPipelineAsync(s, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await EndSessionAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException && token.IsCancellationRequested)
            {
                PublishIdle();
                return;
            }

            AppIssueCode code = ex is ControllerIssueException typed ? typed.Code : AppIssueCode.AudioDeviceLost;
            PublishError(AppIssue.For(code));
        }
    }

    private async Task ApplySettingsCoreAsync(AppSettings next)
    {
        if (string.Equals(SettingsJson.Serialize(next), SettingsJson.Serialize(settings), StringComparison.Ordinal))
        {
            return;
        }

        string sourceBefore = SourceKey(settings);
        settings = next;
        Save();
        Publish(s => s with { Mode = next.Captions.Mode, OverlayLocked = next.Overlay.Locked });

        if (session is not { } s)
        {
            AppState now = State;
            if (now.Status is AppStatus.Off or AppStatus.SetupRequired)
            {
                PublishIdle();
            }
            else if (now is { Status: AppStatus.Error, Issue.Fix: AppFixAction.ChooseAudioSource } &&
                !string.Equals(SourceKey(next), sourceBefore, StringComparison.Ordinal))
            {
                // The user followed the fix: try the new source right away.
                await StartCoreAsync().ConfigureAwait(false);
            }

            return;
        }

        if (!string.Equals(AsrKey(next), s.AsrKey, StringComparison.Ordinal))
        {
            if (s.Paused)
            {
                s.PendingReload = true;
                return;
            }

            await EndSessionAsync().ConfigureAwait(false);
            PublishIdle();
            if (IsReady(next.Asr.ModelId))
            {
                await StartCoreAsync().ConfigureAwait(false);
            }
            else
            {
                await DownloadCoreAsync().ConfigureAwait(false);
            }

            return;
        }

        if (!string.Equals(TranslationKey(next), s.TranslationKey, StringComparison.Ordinal))
        {
            if (s.Paused)
            {
                s.PendingRebuild = true;
                return;
            }

            await RebuildPipelineAsync(s).ConfigureAwait(false);
            return;
        }

        if (s.Pipeline is not { } pipeline)
        {
            return;
        }

        if (!string.Equals(SourceKey(next), s.SourceKey, StringComparison.Ordinal))
        {
            ObservedAudioSource replacement;
            try
            {
                replacement = OpenSource();
            }
            catch (ControllerIssueException ex)
            {
                await EndSessionAsync().ConfigureAwait(false);
                PublishError(AppIssue.For(ex.Code));
                return;
            }

            ObservedAudioSource? old = s.Source;
            s.Source = replacement;
            s.SourceKey = SourceKey(next);
            await pipeline.SwapSourceAsync(replacement).ConfigureAwait(false);
            if (old is not null)
            {
                await SafeDisposeAsync(old).ConfigureAwait(false);
            }
        }

        CaptionPipelineOptions options = CaptionPipelineOptions.FromSettings(next) with
        {
            CellsPerLine = cellsPerLine,
            Translator = s.Options.Translator,
        };
        if (options != s.Options)
        {
            s.Options = options;
            await pipeline.ApplyOptionsAsync(options).ConfigureAwait(false);
        }
    }

    private async Task DownloadCoreAsync()
    {
        if (download is not null)
        {
            return;
        }

        string asrId = settings.Asr.ModelId;
        bool speechMissing = !IsReady(asrId);
        if (speechMissing && !LicenceAccepted(asrId))
        {
            Publish(s => s with { Status = AppStatus.SetupRequired, Issue = AppIssue.For(AppIssueCode.ModelMissing, asrId) });
            return;
        }

        List<string> batch = speechMissing ? [asrId] : [];
        if (settings.Translation.Provider == TranslationProvider.Local)
        {
            string? spoken = CaptionPipelineOptions.FromSettings(settings).SourceLanguage;
            foreach (string pack in TranslationPacks.Required(settings.Translation.ModelId, spoken, settings.Languages.Target, catalog))
            {
                if (!IsReady(pack) && Readiness(pack) != ModelReadiness.Unavailable && LicenceAccepted(pack))
                {
                    batch.Add(pack);
                }
            }
        }

        if (batch.Count == 0)
        {
            await StartCoreAsync().ConfigureAwait(false);
            return;
        }

        var job = new DownloadJob(batch, speechMissing, CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
        download = job;
        DownloadStatus initial = new(batch[0], 1, batch.Count, ModelDownloadPhase.Starting, 0, catalog.FindById(batch[0])?.TotalBytes ?? 0, 0, null);
        if (speechMissing)
        {
            Publish(s => s with { Status = AppStatus.Downloading, Issue = null, Download = initial });
        }
        else
        {
            Publish(s => s with { Download = initial });
        }

        Track(Task.Run(() => RunDownloadAsync(job)));
    }

    private async Task RunDownloadAsync(DownloadJob job)
    {
        for (int i = 0; i < job.Batch.Count; i++)
        {
            string id = job.Batch[i];
            bool speech = job.SpeechPending && i == 0;
            var progress = new DownloadProgress(this, job, i);
            Exception? failure = null;
            try
            {
                await models.DownloadAsync(id, progress, job.Cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (!await EnterAsync().ConfigureAwait(false))
            {
                return;
            }

            try
            {
                if (download != job)
                {
                    job.Cancellation.Dispose();
                    return;
                }

                if (failure is not null)
                {
                    FinishDownloadWithFailure(job, id, speech, failure);
                    return;
                }

                if (speech)
                {
                    job.SpeechPending = false;
                    Publish(s => s with { Download = null });
                    await StartCoreAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        if (!await EnterAsync().ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (download != job)
            {
                job.Cancellation.Dispose();
                return;
            }

            download = null;
            job.Active = false;
            job.Cancellation.Dispose();
            Publish(s => s with { Download = null });
            if (session is { TranslationIssue.Code: AppIssueCode.TranslationModelMissing } s)
            {
                if (s.Paused)
                {
                    s.PendingRebuild = true;
                }
                else
                {
                    await RebuildPipelineAsync(s).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void FinishDownloadWithFailure(DownloadJob job, string id, bool speech, Exception failure)
    {
        download = null;
        job.Active = false;
        job.Cancellation.Dispose();
        if (failure is OperationCanceledException)
        {
            if (speech)
            {
                PublishIdle(clearDownload: true);
            }
            else
            {
                Publish(s => s with { Download = null });
            }

            return;
        }

        AppIssueCode code = failure is ModelDownloadException typed
            ? typed.Kind switch
            {
                ModelDownloadErrorKind.InsufficientDiskSpace or ModelDownloadErrorKind.DiskFull => AppIssueCode.DiskFull,
                ModelDownloadErrorKind.LicenceNotAccepted or ModelDownloadErrorKind.NotPublished => AppIssueCode.ModelMissing,
                _ => AppIssueCode.DownloadFailed,
            }
            : AppIssueCode.DownloadFailed;
        logger.LogWarning("Model download stopped: {Code} ({Error}).", code, failure.GetType().Name);

        if (speech)
        {
            Publish(s => code == AppIssueCode.ModelMissing
                ? s with { Status = AppStatus.SetupRequired, Issue = AppIssue.For(code, id), Download = null }
                : s with { Status = AppStatus.Error, Issue = AppIssue.For(code, id), Download = null });
            return;
        }

        AppIssue badge = AppIssue.For(code == AppIssueCode.ModelMissing ? AppIssueCode.TranslationModelMissing : code, id);
        if (session is { } s)
        {
            s.TranslationIssue = badge;
        }

        Publish(st => st with { Download = null, TranslationIssue = session is null ? st.TranslationIssue : badge });
    }

    private async Task UseSmallerModelCoreAsync()
    {
        if (SuggestSmallerModel(settings.Asr.ModelId) is not { } smaller)
        {
            return;
        }

        AppSettings next = Clone(settings);
        next.Asr.ModelId = smaller;
        bool wasActive = session is not null;
        await ApplySettingsCoreAsync(next).ConfigureAwait(false);
        if (!wasActive)
        {
            await (IsReady(smaller) ? StartCoreAsync() : DownloadCoreAsync()).ConfigureAwait(false);
        }
    }

    /// <summary>The largest published speech model smaller than <paramref name="current"/>, preferring one on disk.</summary>
    private string? SuggestSmallerModel(string current)
    {
        long currentBytes = catalog.FindById(current)?.TotalBytes ?? long.MaxValue;
        string? installed = null;
        string? any = null;
        long installedBytes = -1;
        long anyBytes = -1;
        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            long bytes = entry.TotalBytes;
            if (!entry.IsPublished || bytes >= currentBytes)
            {
                continue;
            }

            if (bytes > anyBytes)
            {
                (any, anyBytes) = (entry.Id, bytes);
            }

            if (bytes > installedBytes && IsReady(entry.Id))
            {
                (installed, installedBytes) = (entry.Id, bytes);
            }
        }

        return installed ?? any;
    }

    /// <summary>Maps a pipeline snapshot to the app state. Runs on the pipeline worker; never blocks.</summary>
    private void OnPipelineState(Session s, long pipelineEpoch, CaptionPipelineState pipelineState)
    {
        if (pipelineState.Status == CaptionPipelineStatus.Stopped)
        {
            return;
        }

        AppIssue? translation = pipelineState.TranslationIssue is { } reason
            ? AppIssue.For(MapTranslation(reason, s.Options.Translator))
            : s.TranslationIssue;
        (AppStatus status, AppIssue? issue) = pipelineState.Status switch
        {
            CaptionPipelineStatus.Listening => (AppStatus.Listening, (AppIssue?)null),
            CaptionPipelineStatus.Silence => (AppStatus.Silence, null),
            CaptionPipelineStatus.Paused => (AppStatus.Paused, null),
            CaptionPipelineStatus.Slow => (AppStatus.Slow, AppIssue.For(AppIssueCode.SlowDecoding, s.SmallerModel)),
            CaptionPipelineStatus.SourceEnded => (AppStatus.Silence, AppIssue.For(AppIssueCode.SourceEnded)),
            _ => (AppStatus.Error, AppIssue.For(MapPipelineError(s, pipelineState.Error))),
        };

        if (issue is { Code: not AppIssueCode.SlowDecoding and not AppIssueCode.SourceEnded } error)
        {
            logger.LogInformation("Captions report {Code}.", error.Code);
        }

        Publish(st => st with { Status = status, Issue = issue, TranslationIssue = translation }, pipelineEpoch);
    }

    private AppIssueCode MapPipelineError(Session s, CaptionPipelineError error) => error switch
    {
        CaptionPipelineError.TranscriptionFailed => AppIssueCode.TranscriptionFailed,
        CaptionPipelineError.HistoryFailed => AppIssueCode.HistoryUnavailable,
        _ when s.Source?.Failure is { } failure => SafeClassify(failure),
        CaptionPipelineError.SourceUnreadable => AppIssueCode.FileUnreadable,
        _ => AppIssueCode.AudioDeviceLost,
    };

    private static AppIssueCode MapTranslation(TranslationUnavailableReason reason, TranslatorKind? kind) => reason switch
    {
        TranslationUnavailableReason.InvalidOutput => AppIssueCode.TranslationRejected,
        _ when kind == TranslatorKind.Remote => AppIssueCode.EndpointUnreachable,
        _ => AppIssueCode.TranslationFailed,
    };

    private AppIssueCode SafeClassify(Exception failure)
    {
        try
        {
            return sources.Classify(failure);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Audio failure classification failed ({Error}).", ex.GetType().Name);
            return AppIssueCode.AudioDeviceLost;
        }
    }

    /// <summary>Stops the pipeline and source and releases every engine of the session.</summary>
    private async Task EndSessionAsync()
    {
        if (session is not { } s)
        {
            return;
        }

        session = null;
        Task drained = await TearDownPipelineAsync(s).ConfigureAwait(false);
        await ReleaseAfterAsync(drained, s.Local, s.Remote, s.Asr).ConfigureAwait(false);
    }

    /// <summary>Stops and disposes the pipeline and its source; returns the provider-drain task (bounded wait done).</summary>
    private async Task<Task> TearDownPipelineAsync(Session s)
    {
        lock (stateGate)
        {
            epoch++;
        }

        ICaptionPipeline? pipeline = s.Pipeline;
        ObservedAudioSource? source = s.Source;
        s.Pipeline = null;
        s.Source = null;
        if (pipeline is null)
        {
            if (source is not null)
            {
                await SafeDisposeAsync(source).ConfigureAwait(false);
            }

            return Task.CompletedTask;
        }

        RaisePresenterChanged(null);
        Task drained = Task.CompletedTask;
        try
        {
            await pipeline.StopAsync().ConfigureAwait(false);
            drained = pipeline.WhenProviderCallsDrained();
            await drained.WaitAsync(DrainBudget).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("A provider call is still running; its model is released when it returns.");
        }
        catch (Exception ex)
        {
            logger.LogWarning("The pipeline did not stop cleanly ({Error}).", ex.GetType().Name);
        }

        await SafeDisposeAsync(pipeline).ConfigureAwait(false);
        if (source is not null)
        {
            await SafeDisposeAsync(source).ConfigureAwait(false);
        }

        return drained;
    }

    /// <summary>Releases engines now, or after <paramref name="drained"/> on a tracked background task.</summary>
    private async Task ReleaseAfterAsync(Task drained, params IAsyncDisposable?[] engines)
    {
        if (drained.IsCompleted)
        {
            await ReleaseAsync(engines).ConfigureAwait(false);
            return;
        }

        Track(drained.ContinueWith(_ => ReleaseAsync(engines), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default).Unwrap());
    }

    private async Task ReleaseAsync(IAsyncDisposable?[] engines)
    {
        foreach (IAsyncDisposable? engine in engines)
        {
            if (engine is not null)
            {
                await SafeDisposeAsync(engine).ConfigureAwait(false);
            }
        }
    }

    private async Task SafeDisposeAsync(IAsyncDisposable disposable)
    {
        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Releasing {Component} failed ({Error}).", disposable.GetType().Name, ex.GetType().Name);
        }
    }

    private void Track(Task task)
    {
        if (task.IsCompleted)
        {
            return;
        }

        lock (backgroundGate)
        {
            background.RemoveAll(static t => t.IsCompleted);
            background.Add(task);
        }

        _ = task.ContinueWith(
            t => logger.LogWarning("Background work failed ({Error}).", t.Exception?.InnerException?.GetType().Name),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Enters the command gate from background work; false once the controller is disposed.</summary>
    private async Task<bool> EnterAsync()
    {
        try
        {
            await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (disposed)
        {
            gate.Release();
            return false;
        }

        return true;
    }

    private void CancelOperation()
    {
        // Not disposed: it owns no timer or wait handle, and a command may still read its token.
        Interlocked.Exchange(ref operation, new CancellationTokenSource()).Cancel();
    }

    private void CancelDownload()
    {
        if (download is not { } job)
        {
            return;
        }

        download = null;
        job.Active = false;
        job.Cancellation.Cancel();
        if (job.SpeechPending)
        {
            PublishIdle(clearDownload: true);
        }
        else
        {
            Publish(s => s with { Download = null });
        }
    }

    private void TryDelete(string modelId)
    {
        try
        {
            models.Delete(modelId);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Removing a damaged model failed ({Error}).", ex.GetType().Name);
        }
    }

    private void Save()
    {
        try
        {
            settingsStore.Save(settings);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Settings could not be saved ({Error}).", ex.GetType().Name);
        }
    }

    private void PublishError(AppIssue issue) =>
        Publish(s => s with { Status = AppStatus.Error, Issue = issue });

    /// <summary>Applies <paramref name="change"/> and raises <see cref="StateChanged"/> outside the lock when it changed anything.</summary>
    /// <param name="requiredEpoch">When set, the change applies only while that pipeline is still the current one.</param>
    private void Publish(Func<AppState, AppState> change, long? requiredEpoch = null)
    {
        AppState next;
        lock (stateGate)
        {
            if (requiredEpoch is { } required && required != epoch)
            {
                return;
            }

            AppState candidate = change(state) with { Version = state.Version };
            if (candidate == state)
            {
                return;
            }

            next = candidate with { Version = state.Version + 1 };
            state = next;
        }

        try
        {
            StateChanged?.Invoke(next);
        }
        catch (Exception ex)
        {
            logger.LogWarning("A state subscriber failed ({Error}).", ex.GetType().Name);
        }
    }

    private void RaisePresenterChanged(CaptionPresenter? presenter)
    {
        try
        {
            PresenterChanged?.Invoke(presenter);
        }
        catch (Exception ex)
        {
            logger.LogWarning("A presenter subscriber failed ({Error}).", ex.GetType().Name);
        }
    }

    private ModelReadiness Readiness(string modelId)
    {
        try
        {
            return models.GetReadiness(modelId);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Model check failed ({Error}).", ex.GetType().Name);
            return ModelReadiness.Missing;
        }
    }

    private bool IsReady(string modelId) => Readiness(modelId) == ModelReadiness.Ready;

    private bool LicenceAccepted(string modelId) =>
        catalog.FindById(modelId) is { } entry && new LicenceAcceptanceStore(settings).HasAccepted(entry);

    private static AppSettings Clone(AppSettings source) => SettingsJson.Deserialize(SettingsJson.Serialize(source));

    private static string AsrKey(AppSettings s) => $"{s.Asr.ModelId}|{s.Compute.Mode}";

    private static string TranslationKey(AppSettings s)
    {
        TranslationSettings t = s.Translation;
        return $"{t.Provider}|{t.ModelId}|{t.ConsentGiven}|{t.Endpoint.BaseUrl}|{t.Endpoint.Model}|{s.Languages.Source}|{s.Languages.Target}";
    }

    private static string SourceKey(AppSettings s)
    {
        AudioSettings a = s.Audio;
        return $"{a.Source}|{a.DeviceId}|{a.ProcessId}|{a.ProcessName}|{a.IncludeChildren}";
    }

    /// <summary>One "subtitles on" session: the loaded engines and the pipeline built on them.</summary>
    private sealed class Session(LoadedTranscriber asr, string asrKey, string? smallerModel)
    {
        public LoadedTranscriber Asr { get; } = asr;

        public string AsrKey { get; } = asrKey;

        /// <summary>The slow hint's suggestion, computed once per session (not on the pipeline worker).</summary>
        public string? SmallerModel { get; } = smallerModel;

        public LoadedTranslator? Local { get; set; }

        public LoadedTranslator? Remote { get; set; }

        public ICaptionPipeline? Pipeline { get; set; }

        public ObservedAudioSource? Source { get; set; }

        public CaptionPipelineOptions Options { get; set; } = new();

        public string TranslationKey { get; set; } = "";

        public string SourceKey { get; set; } = "";

        /// <summary>Why translation is off for the whole session (missing pack, translator failed to load).</summary>
        public AppIssue? TranslationIssue { get; set; }

        public bool Paused { get; set; }

        public bool PendingReload { get; set; }

        public bool PendingRebuild { get; set; }
    }

    private sealed class DownloadJob(List<string> batch, bool speechPending, CancellationTokenSource cancellation)
    {
        public IReadOnlyList<string> Batch { get; } = batch;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        /// <summary>The speech model is the first item and not installed yet (status Downloading).</summary>
        public bool SpeechPending { get; set; } = speechPending;

        private volatile bool active = true;

        public bool Active
        {
            get => active;
            set => active = value;
        }
    }

    /// <summary>Publishes download progress synchronously on the downloader's thread (no context capture).</summary>
    private sealed class DownloadProgress(AppController owner, DownloadJob job, int index) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value)
        {
            if (!job.Active)
            {
                return;
            }

            var status = new DownloadStatus(
                job.Batch[index], index + 1, job.Batch.Count, value.Phase, value.BytesDownloaded, value.TotalBytes,
                value.BytesPerSecond, value.EstimatedRemaining);
            owner.Publish(s => s with { Download = status });
        }
    }
}
