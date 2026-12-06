using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Engines.Compute;
using SubFloat.Engines.Transcription;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>
/// Loads the Whisper model with the compute backend the <see cref="ComputeSelector"/> allows: the GPU only after a
/// clean child-process probe for this runtime, and reconciled against the library that actually loaded.
/// </summary>
public sealed class WhisperTranscriberFactory(ModelStore store, ModelCatalog catalog, ComputeSelector compute) : ITranscriberFactory
{
    private readonly ModelStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ModelCatalog catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly ComputeSelector compute = compute ?? throw new ArgumentNullException(nameof(compute));

    public async Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings computeSettings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(computeSettings);
        ModelCatalogEntry entry = catalog.FindById(modelId) is { Role: ModelRole.Asr } found
            ? found
            : throw new ControllerIssueException(AppIssueCode.ModelMissing, "The speech model is not in the catalog.");

        ComputeSelection selection = await compute.SelectAsync(computeSettings, cancellationToken: cancellationToken).ConfigureAwait(false);
        ComputeThreadAllocation threads = ComputeThreadBudget.Calculate(Environment.ProcessorCount, translatorActive: true, selection.UseGpu);
        WhisperComputeBinding binding = compute.BindWhisperOptions(
            selection, new WhisperTranscriberOptions { ModelPath = store.GetModelPath(entry), Threads = threads.AsrThreads });

        WhisperTranscriber transcriber = await LoadOrThrowAsync(binding.Options, cancellationToken).ConfigureAwait(false);
        WhisperComputeBinding reconciled = compute.ReconcileAfterLoad(binding, translatorActive: true);
        if (!ReferenceEquals(reconciled, binding))
        {
            // The GPU runtime fell back to CPU: reload with the CPU thread budget so decoding is not starved.
            await transcriber.DisposeAsync().ConfigureAwait(false);
            transcriber = await LoadOrThrowAsync(reconciled.Options, cancellationToken).ConfigureAwait(false);
        }

        GpuProbeRecord? probe = reconciled.Selection.UpdatedProbeRecord ?? selection.UpdatedProbeRecord;
        WhisperTranscriber owned = transcriber;
        ComputeSelection used = reconciled.Selection;
        return new LoadedTranscriber(owned, () => owned.DisposeAsync(), probe, $"{used.EffectiveBackend} ({used.Reason})");
    }

    private static async Task<WhisperTranscriber> LoadOrThrowAsync(WhisperTranscriberOptions options, CancellationToken cancellationToken)
    {
        var transcriber = new WhisperTranscriber(options with { LazyLoad = false });
        try
        {
            await transcriber.LoadAsync(cancellationToken).ConfigureAwait(false);
            return transcriber;
        }
        catch (Exception ex)
        {
            await transcriber.DisposeAsync().ConfigureAwait(false);
            if (ex is WhisperTranscriptionException typed)
            {
                AppIssueCode code = typed.ErrorKind switch
                {
                    WhisperTranscriptionErrorKind.ModelNotFound => AppIssueCode.ModelMissing,
                    WhisperTranscriptionErrorKind.ModelLoadFailed => AppIssueCode.ModelCorrupt,
                    _ => AppIssueCode.ModelLoadFailed,
                };
                throw new ControllerIssueException(code, "The speech model could not be loaded.", ex);
            }

            throw;
        }
    }
}
