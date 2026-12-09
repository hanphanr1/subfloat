using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>Every fake the controller needs, wired together with sensible defaults (all models installed).</summary>
internal sealed class ControllerRig : IAsyncDisposable
{
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    public const long DefaultMemoryBytes = 16L * 1024 * 1024 * 1024;

    public ControllerRig(
        AppSettings? settings = null,
        bool modelsReady = true,
        ILogger<AppController>? logger = null,
        Action<bool>? releaseMemory = null,
        TimeProvider? time = null,
        bool sourceChosen = true,
        IProcessPowerThrottling? powerThrottling = null,
        HardwareProfile? hardware = null,
        OfflineTranslationTier offlineTier = OfflineTranslationTier.Light,
        ISecretStore? secrets = null)
    {
        settings ??= new AppSettings();

        // Never depend on the host's RAM: a 16 GiB machine, and the Light offline tier unless a test picks another.
        hardware ??= new HardwareProfile(DefaultMemoryBytes, GpuProbeResult.Unknown);
        settings.Translation.OfflineTier = offlineTier;

        // The source counts as chosen, so the one-time move of an unchosen auto-detect to English stays out of the way.
        settings.Languages.SourceExplicit |= sourceChosen;
        Catalog = ModelCatalog.LoadDefault();
        foreach (ModelCatalogEntry entry in Catalog.Entries)
        {
            settings.LicenceAcceptances.Add(new LicenceAcceptance { ModelId = entry.Id, Licence = entry.Licence, LicenceUrl = entry.LicenceUrl });
        }

        Settings = new FakeSettings(settings);
        if (modelsReady)
        {
            foreach (ModelCatalogEntry entry in Catalog.Entries)
            {
                Models.Set(entry.Id, ModelReadiness.Ready);
            }
        }

        Controller = new AppController(Settings, Models, Catalog, Transcribers, Translators, Sources, Pipelines, logger, time, releaseMemory,
            hardware, powerThrottling, secrets);
        Controller.StateChanged += s =>
        {
            lock (History)
            {
                History.Add(s);
            }
        };
    }

    public ModelCatalog Catalog { get; }

    public FakeSettings Settings { get; }

    public FakeInventory Models { get; } = new();

    public FakeTranscriberFactory Transcribers { get; } = new();

    public FakeTranslatorFactory Translators { get; } = new();

    public FakeSourceFactory Sources { get; } = new();

    public FakePipelineFactory Pipelines { get; } = new();

    public AppController Controller { get; }

    public List<AppState> History { get; } = [];

    public FakePipeline Pipeline => Pipelines.Created[^1];

    public IReadOnlyList<AppStatus> Statuses()
    {
        lock (History)
        {
            return [.. History.Select(s => s.Status)];
        }
    }

    /// <summary>Waits (bounded) until the published state satisfies <paramref name="condition"/>.</summary>
    public async Task<AppState> WaitForAsync(Func<AppState, bool> condition)
    {
        var done = new TaskCompletionSource<AppState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(AppState s)
        {
            if (condition(s))
            {
                done.TrySetResult(s);
            }
        }

        Controller.StateChanged += Check;
        try
        {
            Check(Controller.State);
            return await done.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        }
        finally
        {
            Controller.StateChanged -= Check;
        }
    }

    public async Task StartListeningAsync()
    {
        await Controller.StartAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await WaitForAsync(s => s.Status == AppStatus.Silence);
    }

    public ValueTask DisposeAsync() => Controller.DisposeAsync();
}

internal sealed class FakeSettings(AppSettings initial) : IControllerSettings
{
    private readonly Lock gate = new();
    private AppSettings current = Clone(initial);
    private readonly List<CaptionMode> savedModes = [];
    private int saves;

    public AppSettings Current
    {
        get
        {
            lock (gate)
            {
                return Clone(current);
            }
        }
    }

    public int Saves
    {
        get
        {
            lock (gate)
            {
                return saves;
            }
        }
    }

    /// <summary>The caption mode of every save, in save order.</summary>
    public IReadOnlyList<CaptionMode> SavedModes
    {
        get
        {
            lock (gate)
            {
                return [.. savedModes];
            }
        }
    }

    public AppSettings Load()
    {
        lock (gate)
        {
            return Clone(current);
        }
    }

    public void Save(AppSettings settings)
    {
        lock (gate)
        {
            saves++;
            savedModes.Add(settings.Captions.Mode);
            current = Clone(settings);
        }
    }

