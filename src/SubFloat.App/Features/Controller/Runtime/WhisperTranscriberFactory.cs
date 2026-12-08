using System.Runtime.CompilerServices;
using SubFloat.Core.Asr;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Engines.Compute;
using SubFloat.Engines.Transcription;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>
/// Loads the speech model. The streaming English pack (<see cref="AsrModelAdvisor.StreamingEnglish"/>) becomes a
/// <see cref="SherpaOnnxStreamingRecognizer"/> on the CPU. A Whisper model loads with the compute backend the
/// <see cref="ComputeSelector"/> allows: the GPU only after a clean child-process probe for this runtime, and
/// reconciled against the library that actually loaded.
/// Defers constructing <see cref="ComputeSelector"/> (and loading <c>Whisper.net.dll</c>) until the first
/// <see cref="LoadAsync"/> call so tray-only idle never loads ASR assemblies (SPEC §4.9).
/// </summary>
public sealed class WhisperTranscriberFactory : ITranscriberFactory
{
    private readonly ModelStore store;
    private readonly ModelCatalog catalog;
    private readonly TimeProvider? timeProvider;
    private readonly Lock computeGate = new();
    private object? compute;

    public WhisperTranscriberFactory(ModelStore store, ModelCatalog catalog, TimeProvider timeProvider)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>True once <see cref="ComputeSelector"/> has been constructed (remains <c>false</c> during tray-only idle).</summary>
    internal bool IsComputeSelectorCreated => Volatile.Read(ref compute) is not null;

