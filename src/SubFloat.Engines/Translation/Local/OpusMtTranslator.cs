using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// Offline translator over Opus-MT CTranslate2 int8 packs (native shim <c>subfloat_ct2</c>). Packs are loaded on demand,
/// at most the two of the current route are kept (direct pair or pivot through English), and <see cref="UnloadAsync"/>
/// returns their native memory. Calls are serialised; every path is cancellable and nothing logs transcript text.
/// </summary>
public sealed class OpusMtTranslator : ITranslator, IAsyncDisposable, IDisposable
{
    internal static readonly TimeSpan MinRetryFirstPassBudget = TimeSpan.FromMilliseconds(750);
    internal static readonly TimeSpan MaxRetryFirstPassBudget = TimeSpan.FromMilliseconds(1_500);
    internal static readonly TimeSpan MinRetryAttemptTimeout = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan MaxRetryAttemptTimeout = TimeSpan.FromMilliseconds(1_500);

    private const double RetryBudgetMsPerDecodeToken = 8.0;

    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(10);
    private static readonly string[] RequiredPackFiles = ["model.bin", "config.json", "source.spm", "target.spm"];

    private readonly OpusMtTranslatorOptions _options;
    private readonly Func<IOpusMtNative> _nativeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // _disposeCts and the _sessionCts instances are never disposed on purpose: they own no timer or wait handle, and
    // disposing them could race CreateLinkedTokenSource in a concurrent call into an ObjectDisposedException.
    private readonly CancellationTokenSource _disposeCts = new();

    // Guarded by _gate.
    private readonly List<OpusMtPackModel> _loaded = new(2);
    private IOpusMtNative? _native;
    private double _averageCallMs;

    private CancellationTokenSource _sessionCts = new();
    private volatile string[] _loadedPackIds = [];
    private volatile TranslatorCapabilities _capabilities = new(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);
    private int _disposed;

    public OpusMtTranslator(OpusMtTranslatorOptions options)
        : this(options, () => OpusMtNative.Load(options.NativeLibraryPath), TimeProvider.System)
    {
    }

    internal OpusMtTranslator(OpusMtTranslatorOptions options, Func<IOpusMtNative> nativeFactory, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(nativeFactory);
        _options = options;
        _nativeFactory = nativeFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public TranslatorCapabilities Capabilities => _capabilities;

    /// <summary>Catalog ids of the packs currently held in memory, in route order.</summary>
    public IReadOnlyList<string> LoadedPackIds => _loadedPackIds;

    public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<TranslationResult>(cancellationToken);
        }

        string source = OpusMtRoute.NormalizeLanguage(request.SourceLanguage);
        string target = OpusMtRoute.NormalizeLanguage(request.TargetLanguage);
        if (source.Length > 0 && source == target)
        {
            return ValueTask.FromResult(TranslationResult.Skipped("Source and target languages are identical."));
        }

        string text = OpusMtText.Normalize(request.SourceText);
        if (text.Length == 0)
        {
            return ValueTask.FromResult(TranslationResult.FailedValidation("Source text was empty."));
        }

        if (text.Length > _options.MaxSourceChars)
        {
            return ValueTask.FromResult(TranslationResult.FailedValidation(string.Create(
                CultureInfo.InvariantCulture,
                $"Source text exceeds the local translator limit of {_options.MaxSourceChars} characters.")));
        }

        if (!OpusMtRoute.TryCreate(source, target, out OpusMtRoute? route))
        {
            return ValueTask.FromResult(TranslationResult.Unavailable(UnsupportedPairMessage(source, target)));
        }