    public static AppSettings Clone(AppSettings s) => SettingsJson.Deserialize(SettingsJson.Serialize(s));
}

internal sealed class FakeInventory : IModelInventory
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, ModelReadiness> states = new(StringComparer.Ordinal);
    private readonly List<string> downloads = [];
    private readonly List<string> deletes = [];

    /// <summary>When set, downloads wait for <see cref="ReleaseDownload"/> (after reporting progress).</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Per-model holds, checked before <see cref="Hold"/>.</summary>
    public Dictionary<string, TaskCompletionSource> Holds { get; } = new(StringComparer.Ordinal);

    /// <summary>When set, downloads of this id fail with the exception.</summary>
    public Dictionary<string, Exception> Failures { get; } = new(StringComparer.Ordinal);

    /// <summary>The progress sink of the latest download, to send a late report after it ended.</summary>
    public IProgress<ModelDownloadProgress>? LastProgress { get; private set; }

    public IReadOnlyList<string> Downloads
    {
        get
        {
            lock (gate)
            {
                return [.. downloads];
            }
        }
    }

    public IReadOnlyList<string> Deletes
    {
        get
        {
            lock (gate)
            {
                return [.. deletes];
            }
        }
    }

    public void Set(string id, ModelReadiness readiness)
    {
        lock (gate)
        {
            states[id] = readiness;
        }
    }

    public ModelReadiness GetReadiness(string modelId)
    {
        lock (gate)
        {
            return states.TryGetValue(modelId, out ModelReadiness r) ? r : ModelReadiness.Missing;
        }
    }

    public async Task DownloadAsync(string modelId, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            downloads.Add(modelId);
            LastProgress = progress;
        }

        progress.Report(new ModelDownloadProgress(modelId, ModelDownloadPhase.Downloading, 50, 100, 10, TimeSpan.FromSeconds(5)));
        progress.Report(new ModelDownloadProgress(modelId, ModelDownloadPhase.Verifying, 100, 100, 0, null));
        TaskCompletionSource? hold;
        Exception? failure;
        lock (gate)
        {
            hold = Holds.TryGetValue(modelId, out TaskCompletionSource? own) ? own : Hold;
            failure = Failures.TryGetValue(modelId, out Exception? planned) ? planned : null;
        }

        if (hold is not null)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (failure is not null)
        {
            throw failure;
        }

        Set(modelId, ModelReadiness.Ready);
    }

    public void Delete(string modelId)
    {
        lock (gate)
        {
            deletes.Add(modelId);
            states[modelId] = ModelReadiness.Missing;
        }
    }
}

internal sealed class SilentTranscriber : ITranscriber
{
    public Task<TranscriptionResult> TranscribeAsync(ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken) =>
        Task.FromResult(new TranscriptionResult(string.Empty));
}

/// <summary>A loaded streaming model: the pipeline picks the streaming engine for it.</summary>
internal sealed class SilentStreamingTranscriber : ITranscriber, IStreamingRecognizer
{
    public string Language => "en";

    public Task<TranscriptionResult> TranscribeAsync(ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken) =>
        Task.FromResult(new TranscriptionResult(string.Empty));

    public IStreamingRecognizerSession CreateSession() => new Session();

    private sealed class Session : IStreamingRecognizerSession
    {
        public bool Accept(ReadOnlySpan<float> samples) => false;

        public void Flush()
        {
        }

        public string ReadText() => string.Empty;

        public void Reset()
        {
        }

        public void Dispose()
        {
        }
    }
}

internal sealed class FakeTranscriberFactory : ITranscriberFactory
{
    private int releases;
    private readonly List<string> loads = [];
    private readonly List<WeakReference> instances = [];

    public Exception? Failure { get; set; }

    /// <summary>Speech models whose load fails as a corrupt or unloadable model would.</summary>
    public HashSet<string> FailingModels { get; } = new(StringComparer.Ordinal);

    public TaskCompletionSource? Hold { get; set; }

    /// <summary>How many loaded speech engines are still reachable (call after a full collection).</summary>
    public int Alive
    {
        get
        {
            lock (loads)
            {
                return instances.Count(instance => instance.IsAlive);
            }
        }
    }

    public GpuProbeRecord? Probe { get; set; }

    public int Releases => Volatile.Read(ref releases);

    /// <summary>Completes on the first release.</summary>
    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string> Loads
    {
        get
        {
            lock (loads)
            {
                return [.. loads];
            }
        }
    }

