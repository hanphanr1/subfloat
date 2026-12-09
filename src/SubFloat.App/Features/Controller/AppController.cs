using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.Core.Asr;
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
/// Threading: every command is asynchronous, runs its work on the thread pool (never on the caller's thread) and never
/// blocks the caller, and commands run one at a time in strict arrival order (a serial queue). Commands are idempotent:
/// starting a running session, pausing a paused one, or setting the current mode does nothing.
/// <see cref="StopAsync"/> and <see cref="DisposeAsync"/> cancel a load in progress the moment they are called, and a
/// start queued before them is skipped without loading anything, so they never wait for a model to load.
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
/// on a background task, never a command. Pausing keeps the model (resume is instant). The controller owns no loop and,
/// while captions are off or paused, no timer: idle cost is zero (the session health log arms one 30 s timer only while
/// captions run, see <see cref="CaptionSessionLog"/>). Bounds: one session, one download batch (at most one speech model plus two packs), and
/// a fixed set of issue codes; states carry ids and numbers only, never transcript text, paths or exception messages.
/// </para>
/// <para>
/// Speed: when the pipeline reports Slow with a recent decode real-time factor above
/// <see cref="AutoDowngradeRealTimeFactor"/> and a faster speech model is installed, the controller switches to it on
/// its command queue (never on the pipeline worker or the UI thread), saves the choice and logs it. Each model is left
/// at most once per run, switches are at least <see cref="AutoDowngradeCooldown"/> apart and never go back up, so
/// they cannot oscillate. Without a faster model installed, Slow carries the one-click fix to get one.
/// </para>
/// </remarks>
public sealed class AppController : IAsyncDisposable
{
    /// <summary>How long stop waits for in-flight decodes before releasing the model on a background task instead.</summary>
    public static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(2);

    /// <summary>Sustained decode real-time factor above which an installed faster speech model is switched to.</summary>
    public const double AutoDowngradeRealTimeFactor = 0.8;

    /// <summary>Minimum time between two automatic model switches, so a fresh model gets a fair measurement.</summary>
    public static readonly TimeSpan AutoDowngradeCooldown = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan DisposeBudget = TimeSpan.FromSeconds(4);

    private readonly IControllerSettings settingsStore;
    private readonly IModelInventory models;
    private readonly ModelCatalog catalog;
    private readonly ITranscriberFactory transcribers;
    private readonly ITranslatorFactory translators;
    private readonly IAudioSourceFactory sources;
    private readonly ICaptionPipelineFactory pipelines;
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly Action<bool>? releaseMemory;
    private readonly HardwareProfile? hardware;
    private readonly IProcessPowerThrottling? powerThrottling;
    private readonly ISecretStore? secrets;

    // Command queue: commands run one after another in arrival order. A stop or dispose bumps `stopEpoch` when it is
    // queued; a command queued before that bump finds its operation cancelled and skips any load or download.
    private readonly Lock queueGate = new();
    private Task tail = Task.CompletedTask;
    private long stopEpoch;
    private Operation? running;

    // Command state: changed only while holding `gate` (commands, and the download task between model files).
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private AppSettings settings = new();
    private bool initialized;
    private bool disposed;
    private Session? session;
    private DownloadJob? download;
    private int cellsPerLine = new CaptionPipelineOptions().CellsPerLine;

    // Automatic speech-model downgrades: each model is left at most once per run of the app, and never upgraded
    // automatically, so switches cannot ping-pong. Bounded by the number of speech models in the catalog.
    private readonly HashSet<string> autoDowngradedFrom = new(StringComparer.Ordinal);
    private long? lastAutoDowngrade;

    // The streaming English model failed to load in this run: English captions use Whisper until it is downloaded again.
    private bool streamingFailed;

    // The spoken language an auto-detect session identified in this run (once): English locks captions to the
    // streaming model while the source stays auto-detect. Cleared when the languages change.
    private string? detectedSource;