        return TranslateCoreAsync(request, text, route, cancellationToken);
    }

    /// <summary>Loads the packs for a language pair ahead of the first caption (subtitles switched on).</summary>
    public async ValueTask LoadAsync(string sourceLanguage, string targetLanguage, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!OpusMtRoute.TryCreate(sourceLanguage, targetLanguage, out OpusMtRoute? route))
        {
            throw new OpusMtException(
                OpusMtErrorKind.UnsupportedLanguagePair,
                UnsupportedPairMessage(OpusMtRoute.NormalizeLanguage(sourceLanguage), OpusMtRoute.NormalizeLanguage(targetLanguage)));
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        await WaitGateAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await Task.Run(() => EnsureLoaded(route, linked.Token), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _disposeCts.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(OpusMtTranslator));
        }
        finally
        {
            ReleaseGate();
        }
    }

    /// <summary>
    /// Cancels any in-flight translation (it completes as <see cref="TranslationStatus.Unavailable"/>) and releases every
    /// loaded pack (subtitles switched off). Idempotent; the next translation loads again on demand.
    /// </summary>
    public async ValueTask UnloadAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // An already-cancelled call must not abort the running translation without unloading anything.
        cancellationToken.ThrowIfCancellationRequested();
        CancellationTokenSource previous = Interlocked.Exchange(ref _sessionCts, new CancellationTokenSource());
        previous.Cancel();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UnloadAll();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        if (_gate.Wait(DisposeWait))
        {
            try
            {
                UnloadAll();
            }
            finally
            {
                _gate.Release();
            }
        }
        else
        {
            EmitLog(OpusMtLogLevel.Warning, "dispose.deferred", "A native call is still running; its packs are released when it returns.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        if (await _gate.WaitAsync(DisposeWait).ConfigureAwait(false))
        {
            try
            {
                UnloadAll();
            }
            finally
            {
                _gate.Release();
            }
        }
        else
        {
            EmitLog(OpusMtLogLevel.Warning, "dispose.deferred", "A native call is still running; its packs are released when it returns.");
        }
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"OpusMtTranslator(LoadedPacks={_loadedPackIds.Length}, IntraThreads={_options.IntraThreads}, BeamSize={_options.BeamSize})");

    private static string UnsupportedPairMessage(string source, string target) =>
        $"Language pair {(source.Length == 0 ? "?" : source)}->{(target.Length == 0 ? "?" : target)} is not supported by the local translator.";

    private async ValueTask<TranslationResult> TranslateCoreAsync(
        TranslationRequest request,
        string text,
        OpusMtRoute route,
        CancellationToken cancellationToken)
    {
        CancellationToken session = Volatile.Read(ref _sessionCts).Token;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session, _disposeCts.Token);
        try
        {
            await WaitGateAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ThrowIfDisposed();
            return TranslationResult.Unavailable("Local translator was unloaded.");
        }

        try
        {
            RouteOutput output = await Task.Run(() => RunRoute(route, text, linked.Token), linked.Token).ConfigureAwait(false);
            if (output.AllSegmentsFellBack)
            {
                return TranslationResult.Succeeded(output.Text);
            }

            SanitizeResult sanitized = _options.OutputSanitizer.Sanitize(
                output.Text,
                request.SourceText,
                request.SourceLanguage,
                request.TargetLanguage);
            if (!sanitized.IsValid && output.SingleSegmentRetried)
            {
                EmitLog(
                    OpusMtLogLevel.Warning,
                    "degeneration.fallback",
                    string.Create(CultureInfo.InvariantCulture, $"Retry output failed sanitisation ({sanitized.FailureReason}); falling back to source text."));
                return TranslationResult.Succeeded(text);
            }

            return sanitized.ToTranslationResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            EmitLog(OpusMtLogLevel.Debug, "translate.cancelled", "Translation cancelled by the caller.");
            throw;
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(OpusMtTranslator));
        }
        catch (OperationCanceledException)
        {
            EmitLog(OpusMtLogLevel.Debug, "translate.unloaded", "Translation stopped because the translator was unloaded.");
            return TranslationResult.Unavailable("Local translator was unloaded.");
        }
        catch (OpusMtException ex)
        {
            EmitLog(OpusMtLogLevel.Warning, "translate.failed", string.Create(CultureInfo.InvariantCulture, $"{ex.Kind}: {ex.Message}"));
            return TranslationResult.Unavailable(ex.ToReason());
        }
        finally
        {
            ReleaseGate();
        }
    }

    private readonly record struct RouteOutput(string Text, bool AllSegmentsFellBack, bool SingleSegmentRetried);

    // Runs on a pool thread while holding _gate. Latency is measured after loading, so a cold load never counts
    // against the partial-caption budget.
    private RouteOutput RunRoute(OpusMtRoute route, string text, CancellationToken cancellationToken)
    {
        IReadOnlyList<OpusMtPackModel> models = EnsureLoaded(route, cancellationToken);
        long started = _timeProvider.GetTimestamp();
        IReadOnlyList<string> originalSegments = OpusMtText.Segment(text, OpusMtTranslatorOptions.DefaultMaxSegmentChars, OpusMtTranslatorOptions.MaxSegments);
        int segmentCount = originalSegments.Count;
        var current = new string[segmentCount];
        var fellBack = new bool[segmentCount];
        for (int i = 0; i < segmentCount; i++)
        {
            current[i] = originalSegments[i];
        }

        bool retriedAny = false;
        bool degenerationOccurred = false;
        TimeSpan retryElapsed = TimeSpan.Zero;
        for (int leg = 0; leg < models.Count; leg++)
        {
            int activeCount = 0;
            for (int i = 0; i < segmentCount; i++)
            {
                if (!fellBack[i])
                {
                    activeCount++;
                }
            }

            if (activeCount == 0)
            {
                break;
            }

            var activeIndices = new int[activeCount];
            var legInputs = new string[activeCount];
            int cursor = 0;
            for (int i = 0; i < segmentCount; i++)
            {
                if (!fellBack[i])
                {
                    activeIndices[cursor] = i;
                    legInputs[cursor] = current[i];
                    cursor++;
                }
            }

            string legSourceLanguage = leg == 0 ? route.SourceLanguage : "en";
            TranslateLegWithDegenerationGuard(
                models[leg],
                legSourceLanguage,
                originalSegments,
                current,
                fellBack,
                activeIndices,
                legInputs,
                ref retriedAny,
                ref degenerationOccurred,
                ref retryElapsed,
                cancellationToken);
        }

        bool allFellBack = true;
        for (int i = 0; i < segmentCount; i++)
        {
            if (!fellBack[i])
            {
                allFellBack = false;
                break;
            }
        }

        string joined = allFellBack ? text : OpusMtText.Join(current, route.TargetLanguage);
        double firstPassMs = Math.Max(0, _timeProvider.GetElapsedTime(started).TotalMilliseconds - retryElapsed.TotalMilliseconds);
        if (degenerationOccurred)
        {
            firstPassMs = Math.Min(firstPassMs, OpusMtTranslatorOptions.PartialLatencyBudget.TotalMilliseconds);
        }

        RecordLatency(firstPassMs);
        return new RouteOutput(joined, allFellBack, SingleSegmentRetried: segmentCount == 1 && retriedAny);
    }

    private void TranslateLegWithDegenerationGuard(
        OpusMtPackModel model,
        string legSourceLanguage,
        IReadOnlyList<string> originalSegments,
        string[] current,
        bool[] fellBack,
        int[] activeIndices,
        string[] legInputs,
        ref bool retriedAny,
        ref bool degenerationOccurred,
        ref TimeSpan retryElapsed,
        CancellationToken cancellationToken)
    {
        var shapes = new OpusMtSegmentShape[legInputs.Length];
        var shapedInputs = new string[legInputs.Length];
        for (int k = 0; k < legInputs.Length; k++)
        {
            shapes[k] = OpusMtText.ShapeSegment(legInputs[k], legSourceLanguage);
            shapedInputs[k] = shapes[k].ShapedText;
        }

        long firstPassStart = _timeProvider.GetTimestamp();
        string[] initialRawOutputs = TranslateInBatches(model, shapedInputs, retry: false, cancellationToken, out int[] initialDecodeLimits);
        TimeSpan firstPassElapsed = _timeProvider.GetElapsedTime(firstPassStart);

        List<(int ActiveIndex, OpusMtDegenerationReason Reason, bool HitCap)>? degenerated = null;
        for (int k = 0; k < legInputs.Length; k++)
        {
            string restored = OpusMtText.RestoreShapedOutput(initialRawOutputs[k], shapes[k]);
            if (OpusMtDegenerationGuard.IsDegenerated(legInputs[k], restored, out OpusMtDegenerationReason reason))
            {
                bool hitCap = HitDecodingCap(initialRawOutputs[k], initialDecodeLimits[k]);
                degenerated ??= new List<(int, OpusMtDegenerationReason, bool)>(legInputs.Length);
                degenerated.Add((k, reason, hitCap));
            }
            else
            {
                current[activeIndices[k]] = restored;
            }
        }

        if (degenerated is null)
        {
            return;
        }

        degenerationOccurred = true;
        cancellationToken.ThrowIfCancellationRequested();

        int maxInitialDecodeLimit = 0;
        for (int i = 0; i < initialDecodeLimits.Length; i++)
        {
            if (initialDecodeLimits[i] > maxInitialDecodeLimit)
            {
                maxInitialDecodeLimit = initialDecodeLimits[i];
            }
        }

        TimeSpan firstPassBudget = ComputeRetryFirstPassBudget(maxInitialDecodeLimit);
        bool budgetExceeded = firstPassElapsed >= firstPassBudget;
        List<(int ActiveIndex, OpusMtDegenerationReason Reason)>? toRetry = null;
        int immediateFallbacks = 0;
        OpusMtDegenerationReason lastSkipReason = OpusMtDegenerationReason.None;
        bool skippedForCap = false;
        bool skippedForMissingToken = false;

        for (int d = 0; d < degenerated.Count; d++)
        {
            (int activeIdx, OpusMtDegenerationReason reason, bool hitCap) = degenerated[d];
            bool missingToken = reason == OpusMtDegenerationReason.MissingSourceToken;
            if (budgetExceeded || hitCap || missingToken)
            {
                int segmentIndex = activeIndices[activeIdx];
                current[segmentIndex] = originalSegments[segmentIndex];
                fellBack[segmentIndex] = true;
                immediateFallbacks++;
                lastSkipReason = reason;
                skippedForCap |= hitCap;
                skippedForMissingToken |= missingToken;
            }
            else
            {
                toRetry ??= new List<(int, OpusMtDegenerationReason)>(degenerated.Count);
                toRetry.Add((activeIdx, reason));
            }
        }

        if (immediateFallbacks > 0)
        {
            string skipCause = budgetExceeded
                ? "first-pass latency budget exceeded"
                : skippedForMissingToken
                    ? "missing protected source token"
                    : skippedForCap
                        ? "decoding cap approached"
                        : "budget skipped";
            EmitLog(
                OpusMtLogLevel.Warning,
                "degeneration.fallback",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration detected ({lastSkipReason}); skipped retry ({skipCause}) and fell back to source text for {immediateFallbacks} segment(s)."));
        }

        if (toRetry is null)
        {
            return;
        }

        retriedAny = true;
        EmitLog(
            OpusMtLogLevel.Warning,
            "degeneration.retry",
            string.Create(
                CultureInfo.InvariantCulture,
                $"Degeneration detected ({toRetry[0].Reason}) in {toRetry.Count} segment(s); retrying once with greedy stricter penalty."));

        var retryInputs = new string[toRetry.Count];
        for (int r = 0; r < toRetry.Count; r++)
        {
            retryInputs[r] = shapedInputs[toRetry[r].ActiveIndex];
        }

        TimeSpan retryTimeout = ComputeRetryAttemptTimeout(firstPassElapsed);

        long retryStart = _timeProvider.GetTimestamp();
        string[] retryRawOutputs;
        using var retryTimeoutCts = new CancellationTokenSource(retryTimeout, _timeProvider);
        using var retryLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, retryTimeoutCts.Token);
        try
        {
            retryRawOutputs = TranslateInBatches(model, retryInputs, retry: true, retryLinked.Token, out _);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && retryTimeoutCts.IsCancellationRequested)
        {
            retryElapsed += _timeProvider.GetElapsedTime(retryStart);
            for (int r = 0; r < toRetry.Count; r++)
            {
                int segmentIndex = activeIndices[toRetry[r].ActiveIndex];
                current[segmentIndex] = originalSegments[segmentIndex];
                fellBack[segmentIndex] = true;
            }

            EmitLog(
                OpusMtLogLevel.Warning,
                "degeneration.fallback",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration retry exceeded {retryTimeout.TotalMilliseconds:F0} ms deadline; fell back to source text for {toRetry.Count} segment(s)."));
            return;
        }
        catch (OpusMtException ex)
        {
            retryElapsed += _timeProvider.GetElapsedTime(retryStart);
            for (int r = 0; r < toRetry.Count; r++)
            {
                int segmentIndex = activeIndices[toRetry[r].ActiveIndex];
                current[segmentIndex] = originalSegments[segmentIndex];
                fellBack[segmentIndex] = true;
            }

            EmitLog(
                OpusMtLogLevel.Warning,
                "degeneration.fallback",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration retry failed ({ex.Kind}); fell back to source text for {toRetry.Count} segment(s)."));
            return;
        }

        retryElapsed += _timeProvider.GetElapsedTime(retryStart);

        int recoveredCount = 0;
        int fallbackCount = 0;
        OpusMtDegenerationReason lastFallbackReason = OpusMtDegenerationReason.None;
        for (int r = 0; r < toRetry.Count; r++)
        {
            int activeIdx = toRetry[r].ActiveIndex;
            int segmentIndex = activeIndices[activeIdx];
            string candidate = OpusMtText.RestoreShapedOutput(retryRawOutputs[r], shapes[activeIdx]);
            OpusMtDegenerationReason retryReason = OpusMtDegenerationReason.None;
            if (string.IsNullOrWhiteSpace(candidate)
                || OpusMtDegenerationGuard.IsDegenerated(legInputs[activeIdx], candidate, out retryReason))
            {
                current[segmentIndex] = originalSegments[segmentIndex];
                fellBack[segmentIndex] = true;
                fallbackCount++;
                lastFallbackReason = retryReason == OpusMtDegenerationReason.None ? toRetry[r].Reason : retryReason;
            }
            else
            {
                current[segmentIndex] = candidate;
                recoveredCount++;
            }
        }

        if (recoveredCount > 0)
        {
            EmitLog(
                OpusMtLogLevel.Information,
                "degeneration.recovered",
                string.Create(CultureInfo.InvariantCulture, $"Recovered {recoveredCount} degenerated segment(s) on retry."));
        }

        if (fallbackCount > 0)
        {
            EmitLog(
                OpusMtLogLevel.Warning,
                "degeneration.fallback",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration persisted after retry ({lastFallbackReason}); fell back to source text for {fallbackCount} segment(s)."));
        }
    }

    private string[] TranslateInBatches(
        OpusMtPackModel model,
        IReadOnlyList<string> segments,
        bool retry,
        CancellationToken cancellationToken,
        out int[] decodeLimits)
    {
        var translated = new string[segments.Count];
        decodeLimits = new int[segments.Count];
        int batchSize = OpusMtTranslatorOptions.MaxBatchSize;
        for (int offset = 0; offset < segments.Count; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(batchSize, segments.Count - offset);
            string[] batch = new string[count];
            for (int i = 0; i < count; i++)
            {
                batch[i] = segments[offset + i];
            }

            OpusMtNativeTranslateOptions options = retry
                ? CreateRetryTranslateOptions(batch)
                : CreateTranslateOptions(batch);
            for (int i = 0; i < count; i++)
            {
                decodeLimits[offset + i] = options.MaxDecodingLength;
            }

            string[] output = model.Translate(batch, options, cancellationToken);
            Array.Copy(output, 0, translated, offset, count);
        }

        return translated;
    }

    private OpusMtNativeTranslateOptions CreateTranslateOptions(IReadOnlyList<string> batch) => new()
    {
        StructSize = Marshal.SizeOf<OpusMtNativeTranslateOptions>(),
        BeamSize = _options.BeamSize,
        NoRepeatNgramSize = _options.NoRepeatNgramSize,
        RepetitionPenalty = _options.RepetitionPenalty,
        MaxInputTokens = OpusMtTranslatorOptions.MaxInputTokens,
        MaxDecodingLength = ComputeMaxDecodingLength(batch, retry: false),
    };

    private OpusMtNativeTranslateOptions CreateRetryTranslateOptions(IReadOnlyList<string> batch)
    {
        // Keep retry greedy (beam_size = 1) so CTranslate2's per-token cancel callback remains active,
        // keep no_repeat_ngram_size = 3 so Vietnamese 2-syllable function words are preserved, and raise penalty.
        int retryNoRepeat = _options.NoRepeatNgramSize == 0
            ? OpusMtTranslatorOptions.DefaultNoRepeatNgramSize
            : Math.Max(_options.NoRepeatNgramSize, OpusMtTranslatorOptions.DefaultNoRepeatNgramSize);
        float retryPenalty = Math.Min(4.0f, Math.Max(_options.RepetitionPenalty + 0.2f, 1.4f));
        int initialLimit = ComputeMaxDecodingLength(batch, retry: false);
        int retryLimit = Math.Min(ComputeMaxDecodingLength(batch, retry: true), initialLimit);

        return new OpusMtNativeTranslateOptions
        {
            StructSize = Marshal.SizeOf<OpusMtNativeTranslateOptions>(),
            BeamSize = OpusMtTranslatorOptions.DefaultBeamSize,
            NoRepeatNgramSize = retryNoRepeat,
            RepetitionPenalty = retryPenalty,
            MaxInputTokens = OpusMtTranslatorOptions.MaxInputTokens,
            MaxDecodingLength = retryLimit,
        };
    }

    internal static TimeSpan ComputeRetryFirstPassBudget(int initialDecodeLimit) =>
        TimeSpan.FromMilliseconds(Math.Clamp(
            initialDecodeLimit * RetryBudgetMsPerDecodeToken,
            MinRetryFirstPassBudget.TotalMilliseconds,
            MaxRetryFirstPassBudget.TotalMilliseconds));

    internal static TimeSpan ComputeRetryAttemptTimeout(TimeSpan firstPassElapsed) =>
        TimeSpan.FromMilliseconds(Math.Clamp(
            (firstPassElapsed.TotalMilliseconds * 1.5) + 150.0,
            MinRetryAttemptTimeout.TotalMilliseconds,
            MaxRetryAttemptTimeout.TotalMilliseconds));

    private static bool HitDecodingCap(string output, int decodeLimit)
    {
        if (string.IsNullOrEmpty(output) || decodeLimit <= 0)
        {
            return false;
        }

        // Vietnamese words average ~1.3–1.5 SentencePiece tokens, so reaching ~2/3 of the token cap in words signals a cap hit.
        int threshold = Math.Max(16, (decodeLimit * 2) / 3);
        return OpusMtDegenerationGuard.CountEffectiveUnits(output) >= threshold;
    }

    private static int ComputeMaxDecodingLength(IReadOnlyList<string> batch, bool retry)
    {
        int maxUnits = 1;
        int maxChars = 1;
        for (int i = 0; i < batch.Count; i++)
        {
            string line = batch[i];
            if (line.Length > maxChars)
            {
                maxChars = line.Length;
            }

            int units = OpusMtDegenerationGuard.CountEffectiveUnits(line);
            if (units > maxUnits)
            {
                maxUnits = units;
            }
        }

        int limit = retry
            ? Math.Max(maxUnits * 4, (maxChars * 3) / 2) + 12
            : Math.Max(maxUnits * 6, maxChars * 2) + 24;
        int floor = retry ? 20 : 32;
        return Math.Clamp(limit, floor, OpusMtTranslatorOptions.MaxDecodingLength);
    }

    // Caller holds _gate. Returns the route's packs in route order (the live _loaded list, which is then in that order).
    // Every pack file is checked before anything is released; packs the route does not need are released before new
    // ones load, so at most two are resident. A failed or cancelled load releases the legs it loaded itself, and
    // LoadedPackIds always mirrors what is resident.
    private IReadOnlyList<OpusMtPackModel> EnsureLoaded(OpusMtRoute route, CancellationToken cancellationToken)
    {
        if (IsLoadedInRouteOrder(route))
        {
            return _loaded;
        }

        IOpusMtNative native = GetNative();
        foreach (string packId in route.PackIds)
        {
            if (FindLoaded(packId) is null)
            {
                ThrowIfPackMissing(packId);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        ResetLatency();
        var added = new List<OpusMtPackModel>(route.PackIds.Count);
        try
        {
            for (int i = _loaded.Count - 1; i >= 0; i--)
            {
                if (!route.PackIds.Contains(_loaded[i].PackId))
                {
                    string packId = _loaded[i].PackId;
                    _loaded[i].Dispose();
                    _loaded.RemoveAt(i);
                    EmitLog(OpusMtLogLevel.Information, "unload", $"Released pack {packId}.");
                }
            }

            var models = new OpusMtPackModel[route.PackIds.Count];
            for (int i = 0; i < models.Length; i++)
            {
                string packId = route.PackIds[i];
                OpusMtPackModel? model = FindLoaded(packId);
                if (model is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    model = LoadPack(native, packId);
                    _loaded.Add(model);
                    added.Add(model);
                }

                models[i] = model;
            }

            _loaded.Clear();
            _loaded.AddRange(models);
            return _loaded;
        }
        catch
        {
            foreach (OpusMtPackModel model in added)
            {
                _loaded.Remove(model);
                model.Dispose();
                EmitLog(OpusMtLogLevel.Information, "unload", $"Released pack {model.PackId} after the route failed to load.");
            }

            throw;
        }
        finally
        {
            SyncLoadedPackIds();
        }
    }

    // Caller holds _gate.
    private bool IsLoadedInRouteOrder(OpusMtRoute route)
    {
        if (_loaded.Count != route.PackIds.Count)
        {
            return false;
        }

        for (int i = 0; i < _loaded.Count; i++)
        {
            if (!string.Equals(_loaded[i].PackId, route.PackIds[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // Caller holds _gate.
    private OpusMtPackModel? FindLoaded(string packId)
    {
        foreach (OpusMtPackModel model in _loaded)
        {
            if (string.Equals(model.PackId, packId, StringComparison.Ordinal))
            {
                return model;
            }
        }

        return null;
    }

    // Caller holds _gate.
    private void SyncLoadedPackIds()
    {
        if (_loaded.Count == 0)
        {
            _loadedPackIds = [];
            return;
        }

        string[] ids = new string[_loaded.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = _loaded[i].PackId;
        }

        _loadedPackIds = ids;
    }

    private void ThrowIfPackMissing(string packId)
    {
        string directory = Path.Combine(_options.PackRootDirectory, packId);
        foreach (string file in RequiredPackFiles)
        {
            if (!File.Exists(Path.Combine(directory, file)))
            {
                EmitLog(OpusMtLogLevel.Warning, "load.failed", string.Create(CultureInfo.InvariantCulture, $"{OpusMtErrorKind.PackMissing}: pack {packId}."));
                throw new OpusMtException(OpusMtErrorKind.PackMissing, $"Translation pack '{packId}' is not installed.");
            }
        }
    }

    private OpusMtPackModel LoadPack(IOpusMtNative native, string packId)
    {
        string directory = Path.Combine(_options.PackRootDirectory, packId);
        try
        {
            long started = Stopwatch.GetTimestamp();
            OpusMtPackModel model = OpusMtPackModel.Load(native, packId, directory, _options.IntraThreads);
            EmitLog(
                OpusMtLogLevel.Information,
                "load.succeeded",
                string.Create(CultureInfo.InvariantCulture, $"Loaded pack {packId} in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms."));
            return model;
        }
        catch (OpusMtException ex)
        {
            EmitLog(OpusMtLogLevel.Warning, "load.failed", string.Create(CultureInfo.InvariantCulture, $"{ex.Kind}: pack {packId}."));
            throw;
        }
    }

    private IOpusMtNative GetNative()
    {
        if (_native is not null)
        {
            return _native;
        }

        IOpusMtNative native;
        try
        {
            native = _nativeFactory();
        }
        catch (OpusMtException ex)
        {
            EmitLog(OpusMtLogLevel.Warning, "native.unavailable", ex.Kind.ToString());
            throw;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or IOException)
        {
            EmitLog(OpusMtLogLevel.Warning, "native.unavailable", ex.GetType().Name);
            throw new OpusMtException(OpusMtErrorKind.NativeLibraryUnavailable, "The local translation engine could not be loaded.");
        }

        int version = native.AbiVersion();
        if (version != OpusMtNative.ExpectedAbiVersion)
        {
            EmitLog(OpusMtLogLevel.Warning, "native.incompatible", string.Create(CultureInfo.InvariantCulture, $"ABI {version}."));
            throw new OpusMtException(
                OpusMtErrorKind.IncompatibleNativeLibrary,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The local translation engine has ABI version {version}; version {OpusMtNative.ExpectedAbiVersion} is required."));
        }

        _native = native;
        return native;
    }

    // Caller holds _gate.
    private void UnloadAll()
    {
        ResetLatency();
        if (_loaded.Count == 0)
        {
            return;
        }

        int count = _loaded.Count;
        foreach (OpusMtPackModel model in _loaded)
        {
            model.Dispose();
        }

        _loaded.Clear();
        _loadedPackIds = [];
        EmitLog(OpusMtLogLevel.Information, "unload", string.Create(CultureInfo.InvariantCulture, $"Released {count} pack(s)."));
    }

    // Caller holds _gate. A new route or a reload starts a fresh average, so partial captions are allowed again.
    private void ResetLatency()
    {
        _averageCallMs = 0;
        if (!_capabilities.CanAffordPartials)
        {
            _capabilities = new TranslatorCapabilities(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);
        }
    }

    // Caller holds _gate.
    private void RecordLatency(double milliseconds)
    {
        _averageCallMs = _averageCallMs == 0 ? milliseconds : (_averageCallMs * 0.8) + (milliseconds * 0.2);
        bool affordable = _averageCallMs <= OpusMtTranslatorOptions.PartialLatencyBudget.TotalMilliseconds;
        if (affordable != _capabilities.CanAffordPartials)
        {
            _capabilities = new TranslatorCapabilities(TranslatorKind.Local, affordable, maxConcurrency: 1);
        }
    }

    private async Task WaitGateAsync(CancellationToken cancellationToken) =>
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

    private void ReleaseGate()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                UnloadAll();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private void EmitLog(OpusMtLogLevel level, string eventName, string message)
    {
        Action<OpusMtLogEntry>? log = _options.Log;
        if (log is null)
        {
            return;
        }

        try
        {
            log(new OpusMtLogEntry(level, eventName, message));
        }
        catch (Exception)
        {
            // Logging failures must never break translation calls.
        }
    }
}
