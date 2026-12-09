using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.App.Features.Controller;

/// <summary>A failure the controller can show as a designed state, thrown by a factory or the model inventory.</summary>
public sealed class ControllerIssueException(AppIssueCode code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public AppIssueCode Code { get; } = code;
}

/// <summary>Where the controller reads and writes settings. One writer: the controller.</summary>
public interface IControllerSettings
{
    AppSettings Load();

    /// <summary>Persists <paramref name="settings"/>; may debounce. Never throws for I/O or read-only files.</summary>
    void Save(AppSettings settings);
}

/// <summary>What is on disk and how to get what is missing.</summary>
public enum ModelReadiness
{
    Ready,
    Missing,
    Partial,
    Corrupt,

    /// <summary>The id is not in the catalog or has no published files.</summary>
    Unavailable,
}

/// <summary>Model files on disk: a cheap readiness check (file sizes, no hashing) and the verified download.</summary>
public interface IModelInventory
{
    ModelReadiness GetReadiness(string modelId);

    /// <summary>Downloads, verifies and installs a model. Throws <see cref="ModelDownloadException"/> or cancellation.</summary>
    Task DownloadAsync(string modelId, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken);

    /// <summary>Removes an installed (or corrupt) model so the next download starts clean.</summary>
    void Delete(string modelId);
}

/// <summary>A loaded model the controller owns until it releases it (subtitles off, model switch, shutdown).</summary>
public sealed class LoadedTranscriber(
    ITranscriber transcriber, Func<ValueTask> release, GpuProbeRecord? updatedProbe = null, string? backend = null)
    : IAsyncDisposable
{
    private int released;

    public ITranscriber Transcriber { get; } = transcriber ?? throw new ArgumentNullException(nameof(transcriber));

    /// <summary>The compute backend the model runs on and why, for the log (for example <c>Cpu (ProbeFailed)</c>).</summary>
    public string Backend { get; } = string.IsNullOrWhiteSpace(backend) ? "unknown" : backend;

    /// <summary>A new GPU probe result to persist in the compute settings, when the load ran or reconciled one.</summary>
    public GpuProbeRecord? UpdatedProbe { get; } = updatedProbe;

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref released, 1) == 0 ? release() : ValueTask.CompletedTask;
}

/// <summary>A translator the controller owns until it releases it.</summary>
public sealed class LoadedTranslator(ITranslator translator, Func<ValueTask> release) : IAsyncDisposable
{
    private int released;

    public ITranslator Translator { get; } = translator ?? throw new ArgumentNullException(nameof(translator));

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref released, 1) == 0 ? release() : ValueTask.CompletedTask;
}

/// <summary>Loads the speech model. Runs off the UI thread; honours cancellation.</summary>
public interface ITranscriberFactory
{
    /// <exception cref="ControllerIssueException">A typed failure (missing or corrupt model).</exception>
    Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings compute, CancellationToken cancellationToken);

    /// <summary>Loads <paramref name="modelId"/> with optional session-start contextual-biasing hotwords.</summary>
    Task<LoadedTranscriber> LoadAsync(
        string modelId,
        ComputeSettings compute,
        IReadOnlyList<string>? hotwords,
        CancellationToken cancellationToken) => LoadAsync(modelId, compute, cancellationToken);

    /// <summary>Loads <paramref name="modelId"/> with optional hotwords and streaming ASR thread override (0 = auto, 1–4 = explicit).</summary>
    Task<LoadedTranscriber> LoadAsync(
        string modelId,
        ComputeSettings compute,
        IReadOnlyList<string>? hotwords,
        int asrThreads,
        CancellationToken cancellationToken) => LoadAsync(modelId, compute, hotwords, cancellationToken);
}

/// <summary>Creates the local or remote translator for the current settings.</summary>
public interface ITranslatorFactory
{
    /// <param name="sourceLanguage">Known spoken language, or <see langword="null"/> for auto-detect (packs load on demand).</param>
    Task<LoadedTranslator> LoadAsync(
        TranslatorKind kind, AppSettings settings, string? sourceLanguage, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the local or remote translator with an optional callback invoked when MiniMax Auto mode resolves
    /// a concrete region (<see cref="MiniMaxRegion.International"/> or <see cref="MiniMaxRegion.China"/>) at runtime.
    /// </summary>
    Task<LoadedTranslator> LoadAsync(
        TranslatorKind kind,
        AppSettings settings,
        string? sourceLanguage,
        Action<MiniMaxRegion>? onMiniMaxRegionResolved,
        CancellationToken cancellationToken) =>
        LoadAsync(kind, settings, sourceLanguage, cancellationToken);
}

/// <summary>Opens the configured audio source and names its failures.</summary>
public interface IAudioSourceFactory
{
    /// <summary>Creates (does not start) the source for <paramref name="audio"/>.</summary>
    IAudioSource Create(AudioSettings audio);

    /// <summary>Maps a creation or capture failure to the designed state. Must not throw.</summary>
    AppIssueCode Classify(Exception failure);
}

/// <summary>The caption pipeline as the controller drives it (SubFloat.Core <see cref="CaptionPipeline"/> in the app).</summary>
public interface ICaptionPipeline : IAsyncDisposable
{
    /// <summary>Raised in order on the pipeline's notification worker. Handlers must not block.</summary>
    event Action<CaptionPipelineState>? StateChanged;

    CaptionPipelineState State { get; }

    /// <summary>The overlay's caption model; <see langword="null"/> only in test doubles.</summary>
    CaptionPresenter? Presenter { get; }

    Task StartAsync(IAudioSource source, string? title);

    Task StopAsync();

    Task PauseAsync();

    Task ResumeAsync();

    Task SwapSourceAsync(IAudioSource source);

    Task ApplyOptionsAsync(CaptionPipelineOptions options);

    /// <summary>
    /// Applies the history settings to the running session's store at once: switched off, nothing more is written.
    /// A session that started with history off keeps not recording; a new pipeline opens a history file.
    /// </summary>
    void ApplyHistory(HistorySettings history);

    /// <summary>Completes once every provider call has returned; await before releasing a model.</summary>
    Task WhenProviderCallsDrained();

    /// <summary>Cumulative counters for the health log; <see langword="null"/> when the pipeline keeps none (test doubles).</summary>
    CaptionPipelineMetrics? GetMetrics() => null;
}

/// <summary>Builds a pipeline around loaded engines.</summary>
public interface ICaptionPipelineFactory
{
    ICaptionPipeline Create(
        ITranscriber transcriber,
        CaptionPipelineOptions options,
        ITranslator? localTranslator,
        ITranslator? remoteTranslator,
        HistorySettings history);
}