    public async Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings compute, CancellationToken cancellationToken)
    {
        lock (loads)
        {
            loads.Add(modelId);
        }

        if (Hold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        if (FailingModels.Contains(modelId))
        {
            throw new ControllerIssueException(AppIssueCode.ModelLoadFailed, "The speech model could not be loaded.");
        }

        ITranscriber transcriber = AsrModelAdvisor.IsStreaming(modelId) ? new SilentStreamingTranscriber() : new SilentTranscriber();
        lock (loads)
        {
            instances.Add(new WeakReference(transcriber));
        }

        return new LoadedTranscriber(transcriber, () =>
        {
            Interlocked.Increment(ref releases);
            Released.TrySetResult();
            return ValueTask.CompletedTask;
        }, Probe);
    }
}

internal sealed class EchoTranslator(TranslatorKind kind) : ITranslator
{
    public TranslatorCapabilities Capabilities { get; } = new(kind, canAffordPartials: false, maxConcurrency: 1);

    public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(TranslationResult.Succeeded("x"));
}

internal sealed class FakeTranslatorFactory : ITranslatorFactory
{
    private int releases;
    private readonly List<TranslatorKind> loads = [];

    public Exception? Failure { get; set; }

    public Action<MiniMaxRegion>? LastRegionResolvedCallback { get; private set; }

    public int Releases => Volatile.Read(ref releases);

    public IReadOnlyList<TranslatorKind> Loads
    {
        get
        {
            lock (loads)
            {
                return [.. loads];
            }
        }
    }

    public Task<LoadedTranslator> LoadAsync(TranslatorKind kind, AppSettings settings, string? sourceLanguage, CancellationToken cancellationToken) =>
        LoadAsync(kind, settings, sourceLanguage, onMiniMaxRegionResolved: null, cancellationToken);

    public Task<LoadedTranslator> LoadAsync(
        TranslatorKind kind,
        AppSettings settings,
        string? sourceLanguage,
        Action<MiniMaxRegion>? onMiniMaxRegionResolved,
        CancellationToken cancellationToken)
    {
        LastRegionResolvedCallback = onMiniMaxRegionResolved;
        lock (loads)
        {
            loads.Add(kind);
        }

        if (Failure is { } failure)
        {
            return Task.FromException<LoadedTranslator>(failure);
        }

        return Task.FromResult(new LoadedTranslator(new EchoTranslator(kind), () =>
        {
            Interlocked.Increment(ref releases);
            return ValueTask.CompletedTask;
        }));
    }
}

/// <summary>Thrown by the fake device when it disappears.</summary>
internal sealed class DeviceGoneException() : Exception("The device disappeared.");

/// <summary>Thrown by the fake microphone when privacy settings block it.</summary>
internal sealed class DeviceBlockedException() : Exception("Access was denied.");

internal sealed class FakeSource(AudioSettings settings) : IAudioSource
{
    private readonly TaskCompletionSource<Exception?> end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;

    public AudioSettings Settings { get; } = settings;

    public bool Disposed => Volatile.Read(ref disposed) != 0;

    /// <summary>Ends capture with <paramref name="failure"/>, or normally when null.</summary>
    public void End(Exception? failure) => end.TrySetResult(failure);

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Exception? failure = await end.Task.WaitAsync(cancellationToken);
        if (failure is not null)
        {
            throw failure;
        }

        yield break;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref disposed, 1);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeSourceFactory : IAudioSourceFactory
{
    private readonly List<FakeSource> created = [];

    public Exception? CreateFailure { get; set; }

    public IReadOnlyList<FakeSource> Created
    {
        get
        {
            lock (created)
            {
                return [.. created];
            }
        }
    }

    public IAudioSource Create(AudioSettings audio)
    {
        if (CreateFailure is { } failure)
        {
            throw failure;
        }

        var source = new FakeSource(audio);
        lock (created)
        {
            created.Add(source);
        }

        return source;
    }

    public AppIssueCode Classify(Exception failure) => failure switch
    {
        DeviceGoneException => AppIssueCode.AudioDeviceLost,
        DeviceBlockedException => AppIssueCode.AudioAccessDenied,
        _ => AudioFailures.Classify(failure),
    };
}

/// <summary>
/// Drives the pipeline contract by hand: start reports Silence, pause Paused, resume Silence; a source failure is
/// reported the way the Core pipeline reports it (unreadable for file errors, failed otherwise).
/// </summary>
internal sealed class FakePipeline(CaptionPipelineOptions options, ITranslator? local, ITranslator? remote) : ICaptionPipeline
{
    private CancellationTokenSource reading = new();

