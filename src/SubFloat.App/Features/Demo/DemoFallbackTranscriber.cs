using SubFloat.App.Features.Controller;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Deterministic offline fallback transcriber used ONLY when <c>--demo</c> runs with zero ASR models installed on disk
/// and <see cref="DemoOptions.RequireRealAsr"/> is false. Produces progressive synthetic captions keyed to audio length
/// so demo smoke verification works even in air-gapped environments with zero network calls or model weights.
/// </summary>
public sealed class DemoFallbackTranscriber : ITranscriber, IAsyncDisposable
{
    private const int SampleRateHz = 16_000;

    private static readonly string[] Words =
    [
        "Good", "evening", "everyone.", "Tomorrow", "morning", "brings", "clear", "skies",
        "across", "the", "northern", "valley,", "followed", "by", "light", "afternoon",
        "rain", "near", "the", "coast", "and", "mild", "winds", "by", "sunset.",
    ];

    public Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples,
        TranscriptionOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        double seconds = (double)samples.Length / SampleRateHz;
        int wordCount = Math.Clamp((int)Math.Ceiling(seconds * 2.6), 3, Words.Length);
        string text = string.Join(' ', Words, 0, wordCount);
        return Task.FromResult(new TranscriptionResult(text, "en", TimeSpan.FromSeconds(seconds)));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Wraps <see cref="IModelInventory"/> during <c>--demo</c>: reports real readiness whenever any real ASR model is
/// installed, and permits the offline scripted fallback only when no ASR model exists on disk and fallback is allowed.
/// </summary>
internal sealed class DemoModelInventory : IModelInventory, IDisposable
{
    private readonly IModelInventory _inner;
    private readonly ModelCatalog _catalog;
    private readonly bool _allowOfflineFallback;

    public DemoModelInventory(IModelInventory inner, ModelCatalog catalog, bool allowOfflineFallback)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _allowOfflineFallback = allowOfflineFallback;
    }

    public bool HasAnyRealAsrModelInstalled =>
        DemoModelSelector.SelectBestInstalledAsrModel(_catalog, configuredModelId: null, _inner.GetReadiness) is not null;

    public ModelReadiness GetRealReadiness(string modelId) => _inner.GetReadiness(modelId);

    public ModelReadiness GetReadiness(string modelId)
    {
        ModelReadiness real = _inner.GetReadiness(modelId);
        if (real == ModelReadiness.Ready || !_allowOfflineFallback)
        {
            return real;
        }

        if (_catalog.FindById(modelId) is { Role: ModelRole.Asr } && !HasAnyRealAsrModelInstalled)
        {
            return ModelReadiness.Ready;
        }

        return real;
    }

    public Task DownloadAsync(string modelId, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
        _inner.DownloadAsync(modelId, progress, cancellationToken);

    public void Delete(string modelId) => _inner.Delete(modelId);

    public void Dispose()
    {
        if (_inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}

/// <summary>
/// Delegates to the real <see cref="ITranscriberFactory"/> whenever the requested ASR model is installed on disk;
/// uses <see cref="DemoFallbackTranscriber"/> only when no ASR model is installed and offline fallback is permitted.
/// </summary>
internal sealed class DemoTranscriberFactory : ITranscriberFactory
{
    private readonly ITranscriberFactory _inner;
    private readonly DemoModelInventory _inventory;
    private readonly bool _allowOfflineFallback;

    public DemoTranscriberFactory(
        ITranscriberFactory inner,
        DemoModelInventory inventory,
        bool allowOfflineFallback)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _allowOfflineFallback = allowOfflineFallback;
    }

    public Task<LoadedTranscriber> LoadAsync(
        string modelId,
        ComputeSettings compute,
        CancellationToken cancellationToken)
    {
        if (_inventory.GetRealReadiness(modelId) == ModelReadiness.Ready || !_allowOfflineFallback)
        {
            return _inner.LoadAsync(modelId, compute, cancellationToken);
        }

        var fallback = new DemoFallbackTranscriber();
        return Task.FromResult(new LoadedTranscriber(fallback, () => fallback.DisposeAsync()));
    }
}
