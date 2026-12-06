using SubFloat.App.Features.Controller;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Deterministic offline fallback transcriber used ONLY when <c>--demo</c> runs with explicit
/// <see cref="DemoOptions.ScriptedAsrFlag"/> opt-in AND zero ASR models are installed, corrupt, or partially
/// downloaded on disk. Prefixes output with <see cref="ScriptedMarker"/> so scripted lines can never pass for real ASR.
/// </summary>
public sealed class DemoFallbackTranscriber : ITranscriber, IAsyncDisposable
{
    public const string ScriptedMarker = "[Demo script]";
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
        string text = $"{ScriptedMarker} {string.Join(' ', Words, 0, wordCount)}";
        return Task.FromResult(new TranscriptionResult(text, "en", TimeSpan.FromSeconds(seconds)));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Wraps <see cref="IModelInventory"/> ONLY when <c>--demo-scripted-asr</c> is explicitly enabled.
/// Never masks a <see cref="ModelReadiness.Corrupt"/> or <see cref="ModelReadiness.Partial"/> ASR model, and never
/// activates scripted fallback if ANY real ASR model is installed, corrupt, or partially downloaded on disk.
/// </summary>
internal sealed class DemoModelInventory : IModelInventory, IDisposable
{
    private readonly IModelInventory _inner;
    private readonly ModelCatalog _catalog;
    private readonly bool _allowScriptedFallback;

    public DemoModelInventory(IModelInventory inner, ModelCatalog catalog, bool allowScriptedFallback)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _allowScriptedFallback = allowScriptedFallback;
    }

    /// <summary>
    /// True only when scripted fallback is explicitly opted in AND no ASR catalog model is installed, corrupt, or
    /// partially downloaded on disk.
    /// </summary>
    public bool CanUseScriptedFallback
    {
        get
        {
            if (!_allowScriptedFallback)
            {
                return false;
            }

            foreach (ModelCatalogEntry entry in _catalog.GetByRole(ModelRole.Asr))
            {
                ModelReadiness state = _inner.GetReadiness(entry.Id);
                if (state is ModelReadiness.Ready or ModelReadiness.Corrupt or ModelReadiness.Partial)
                {
                    return false;
                }
            }

            return true;
        }
    }

    public ModelReadiness GetRealReadiness(string modelId) => _inner.GetReadiness(modelId);

    public ModelReadiness GetReadiness(string modelId)
    {
        ModelReadiness real = _inner.GetReadiness(modelId);
        if (real != ModelReadiness.Missing)
        {
            // Never mask Ready, Corrupt, Partial, or Unavailable.
            return real;
        }

        if (_catalog.FindById(modelId) is { Role: ModelRole.Asr } && CanUseScriptedFallback)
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
/// Delegates to the real <see cref="ITranscriberFactory"/> whenever real ASR is required or ANY ASR model exists on disk
/// (ready, corrupt, or partial). Uses <see cref="DemoFallbackTranscriber"/> ONLY when
/// <see cref="DemoModelInventory.CanUseScriptedFallback"/> is true.
/// </summary>
internal sealed class DemoTranscriberFactory : ITranscriberFactory
{
    private readonly ITranscriberFactory _inner;
    private readonly DemoModelInventory _inventory;

    public DemoTranscriberFactory(ITranscriberFactory inner, DemoModelInventory inventory)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
    }

    public Task<LoadedTranscriber> LoadAsync(
        string modelId,
        ComputeSettings compute,
        CancellationToken cancellationToken)
    {
        if (!_inventory.CanUseScriptedFallback)
        {
            return _inner.LoadAsync(modelId, compute, cancellationToken);
        }

        var fallback = new DemoFallbackTranscriber();
        return Task.FromResult(new LoadedTranscriber(fallback, () => fallback.DisposeAsync()));
    }
}