    public Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings computeSettings, CancellationToken cancellationToken)
        => LoadAsync(modelId, computeSettings, hotwords: null, asrThreads: 0, cancellationToken);

    public Task<LoadedTranscriber> LoadAsync(
        string modelId,
        ComputeSettings computeSettings,
        IReadOnlyList<string>? hotwords,
        CancellationToken cancellationToken)
        => LoadAsync(modelId, computeSettings, hotwords, asrThreads: 0, cancellationToken);

    public Task<LoadedTranscriber> LoadAsync(
        string modelId,
        ComputeSettings computeSettings,
        IReadOnlyList<string>? hotwords,
        int asrThreads,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(computeSettings);
        ModelCatalogEntry entry = catalog.FindById(modelId) is { Role: ModelRole.Asr } found
            ? found
            : throw new ControllerIssueException(AppIssueCode.ModelMissing, "The speech model is not in the catalog.");

        return AsrModelAdvisor.IsStreaming(entry.Id)
            ? StreamingRuntimeLoader.LoadAsync(
                store.GetModelPath(entry),
                hotwords ?? HotwordList.BuiltInTerms,
                ResolveStreamingThreads(asrThreads, CpuTopology.PhysicalCoreCount),
                cancellationToken)
            : WhisperRuntimeLoader.LoadAsync(this, entry, computeSettings, cancellationToken);
    }

    /// <summary>
    /// Resolves the streaming English ASR thread count: explicit user overrides in 1–4 are honoured verbatim;
    /// 0 (auto) or out-of-range values resolve to <see cref="SherpaOnnxStreamingOptions.ResolveAutoThreads"/>.
    /// </summary>
    internal static int ResolveStreamingThreads(int configuredThreads, int physicalCores) =>
        configuredThreads is >= 1 and <= SettingsLimits.MaxAsrThreads
            ? configuredThreads
            : SherpaOnnxStreamingOptions.ResolveAutoThreads(physicalCores);

    private object GetOrCreateComputeSelector(Func<TimeProvider?, object> factory)
    {
        object? existing = Volatile.Read(ref compute);
        if (existing is not null)
        {
            return existing;
        }

        lock (computeGate)
        {
            return compute ??= factory(timeProvider);
        }
    }

    /// <summary>
    /// Loads the streaming English recognizer (CPU only, 1–2 auto ONNX Runtime threads or user override 1–4,
    /// with ORT thread-pool spinning disabled). Isolated like the Whisper loader so <c>sherpa-onnx.dll</c> and its
    /// natives load only when an English session starts on it.
    /// </summary>
    private static class StreamingRuntimeLoader
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static async Task<LoadedTranscriber> LoadAsync(
            string modelDirectory,
            IReadOnlyList<string> hotwords,
            int threads,
            CancellationToken cancellationToken)
        {
            var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
            {
                ModelDirectory = modelDirectory,
                Threads = threads,
                DisableSpinning = true,
                DecodingMethod = SherpaDecodingMethod.Beam,
                MaxActivePaths = SherpaOnnxStreamingOptions.DefaultMaxActivePaths,
                Hotwords = hotwords,
                HotwordsScore = SherpaOnnxStreamingOptions.DefaultHotwordsScore,
            });
            try
            {
                await recognizer.LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await recognizer.DisposeAsync().ConfigureAwait(false);
                if (ex is StreamingRecognizerException typed)
                {
                    AppIssueCode code = typed.ErrorKind switch
                    {
                        StreamingRecognizerErrorKind.ModelNotFound => AppIssueCode.ModelMissing,
                        StreamingRecognizerErrorKind.ModelLoadFailed => AppIssueCode.ModelCorrupt,
                        _ => AppIssueCode.ModelLoadFailed,
                    };
                    throw new ControllerIssueException(code, "The streaming speech model could not be loaded.", ex);
                }

                throw;
            }

            return new LoadedTranscriber(recognizer, () => recognizer.DisposeAsync(), backend: recognizer.Describe());
        }
    }

    /// <summary>
    /// Isolated loader so constructing <see cref="WhisperTranscriberFactory"/> at app startup never JIT-resolves
    /// <see cref="ComputeSelector"/> or <c>Whisper.net.dll</c> until captions actually start.
    /// </summary>
    private static class WhisperRuntimeLoader
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static async Task<LoadedTranscriber> LoadAsync(
            WhisperTranscriberFactory owner,
            ModelCatalogEntry entry,
            ComputeSettings computeSettings,
            CancellationToken cancellationToken)
        {
            var compute = (ComputeSelector)owner.GetOrCreateComputeSelector(
                static tp => new ComputeSelector(timeProvider: tp));

            ComputeSelection selection = await compute.SelectAsync(computeSettings, cancellationToken: cancellationToken).ConfigureAwait(false);
            ComputeThreadAllocation threads = ComputeThreadBudget.ForThisMachine(translatorActive: true, selection.UseGpu);
            WhisperComputeBinding binding = compute.BindWhisperOptions(
                selection, new WhisperTranscriberOptions { ModelPath = owner.store.GetModelPath(entry), Threads = threads.AsrThreads });

            WhisperTranscriber transcriber = await LoadOrThrowAsync(binding.Options, cancellationToken).ConfigureAwait(false);
            WhisperComputeBinding reconciled = compute.ReconcileAfterLoad(binding, translatorActive: true);
            if (!ReferenceEquals(reconciled, binding))
            {
                // The GPU runtime fell back to CPU: reload with the CPU thread budget so decoding is not starved.
                await transcriber.DisposeAsync().ConfigureAwait(false);
                transcriber = await LoadOrThrowAsync(reconciled.Options, cancellationToken).ConfigureAwait(false);
            }

            await WarmupAsync(transcriber, cancellationToken).ConfigureAwait(false);
            GpuProbeRecord? probe = reconciled.Selection.UpdatedProbeRecord ?? selection.UpdatedProbeRecord;
            WhisperTranscriber owned = transcriber;
            ComputeSelection used = reconciled.Selection;
            return new LoadedTranscriber(owned, () => owned.DisposeAsync(), probe,
                $"{used.EffectiveBackend} ({used.Reason}); {owned.GetRuntimeDiagnostics()}");
        }

        /// <summary>
        /// One short decode right after load so the first speech segment does not pay for first-touch paging and buffer
        /// allocation. A failed warmup is not fatal: the real decodes report their own errors.
        /// </summary>
        private static async Task WarmupAsync(WhisperTranscriber transcriber, CancellationToken cancellationToken)
        {
            try
            {
                await transcriber.WarmupAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (WhisperTranscriptionException)
            {
                // Reported as "warmup=skipped" in the startup diagnostics.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Same as above.
            }
            catch
            {
                await transcriber.DisposeAsync().ConfigureAwait(false);
                throw;
            }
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
}