    public event Action<CaptionPipelineState>? StateChanged;

    public CaptionPipelineOptions Options { get; private set; } = options;

    public List<CaptionPipelineOptions> AppliedOptions { get; } = [];

    public ITranslator? Local { get; } = local;

    public ITranslator? Remote { get; } = remote;

    public List<HistorySettings> AppliedHistory { get; } = [];

    public IAudioSource? Source { get; private set; }

    public int Starts { get; private set; }

    public int Stops { get; private set; }

    public int Pauses { get; private set; }

    public int Resumes { get; private set; }

    public int Swaps { get; private set; }

    public bool Disposed { get; private set; }

    public TaskCompletionSource Drain { get; } = CompletedDrain();

    public CaptionPipelineState State { get; private set; } = new(CaptionPipelineStatus.Stopped);

    public CaptionPresenter? Presenter => null;

    /// <summary>What <see cref="GetMetrics"/> reports; null like a pipeline that keeps no counters.</summary>
    public CaptionPipelineMetrics? Metrics { get; set; }

    public bool HasStateSubscribers => StateChanged is not null;

    public CaptionPipelineMetrics? GetMetrics() => Metrics;

    public void Emit(CaptionPipelineState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    public Task StartAsync(IAudioSource source, string? title)
    {
        Starts++;
        Read(source);
        Emit(new CaptionPipelineState(CaptionPipelineStatus.Silence));
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        Stops++;
        reading.Cancel();
        Emit(new CaptionPipelineState(CaptionPipelineStatus.Stopped));
        return Task.CompletedTask;
    }

    public Task PauseAsync()
    {
        Pauses++;
        Emit(new CaptionPipelineState(CaptionPipelineStatus.Paused));
        return Task.CompletedTask;
    }

    public Task ResumeAsync()
    {
        Resumes++;
        Emit(new CaptionPipelineState(CaptionPipelineStatus.Silence));
        return Task.CompletedTask;
    }

    public Task SwapSourceAsync(IAudioSource source)
    {
        Swaps++;
        reading.Cancel();
        reading = new CancellationTokenSource();
        Read(source);
        Emit(new CaptionPipelineState(CaptionPipelineStatus.Silence));
        return Task.CompletedTask;
    }

    public Task ApplyOptionsAsync(CaptionPipelineOptions next)
    {
        Options = next;
        AppliedOptions.Add(next);
        return Task.CompletedTask;
    }

    public void ApplyHistory(HistorySettings history) => AppliedHistory.Add(history);

    /// <summary>A drain that has not completed, to simulate a provider call that ignores cancellation.</summary>
    public Task? DrainOverride { get; set; }

    public Task WhenProviderCallsDrained() => DrainOverride ?? Drain.Task;

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        reading.Cancel();
        return ValueTask.CompletedTask;
    }

    private static TaskCompletionSource CompletedDrain()
    {
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        drain.SetResult();
        return drain;
    }

    private void Read(IAudioSource source)
    {
        Source = source;
        CancellationToken token = reading.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (AudioFrame _ in source.ReadFramesAsync(token))
                {
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                var error = ex is WavFormatException or FileNotFoundException or UnauthorizedAccessException
                    ? CaptionPipelineError.SourceUnreadable
                    : CaptionPipelineError.SourceFailed;
                Emit(new CaptionPipelineState(CaptionPipelineStatus.Error, error));
            }
        }, CancellationToken.None);
    }
}

internal sealed class FakePipelineFactory : ICaptionPipelineFactory
{
    private readonly List<FakePipeline> created = [];
    private readonly List<bool> historyEnabled = [];

    /// <summary><see cref="HistorySettings.Enabled"/> of every pipeline created, in order.</summary>
    public IReadOnlyList<bool> HistoryEnabled
    {
        get
        {
            lock (created)
            {
                return [.. historyEnabled];
            }
        }
    }

    public IReadOnlyList<FakePipeline> Created
    {
        get
        {
            lock (created)
            {
                return [.. created];
            }
        }
    }

    public ICaptionPipeline Create(
        ITranscriber transcriber, CaptionPipelineOptions options, ITranslator? localTranslator, ITranslator? remoteTranslator, HistorySettings history)
    {
        var pipeline = new FakePipeline(options, localTranslator, remoteTranslator);
        lock (created)
        {
            created.Add(pipeline);
            historyEnabled.Add(history.Enabled);
        }

        return pipeline;
    }
}