    // The operation of the command holding `gate`: cancelled by a later stop or dispose, and when the controller ends.
    private CancellationToken operationToken;
    private long operationTicket;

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
        ILogger<AppController>? logger = null,
        TimeProvider? time = null,
        Action<bool>? releaseMemory = null,
        HardwareProfile? hardware = null,
        IProcessPowerThrottling? powerThrottling = null,
        ISecretStore? secrets = null)
    {
        settingsStore = settings ?? throw new ArgumentNullException(nameof(settings));
        this.models = models ?? throw new ArgumentNullException(nameof(models));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.transcribers = transcribers ?? throw new ArgumentNullException(nameof(transcribers));
        this.translators = translators ?? throw new ArgumentNullException(nameof(translators));
        this.sources = sources ?? throw new ArgumentNullException(nameof(sources));
        this.pipelines = pipelines ?? throw new ArgumentNullException(nameof(pipelines));
        this.logger = logger ?? NullLogger<AppController>.Instance;
        this.time = time ?? TimeProvider.System;
        this.releaseMemory = releaseMemory;
        this.hardware = hardware;
        this.powerThrottling = powerThrottling;
        this.secrets = secrets;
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
    public Task StopAsync() => Enqueue(StopCoreAsync, rejectWhenDisposed: false, stops: true);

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
    /// An online translation key was saved or removed. Recomputes <see cref="AppState.OfflineTranslation"/> for the
    /// running session at once, without waiting for a settings change.
    /// </summary>
    public Task RefreshOnlineKeyAsync() => RunAsync(() =>
    {
        bool offline = session is { Pipeline: not null } s && s.Options.Translator == TranslatorKind.Local && !HasOnlineKey();
        Publish(st => st with { OfflineTranslation = offline });
        return Task.CompletedTask;
    });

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
                    string id = State.Issue?.ModelId ?? SpeechModel(settings);
                    await StopCoreAsync().ConfigureAwait(false);
                    TryDelete(id);
                    if (AsrModelAdvisor.IsStreaming(id))
                    {
                        // A fresh copy gets a fresh chance.
                        streamingFailed = false;
                    }

                    await DownloadCoreAsync().ConfigureAwait(false);
                    break;
                case AppFixAction.UseSmallerModel:
                    handled = SuggestSmallerModel(CurrentSpeechModel()) is not null;
                    await UseSmallerModelCoreAsync().ConfigureAwait(false);
                    break;
            }
        }).ConfigureAwait(false);
        return handled;
    }

    public async ValueTask DisposeAsync()
    {
        // Cancel first: a load in progress or queued, and the download, end now instead of after the queue drains.
        // The cancel runs on the thread pool so no cancellation callback runs on the caller's thread.
        ThreadPool.UnsafeQueueUserWorkItem(static cts => cts.Cancel(), lifetime, preferLocal: false);
        await Enqueue(async () =>
        {
            disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }, rejectWhenDisposed: false, stops: true, initialize: false).ConfigureAwait(false);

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

    private Task RunAsync(Func<Task> command, bool rejectWhenDisposed = true) =>
        Enqueue(command, rejectWhenDisposed, stops: false);

    /// <summary>
    /// Queues <paramref name="command"/> behind every command queued before it. Nothing runs on the caller's thread:
    /// the command starts on the thread pool once its predecessor has finished (failed or not). A stopping command
    /// cancels the running operation at once and supersedes every command already queued.
    /// </summary>
    private Task Enqueue(Func<Task> command, bool rejectWhenDisposed, bool stops, bool initialize = true)
    {
        Operation? cancel = null;
        Task queued;
        lock (queueGate)
        {
            if (stops)
            {
                stopEpoch++;
                cancel = running;
                if (cancel is not null)
                {
                    cancel.Users++; // Kept alive until the cancel below has run.
                }
            }

            queued = RunQueuedAsync(tail, command, stopEpoch, rejectWhenDisposed, initialize);
            tail = queued;
        }

        if (cancel is not null)
        {
            // Off the caller's thread: cancellation callbacks of the load must not run on the UI thread.
            ThreadPool.UnsafeQueueUserWorkItem(static state => state.owner.CancelAndRelease(state.op), (owner: this, op: cancel), preferLocal: false);
        }

        return queued;
    }

    private async Task RunQueuedAsync(Task previous, Func<Task> command, long ticket, bool rejectWhenDisposed, bool initialize)
    {
        // Always continue on the thread pool: never inline on the caller's (UI) thread, never on its context.
        await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.SuppressThrowing);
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

            if (initialize && !initialized)
            {
                initialized = true;
                Initialize();
            }

            BeginOperation(ticket);
            try
            {
                await command().ConfigureAwait(false);
            }
            finally
            {
                EndOperation();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Opens the cancellable operation of the work holding <c>gate</c>. It is born cancelled when a stop or dispose was
    /// queued after <paramref name="ticket"/> was taken, or when the controller is ending.
    /// </summary>
    private void BeginOperation(long ticket)
    {
        var op = new Operation(CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
        lock (queueGate)
        {
            if (ticket != stopEpoch)
            {
                op.Source.Cancel(); // No callbacks are registered yet: nothing external runs under the lock.
            }

            running = op;
        }

        operationToken = op.Source.Token;
        operationTicket = ticket;
    }

    private void EndOperation()
    {
        Operation? op;
        lock (queueGate)
        {
            op = running;
            running = null;
        }

        operationToken = CancellationToken.None;
        if (op is not null)
        {
            Release(op);
        }
    }

    private void CancelAndRelease(Operation op)
    {
        op.Source.Cancel(); // Still alive: this cancel holds a use, so no dispose can race it.
        Release(op);
    }

    /// <summary>Drops one use; the last one disposes the source, which unregisters it from <c>lifetime</c>.</summary>
    private void Release(Operation op)
    {
        bool last;
        lock (queueGate)
        {
            last = --op.Users == 0;
        }

        if (last)
        {
            op.Source.Dispose();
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

        if (FirstRunDefaults.PreferStreaming(settings, InstalledStreamingModel(settings)))
        {
            // Older versions preselected auto-detect, which never reaches the realtime model.
            logger.LogInformation("Source language set to English (was auto-detect, never chosen): the streaming English model is installed.");
            Save();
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
        string asrId = SpeechModel(settings);
        bool ready = IsReady(asrId);
        Publish(s =>
        {
            AppState idle = ready
                ? s with { Status = AppStatus.Off, Issue = null, TranslationIssue = null, OfflineTranslation = false }
                : s with
                {
                    Status = AppStatus.SetupRequired,
                    Issue = AppIssue.For(AppIssueCode.ModelMissing, asrId),
                    TranslationIssue = null,
                    OfflineTranslation = false,
                };
            return clearDownload ? idle with { Download = null } : idle;
        });
    }

    private async Task StartCoreAsync()
    {
        if (operationToken.IsCancellationRequested)
        {
            // A stop or dispose was queued after this command: load nothing.
            return;
        }

        if (session is { } current)
        {
            if (current.Paused)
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

        string asrId = SpeechModel(settings);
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

        Publish(s => s with { Status = AppStatus.Loading, Issue = null, TranslationIssue = null, OfflineTranslation = false });
        CancellationToken token = operationToken;
        LoadedTranscriber asr;
        while (true)
        {
            long loadStarted = time.GetTimestamp();
            try
            {
                AppSettings snapshot = Clone(settings);
                IReadOnlyList<string>? hotwords = AsrModelAdvisor.IsStreaming(asrId)
                    ? HotwordList.Build(Glossary.Create(snapshot.Translation.Glossary))
                    : null;
                asr = await transcribers.LoadAsync(asrId, snapshot.Compute, hotwords, snapshot.Asr.Threads, token).ConfigureAwait(false);
                string backendSummary = AsrModelAdvisor.IsStreaming(asrId)
                    ? $"{asr.Backend} punct={(IsReady(AsrModelAdvisor.OnlinePunctuationEnglish) ? "loaded" : "missing")}"
                    : asr.Backend;
                logger.LogInformation("Speech model loaded: {ModelId} on {Backend} in {ElapsedMs} ms.",
                    asrId, backendSummary, ElapsedMs(loadStarted));
                break;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                PublishIdle();
                return;
            }
            catch (Exception ex)
            {
                AppIssueCode code = ex is ControllerIssueException typed ? typed.Code : AppIssueCode.ModelLoadFailed;
                if (AsrModelAdvisor.IsStreaming(asrId) && !streamingFailed)
                {
                    // Once per run: an installed Whisper model takes over at once. Without one, the error stays and its
                    // fix (retry, or download again) leads to a Whisper download or a fresh copy of the streaming model.
                    streamingFailed = true;
                    string fallback = SpeechModel(settings);
                    if (!AsrModelAdvisor.IsStreaming(fallback) && IsReady(fallback))
                    {
                        logger.LogWarning("Streaming speech model {ModelId} failed to load: {Code} ({Error}); using {FallbackModelId}.",
                            asrId, code, ex.GetType().Name, fallback);
                        asrId = fallback;
                        continue;
                    }
                }

                logger.LogWarning("Speech model load failed: {Code} ({Error}).", code, ex.GetType().Name);
                PublishError(AppIssue.For(code, asrId));
                return;
            }
        }

        if (asr.UpdatedProbe is { } probe)
        {
            settings.Compute.GpuProbe = probe;
            Save();
        }

        string? fasterInstalled = autoDowngradedFrom.Contains(asrId)
            ? null
            : AsrModelAdvisor.Faster(catalog, asrId, IsReady, installedOnly: true, settings.Languages.Source);
        var created = new Session(asr, asrId, AsrKey(settings), SuggestSmallerModel(asrId), fasterInstalled);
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
        CaptionPipelineOptions options = OptionsFor(settings) with { CellsPerLine = cellsPerLine };
        TranslatorKind? kind = options.Translator;
        if (kind is { } wanted && (wanted == TranslatorKind.Local ? s.Local : s.Remote) is not null)
        {
            // A rebuild that kept the loaded translator (same translation settings): reuse it and its badge.
            options = options with { Translator = s.Options.Translator };
            await StartPipelineAsync(s, options, token).ConfigureAwait(false);
            return;
        }

        s.TranslationIssue = null;
        if (options.SourceLanguage is { } spoken && string.Equals(spoken, options.TargetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            kind = null;
        }

        if (kind == TranslatorKind.Local)
        {
            string? missing = null;
            string selectedPack = OfflinePack(settings, IsReady(OfflineTranslationModelAdvisor.StandardPack));
            foreach (string pack in TranslationPacks.Required(
                settings.Translation.ModelId, options.SourceLanguage, options.TargetLanguage, catalog, selectedPack))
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
                logger.LogWarning("Translation pack {ModelId} is not installed; showing source captions.", missing);
                kind = null;
            }
        }

        if (kind is { } translatorKind)
        {
            try
            {
                long translatorStarted = time.GetTimestamp();
                LoadedTranslator loaded = await translators
                    .LoadAsync(translatorKind, Clone(settings), options.SourceLanguage, OnMiniMaxRegionResolved, token)
                    .ConfigureAwait(false);
                logger.LogInformation("Translator loaded: {TranslatorKind} {ModelId} ({SourceLanguage} to {TargetLanguage}) in {ElapsedMs} ms.",
                    translatorKind,
                    translatorKind == TranslatorKind.Local ? settings.Translation.ModelId : "endpoint",
                    options.SourceLanguage ?? LanguageSettings.AutoDetect,
                    options.TargetLanguage,
                    ElapsedMs(translatorStarted));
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

        await StartPipelineAsync(s, options with { Translator = kind }, token).ConfigureAwait(false);
    }

    private async Task StartPipelineAsync(Session s, CaptionPipelineOptions options, CancellationToken token)
    {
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

        bool streamingEngine = CaptionPipeline.UsesStreaming(s.Asr.Transcriber, options.SourceLanguage);
        logger.LogInformation("ASR engine active: {Engine} ({ModelId}); source {SourceLanguage}.",
            streamingEngine ? "StreamingZipformer" : "WindowedWhisper", s.AsrModelId,
            options.SourceLanguage ?? LanguageSettings.AutoDetect);
        s.CanLockToStreaming = !streamingEngine && options.SourceLanguage is null && !streamingFailed &&
            InstalledStreamingModel(settings) is not null;
        if (!streamingEngine && options.SourceLanguage is null)
        {
            logger.LogInformation(s.CanLockToStreaming
                ? "Auto-detect identifies the spoken language once; English switches to the streaming English model."
                : "Auto-detect runs on the windowed Whisper model; choose English (or install the streaming English model) for realtime captions.");
        }

        s.Pipeline = pipeline;
        s.Source = source;
        s.PipelineHandler = pipelineState => OnPipelineState(s, current, pipelineState);
        pipeline.StateChanged += s.PipelineHandler;
        bool offline = options.Translator == TranslatorKind.Local && !HasOnlineKey();
        Publish(st => st with { TranslationIssue = s.TranslationIssue, OfflineTranslation = offline });
        s.Log?.Dispose();
        s.Log = new CaptionSessionLog(logger, time, pipeline.GetMetrics, TranslatorLabel(options));
        logger.LogInformation(
            "Captions starting: source {SourceKind}, mode {Mode}, {SourceLanguage} to {TargetLanguage}, translator {Translator}, {CellsPerLine} cells per line, cpuAffinity={CpuAffinity}, processorCount={ProcessorCount}.",
            settings.Audio.Source,
            options.Mode,
            options.SourceLanguage ?? LanguageSettings.AutoDetect,
            options.TargetLanguage,
            options.Translator?.ToString() ?? "none",
            options.CellsPerLine,
            FormatProcessAffinityMask(),
            Environment.ProcessorCount);
        RaisePresenterChanged(pipeline.Presenter);
        await pipeline.StartAsync(source, title: null).ConfigureAwait(false);
        powerThrottling?.DisableThrottling();
        s.Log.Resume();
    }

    private ObservedAudioSource OpenSource()
    {
        try
        {
            AudioSourceKind kind = settings.Audio.Source;
            return new ObservedAudioSource(sources.Create(Clone(settings).Audio), format =>
                logger.LogInformation("Capture started: {SourceKind}, {SampleRate} Hz, {Channels} channel(s).",
                    kind, format.SampleRate, format.Channels));
        }
        catch (Exception ex)
        {
            throw new ControllerIssueException(SafeClassify(ex), "The audio source could not be opened.", ex);
        }
    }

    private async Task StopCoreAsync()
    {
        CancelDownload();

        // The lock to the streaming model holds for one run; the next start identifies the language again.
        detectedSource = null;
        await EndSessionAsync().ConfigureAwait(false);
        PublishIdle(clearDownload: true);
    }

    private async Task PauseCoreAsync()
    {
        if (session is not { Paused: false, Pipeline: { } pipeline } s || State.Status == AppStatus.Error)
        {
            // Nothing to pause, or captions stopped on an error: keep the error and its fix on screen.
            return;
        }

        s.DisarmCooldown();
        await pipeline.PauseAsync().ConfigureAwait(false);
        powerThrottling?.RestoreDefault();
        s.Paused = true;
        s.Log?.Pause();
        logger.LogInformation("Captions paused.");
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
            powerThrottling?.DisableThrottling();
            s.Log?.Resume();
            logger.LogInformation("Captions resumed.");
        }
    }

    private async Task RestartCoreAsync()
    {
        await EndSessionAsync().ConfigureAwait(false);
        PublishIdle();
        await StartCoreAsync().ConfigureAwait(false);
    }

    /// <summary>A new pipeline for the session's speech model; translators are reloaded unless the caller keeps them.</summary>
    private async Task RebuildPipelineAsync(Session s, bool reloadTranslators = true)
    {
        s.PendingRebuild = false;
        Task drained = await TearDownPipelineAsync(s).ConfigureAwait(false);
        if (reloadTranslators)
        {
            await ReleaseAfterAsync(drained, handBackMemory: false, s.Local, s.Remote).ConfigureAwait(false);
            s.Local = null;
            s.Remote = null;
        }
        CancellationToken token = operationToken;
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
        if (!string.Equals(next.Languages.Source, settings.Languages.Source, StringComparison.OrdinalIgnoreCase))
        {
            // Every source change comes from the user (Setup, Settings, tray): it is never migrated again.
            next.Languages.SourceExplicit = true;
        }

        if (string.Equals(SettingsJson.Serialize(next), SettingsJson.Serialize(settings), StringComparison.Ordinal))
        {
            return;
        }

        // New languages or another audio source: what auto-detect identified no longer applies. Clearing it first
        // lets the engine comparison below move a locked run back to auto-detect.
        if (!string.Equals(next.Languages.Source, settings.Languages.Source, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(next.Languages.Target, settings.Languages.Target, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(SourceKey(next), SourceKey(settings), StringComparison.Ordinal))
        {
            detectedSource = null;
        }

        string sourceBefore = SourceKey(settings);
        HistorySettings historyBefore = settings.History;
        CaptionMode modeBefore = settings.Captions.Mode;
        settings = next;
        Save();
        bool keySaved = State.OfflineTranslation && HasOnlineKey();
        Publish(s => s with
        {
            Mode = next.Captions.Mode,
            OverlayLocked = next.Overlay.Locked,
            OfflineTranslation = s.OfflineTranslation && !keySaved,
        });
        if (modeBefore != next.Captions.Mode)
        {
            logger.LogInformation("Caption mode changed to {Mode}.", next.Captions.Mode);
        }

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

        // History first, whatever else changes: switching it off stops writes on the running session at once.
        bool historyChanged = historyBefore.Enabled != next.History.Enabled || historyBefore.RetentionDays != next.History.RetentionDays;
        if (historyChanged && s.Pipeline is { } recording)
        {
            recording.ApplyHistory(Clone(next).History);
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
            if (IsReady(SpeechModel(next)))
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

        if (!historyBefore.Enabled && next.History.Enabled)
        {
            // The running session started without a history file; a new pipeline on the same engines opens one now.
            if (s.Paused)
            {
                s.PendingRebuild = true;
                return;
            }

            await RebuildPipelineAsync(s, reloadTranslators: false).ConfigureAwait(false);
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

        CaptionPipelineOptions options = OptionsFor(next) with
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
        if (download is not null || operationToken.IsCancellationRequested)
        {
            return;
        }

        string asrId = SpeechModel(settings);
        bool speechMissing = !IsReady(asrId);
        if (speechMissing && !LicenceAccepted(asrId))
        {
            Publish(s => s with { Status = AppStatus.SetupRequired, Issue = AppIssue.For(AppIssueCode.ModelMissing, asrId) });
            return;
        }

        List<string> batch = speechMissing ? [asrId] : [];
        if (settings.Translation.Provider == TranslationProvider.Local || settings.Translation.DownloadOfflineFallback)
        {
            string? spoken = OptionsFor(settings).SourceLanguage;
            string downloadPack = settings.Translation.Provider == TranslationProvider.Local
                ? OfflinePack(settings)
                : OfflineTranslationModelAdvisor.LightPack;
            foreach (string pack in TranslationPacks.Required(
                settings.Translation.ModelId, spoken, settings.Languages.Target, catalog, downloadPack))
            {
                if (Readiness(pack) is not (ModelReadiness.Ready or ModelReadiness.Unavailable) && LicenceAccepted(pack))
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

        var job = new DownloadJob(batch, speechMissing, CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token), operationTicket);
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

            if (!await EnterAsync(job.Ticket).ConfigureAwait(false))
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
                Leave();
            }
        }

        if (!await EnterAsync(job.Ticket).ConfigureAwait(false))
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

            // The packs are on disk now: retranslate a session that runs without its local translator (pack missing,
            // or an earlier download of it failed).
            if (session is { } s && (s.TranslationIssue?.Code is AppIssueCode.TranslationModelMissing
                    or AppIssueCode.DownloadFailed or AppIssueCode.DiskFull ||
                (WantsLocalTranslation(settings) && s.Options.Translator is null) ||
                (settings.Translation.DownloadOfflineFallback && s.Options.Translator == TranslatorKind.Remote)))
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
            Leave();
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
        if (SuggestSmallerModel(CurrentSpeechModel()) is not { } smaller)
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

    /// <summary>
    /// The next faster published speech model than <paramref name="current"/> for the configured source language
    /// (English-only first for English, never English-only for other sources), preferring one on disk.
    /// </summary>
    private string? SuggestSmallerModel(string current) =>
        AsrModelAdvisor.Faster(catalog, current, IsReady, installedOnly: false, settings.Languages.Source);

    /// <summary>
    /// Runs on the pipeline worker when it reports Slow: if decoding is sustained above
    /// <see cref="AutoDowngradeRealTimeFactor"/> and a faster model is installed, queues one switch to it. Never blocks.
    /// </summary>
    private void TryAutoDowngrade(Session s)
    {
        if (s.FasterInstalled is not { } faster || s.Pipeline is not { } pipeline)
        {
            if (s.FasterInstalled is null && s.SmallerModel is { } offered && s.TryNoteDownloadOffer())
            {
                // Nothing faster is on disk, so nothing switches silently: the Slow state carries the
                // "use a smaller model" fix. Taking it downloads this model, or opens Setup first when its licence
                // has not been accepted yet. The model id comes from the session: settings belong to the controller gate.
                logger.LogInformation(
                    "Decoding is slower than real time on {ModelId} and no faster model is installed; offering {OfferedModelId}.",
                    s.AsrModelId, offered);
            }

            return;
        }

        double factor;
        try
        {
            factor = pipeline.GetMetrics()?.Decodes.RecentRealTimeFactor ?? 0;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Reading decode metrics failed ({Error}).", ex.GetType().Name);
            return;
        }

        if (factor > AutoDowngradeRealTimeFactor && s.TryQueueAutoDowngrade())
        {
            Track(RunAsync(() => AutoDowngradeCoreAsync(s, faster, factor), rejectWhenDisposed: false));
        }
    }

    private async Task AutoDowngradeCoreAsync(Session s, string faster, double factor)
    {
        string from = settings.Asr.ModelId;
        if (!ReferenceEquals(session, s) || operationToken.IsCancellationRequested ||
            autoDowngradedFrom.Contains(from) || !IsReady(faster))
        {
            return;
        }

        if (s.Paused)
        {
            // Judged again after resume: the resumed run reports Slow afresh if it still is.
            s.ReleaseAutoDowngrade();
            return;
        }

        if (lastAutoDowngrade is { } last && time.GetElapsedTime(last) is var elapsed && elapsed < AutoDowngradeCooldown)
        {
            // Too soon after the last switch to judge this model. Slow is reported once per episode, so look
            // again when the cooldown ends instead of waiting for a report that may never come.
            s.ReleaseAutoDowngrade();
            s.ArmCooldown(time.CreateTimer(
                static state => ((CooldownCheck)state!).Run(), new CooldownCheck(this, s),
                AutoDowngradeCooldown - elapsed, Timeout.InfiniteTimeSpan));
            return;
        }

        autoDowngradedFrom.Add(from);
        lastAutoDowngrade = time.GetTimestamp();
        logger.LogInformation(
            "Switching ASR model from {FromModelId} to {ToModelId} due to sustained RTF {RealTimeFactor:0.00} (limit {Limit:0.00}).",
            from, faster, factor, AutoDowngradeRealTimeFactor);
        AppSettings next = Clone(settings);
        next.Asr.ModelId = faster;
        await ApplySettingsCoreAsync(next).ConfigureAwait(false);

        if (session is not null && string.Equals(settings.Asr.ModelId, faster, StringComparison.Ordinal))
        {
            logger.LogInformation(
                "Auto-downgraded ASR model from {FromModelId} to {ToModelId} due to sustained RTF {RealTimeFactor:0.00} (limit {Limit:0.00}).",
                from, faster, factor, AutoDowngradeRealTimeFactor);
            return;
        }

        if (session is null && State.Status == AppStatus.Error && string.Equals(settings.Asr.ModelId, faster, StringComparison.Ordinal))
        {
            // The faster model did not load: keep the user's model and its captions rather than an error.
            logger.LogWarning("Automatic switch from {FromModelId} to {ToModelId} failed ({Code}); keeping {FromModelId}.",
                from, faster, State.Issue?.Code, from);
            AppSettings revert = Clone(settings);
            revert.Asr.ModelId = from;
            settings = revert;
            Save();
            await StartCoreAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Auto-detect heard English: the session restarts on the streaming English model (same audio source, languages
    /// still auto-detect in the settings), once per run. While paused, the switch happens on resume.
    /// </summary>
    private async Task LockToStreamingCoreAsync(Session s, string language)
    {
        if (!ReferenceEquals(session, s) || operationToken.IsCancellationRequested ||
            !FirstRunDefaults.IsAutoDetect(settings.Languages.Source))
        {
            return;
        }

        detectedSource = language;
        if (!LockedToStreaming(settings))
        {
            detectedSource = null;
            return;
        }

        logger.LogInformation("Spoken language detected as {Language}; switching captions to the streaming English model.", language);
        if (s.Paused)
        {
            s.PendingReload = true;
            return;
        }

        await RestartCoreAsync().ConfigureAwait(false);
    }

    /// <summary>Runs on the timer thread when a deferred switch's cooldown ends; never blocks.</summary>
    private void RecheckAutoDowngrade(Session s)
    {
        s.DisarmCooldown();
        if (ReferenceEquals(Volatile.Read(ref session), s) && !s.Paused &&
            s.Pipeline is { State.Status: CaptionPipelineStatus.Slow })
        {
            TryAutoDowngrade(s);
        }
    }

    private sealed class CooldownCheck(AppController owner, Session session)
    {
        public void Run()
        {
            try
            {
                owner.RecheckAutoDowngrade(session);
            }
            catch (Exception ex)
            {
                owner.logger.LogWarning("Re-checking the speech model speed failed ({Error}).", ex.GetType().Name);
            }
        }
    }

    /// <summary>Maps a pipeline snapshot to the app state. Runs on the pipeline worker; never blocks.</summary>
    private void OnPipelineState(Session s, long pipelineEpoch, CaptionPipelineState pipelineState)
    {
        if (pipelineState.Status == CaptionPipelineStatus.Stopped)
        {
            return;
        }

        if (pipelineState.DetectedLanguage is { } detected && s.CanLockToStreaming &&
            AsrModelAdvisor.IsEnglishSource(detected) && s.TryQueueStreamingLock())
        {
            Track(RunAsync(() => LockToStreamingCoreAsync(s, detected.Trim()), rejectWhenDisposed: false));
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

        if (status == AppStatus.Slow)
        {
            s.Log?.ReportSlow();
            TryAutoDowngrade(s);
        }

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
        s.DisarmCooldown();
        powerThrottling?.RestoreDefault();
        Task drained = await TearDownPipelineAsync(s).ConfigureAwait(false);
        logger.LogInformation("Captions stopped; speech model and translator released.");
        await ReleaseAfterAsync(drained, handBackMemory: true, s.Local, s.Remote, s.Asr).ConfigureAwait(false);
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
        if (pipeline is not null && s.PipelineHandler is { } handler)
        {
            // The pipeline must not keep the session (and through it the released models) reachable.
            pipeline.StateChanged -= handler;
        }

        s.PipelineHandler = null;
        if (pipeline is null)
        {
            if (source is not null)
            {
                await SafeDisposeAsync(source).ConfigureAwait(false);
            }

            return Task.CompletedTask;
        }

        RaisePresenterChanged(null);
        CaptionSessionLog? sessionLog = s.Log;
        s.Log = null;
        sessionLog?.Pause();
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

        sessionLog?.WriteSessionSummary();
        sessionLog?.Dispose();
        await SafeDisposeAsync(pipeline).ConfigureAwait(false);
        if (source is not null)
        {
            await SafeDisposeAsync(source).ConfigureAwait(false);
        }

        return drained;
    }

    /// <summary>
    /// Releases engines now, or after <paramref name="drained"/> on a tracked background task. With
    /// <paramref name="handBackMemory"/>, freed memory is then handed back to the system: fully only while no session runs
    /// (a late drain must not stall live captions with a full collection), otherwise just the native heap.
    /// </summary>
    private async Task ReleaseAfterAsync(Task drained, bool handBackMemory, params IAsyncDisposable?[] engines)
    {
        if (drained.IsCompleted)
        {
            await ReleaseAsync(engines).ConfigureAwait(false);
            if (handBackMemory)
            {
                ReleaseMemory();
            }

            return;
        }

        Track(drained.ContinueWith(async _ =>
        {
            await ReleaseAsync(engines).ConfigureAwait(false);
            if (handBackMemory)
            {
                ReleaseMemory();
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap());
    }

    /// <summary>Hands freed model memory back to the system after engines are released (once per release, never per frame).</summary>
    private void ReleaseMemory()
    {
        bool idle = Volatile.Read(ref session) is null;
        try
        {
            releaseMemory?.Invoke(idle);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Releasing memory failed ({Error}).", ex.GetType().Name);
        }

        if (idle)
        {
            try
            {
                using Process current = Process.GetCurrentProcess();
                double wsMb = current.WorkingSet64 / (1024.0 * 1024.0);
                double privateMb = current.PrivateMemorySize64 / (1024.0 * 1024.0);
                logger.LogInformation("{PostReleaseMemory}", FormatPostReleaseMemoryMessage(wsMb, privateMb));
            }
            catch (Exception)
            {
                // Memory diagnostics never break shutdown.
            }
        }
    }

    internal static string FormatPostReleaseMemoryMessage(double workingSetMb, double privateMb) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Process memory after release: ws={workingSetMb:0.0} MB, private={privateMb:0.0} MB.");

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

    /// <summary>
    /// Enters the command gate from background work, with an operation superseded by any stop queued after
    /// <paramref name="ticket"/>; false once the controller is disposed. Pair with <see cref="Leave"/>.
    /// </summary>
    private async Task<bool> EnterAsync(long ticket)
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

        BeginOperation(ticket);
        return true;
    }

    private void Leave()
    {
        EndOperation();
        gate.Release();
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

    private long ElapsedMs(long started) => (long)time.GetElapsedTime(started).TotalMilliseconds;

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

    /// <summary>The settings ask for the on-device translator (and the spoken language differs from the target).</summary>
    private bool WantsLocalTranslation(AppSettings s)
    {
        CaptionPipelineOptions options = OptionsFor(s);
        return options.Translator == TranslatorKind.Local &&
            !(options.SourceLanguage is { } spoken && string.Equals(spoken, options.TargetLanguage, StringComparison.OrdinalIgnoreCase));
    }

    private bool LicenceAccepted(string modelId) =>
        catalog.FindById(modelId) is { } entry && new LicenceAcceptanceStore(settings).HasAccepted(entry);

    private static string FormatProcessAffinityMask()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return "n/a";
        }

        try
        {
            using Process current = Process.GetCurrentProcess();
            nint mask = current.ProcessorAffinity;
            return $"0x{(ulong)mask:X}";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static AppSettings Clone(AppSettings source) => SettingsJson.Deserialize(SettingsJson.Serialize(source));

    /// <summary>
    /// The speech model captions run on for <paramref name="s"/>: the chosen model, except that a chosen streaming
    /// English model gives way to a Whisper model for another source language or after it failed to load in this run
    /// (see <see cref="AsrModelAdvisor.ForSource"/>). Reads file sizes only.
    /// </summary>
    private string SpeechModel(AppSettings s) =>
        LockedToStreaming(s)
            ? InstalledStreamingModel(s) ?? AsrModelAdvisor.StreamingEnglish
            : AsrModelAdvisor.ForSource(
                catalog,
                s.Asr.ModelId,
                s.Languages.Source,
                IsReady,
                streamingUsable: !streamingFailed,
                hardware: hardware,
                localTranslationActive: IsLocalTranslationActive(s));

    /// <summary>
    /// Auto-detect identified English in this run and a streaming English model is installed and loads: captions
    /// run on it whatever Whisper model is configured, because auto-detect only chose Whisper to identify the language.
    /// </summary>
    private bool LockedToStreaming(AppSettings s) =>
        detectedSource is not null && !streamingFailed && FirstRunDefaults.IsAutoDetect(s.Languages.Source) &&
        AsrModelAdvisor.IsEnglishSource(detectedSource) && InstalledStreamingModel(s) is not null;

    private string? InstalledStreamingModel(AppSettings s) =>
        AsrModelAdvisor.InstalledStreamingModel(catalog, IsReady, hardware, IsLocalTranslationActive(s));

    private static bool IsLocalTranslationActive(AppSettings s) =>
        s.Captions.Mode != CaptionMode.Source && s.Translation.Provider == TranslationProvider.Local;

    /// <summary>Pipeline options for <paramref name="s"/>, with the language auto-detect identified in this run.</summary>
    private CaptionPipelineOptions OptionsFor(AppSettings s)
    {
        CaptionPipelineOptions options = CaptionPipelineOptions.FromSettings(s);
        return options.SourceLanguage is null && LockedToStreaming(s) ? options with { SourceLanguage = detectedSource } : options;
    }

    private string OfflinePack(AppSettings s, bool standardAvailable = true) =>
        OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(
            s.Translation.OfflineTier, (hardware ?? HardwareProfile.Detect(s.Compute)).TotalMemoryBytes, standardAvailable);

    private bool HasOnlineKey()
    {
        try
        {
            return secrets is not null &&
                (secrets.Contains(SecretNames.MiniMaxApiKey) || secrets.Contains(SecretNames.TranslationApiKey));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private string TranslatorLabel(CaptionPipelineOptions options) => options.Translator switch
    {
        null => "none",
        TranslatorKind.Local when string.Equals(options.TargetLanguage, "vi", StringComparison.OrdinalIgnoreCase) =>
            OfflinePack(settings, IsReady(OfflineTranslationModelAdvisor.StandardPack)) == OfflineTranslationModelAdvisor.StandardPack
                ? "Local (Standard)"
                : "Local (Light)",
        { } kind => kind.ToString(),
    };

    /// <summary>The model of the running session, or the one the next start would load.</summary>
    private string CurrentSpeechModel() => session?.AsrModelId ?? SpeechModel(settings);

    private string AsrKey(AppSettings s) => $"{SpeechModel(s)}|{s.Compute.Mode}|{s.Asr.Threads}";

    private void OnMiniMaxRegionResolved(MiniMaxRegion resolvedRegion)
    {
        if (resolvedRegion is not (MiniMaxRegion.International or MiniMaxRegion.China))
        {
            return;
        }

        _ = PersistMiniMaxResolvedRegionAsync(resolvedRegion);
    }

    private async Task PersistMiniMaxResolvedRegionAsync(MiniMaxRegion resolvedRegion)
    {
        try
        {
            await UpdateSettingsAsync(s =>
            {
                TranslationEndpoint endpoint = s.Translation.Endpoint;
                if (endpoint.Preset != RemoteTranslationPreset.MiniMax
                    || endpoint.Region != MiniMaxRegion.Auto
                    || !endpoint.DualRegionConsentGiven)
                {
                    return;
                }

                endpoint.ResolvedRegion = resolvedRegion;
                if (string.IsNullOrWhiteSpace(endpoint.BaseUrl) || RemoteTranslationPresets.IsMiniMaxHost(endpoint.BaseUrl))
                {
                    endpoint.BaseUrl = RemoteTranslationPresets.GetMiniMaxBaseUrl(resolvedRegion);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Runtime region caching must never surface unhandled exceptions or disrupt live translation.
        }
    }

    private static string TranslationKey(AppSettings s)
    {
        TranslationSettings t = s.Translation;
        string endpointAddressKey = t.Endpoint.Preset == RemoteTranslationPreset.MiniMax
            && t.Endpoint.Region == MiniMaxRegion.Auto
            && t.Endpoint.DualRegionConsentGiven
            && (string.IsNullOrWhiteSpace(t.Endpoint.BaseUrl) || RemoteTranslationPresets.IsMiniMaxHost(t.Endpoint.BaseUrl))
            ? "minimax:auto"
            : t.Endpoint.BaseUrl;
        return $"{t.Provider}|{t.ModelId}|{t.OfflineTier}|{t.ConsentGiven}|{t.Endpoint.Preset}|{t.Endpoint.Region}|{t.Endpoint.DualRegionConsentGiven}|{endpointAddressKey}|{t.Endpoint.Model}|{t.Endpoint.UseDedicatedMiniMaxAccount}|{s.Languages.Source}|{s.Languages.Target}";
    }

    /// <summary>What identifies the capture: only the fields the chosen source kind uses (see <see cref="AudioRouting"/>).</summary>
    private static string SourceKey(AppSettings s)
    {
        AudioSettings a = s.Audio;
        return a.Source == AudioSourceKind.Application
            ? $"{a.Source}|{a.ProcessId}|{a.ProcessName}|{a.IncludeChildren}"
            : $"{a.Source}|{AudioRouting.DeviceIdFor(a)}";
    }

    /// <summary>One "subtitles on" session: the loaded engines and the pipeline built on them.</summary>
    private sealed class Session(
        LoadedTranscriber asr, string asrModelId, string asrKey, string? smallerModel, string? fasterInstalled)
    {
        private int autoDowngradeQueued;
        private int downloadOfferNoted;
        private int streamingLockQueued;
        private ITimer? cooldown;

        public LoadedTranscriber Asr { get; } = asr;

        /// <summary>The speech model this session loaded.</summary>
        public string AsrModelId { get; } = asrModelId;

        public string AsrKey { get; } = asrKey;

        /// <summary>The slow hint's suggestion, computed once per session (not on the pipeline worker).</summary>
        public string? SmallerModel { get; } = smallerModel;

        /// <summary>An installed faster model to switch to automatically when decoding stays slow, if allowed.</summary>
        public string? FasterInstalled { get; } = fasterInstalled;

        public Action<CaptionPipelineState>? PipelineHandler { get; set; }

        /// <summary>True for the first call only: at most one automatic switch is queued per session.</summary>
        public bool TryQueueAutoDowngrade() => Interlocked.Exchange(ref autoDowngradeQueued, 1) == 0;

        public void ReleaseAutoDowngrade() => Interlocked.Exchange(ref autoDowngradeQueued, 0);

        /// <summary>True for the first call only: the download offer is logged once per session.</summary>
        public bool TryNoteDownloadOffer() => Interlocked.Exchange(ref downloadOfferNoted, 1) == 0;

        /// <summary>An auto-detect session on Whisper whose English could run on the installed streaming model.</summary>
        public bool CanLockToStreaming { get; set; }

        /// <summary>True for the first call only: at most one switch to the streaming model is queued per session.</summary>
        public bool TryQueueStreamingLock() => Interlocked.Exchange(ref streamingLockQueued, 1) == 0;

        /// <summary>Keeps one pending cooldown re-check; a newer one replaces (and disposes) an older one.</summary>
        public void ArmCooldown(ITimer timer) => Interlocked.Exchange(ref cooldown, timer)?.Dispose();

        /// <summary>Cancels a pending cooldown re-check (session end, pause, or the check itself running).</summary>
        public void DisarmCooldown() => Interlocked.Exchange(ref cooldown, null)?.Dispose();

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

        /// <summary>The running pipeline's health log; replaced with the pipeline, disposed when it is torn down.</summary>
        public CaptionSessionLog? Log { get; set; }
    }

    /// <summary>The cancellable operation of the work holding the gate. <see cref="Users"/> is guarded by <c>queueGate</c>.</summary>
    private sealed class Operation(CancellationTokenSource source)
    {
        public CancellationTokenSource Source { get; } = source;

        /// <summary>The owner plus every cancel in flight.</summary>
        public int Users { get; set; } = 1;
    }

    private sealed class DownloadJob(List<string> batch, bool speechPending, CancellationTokenSource cancellation, long ticket)
    {
        public IReadOnlyList<string> Batch { get; } = batch;

        /// <summary>The stop epoch of the command that started the download: a later stop supersedes its auto-start.</summary>
        public long Ticket { get; } = ticket;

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
            var status = new DownloadStatus(
                job.Batch[index], index + 1, job.Batch.Count, value.Phase, value.BytesDownloaded, value.TotalBytes,
                value.BytesPerSecond, value.EstimatedRemaining);
            // Re-checked under the state lock: a report racing a cancel or finish never brings the progress back.
            owner.Publish(s => job.Active ? s with { Download = status } : s);
        }
    }
}
