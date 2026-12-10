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

    // Guarded by _gate. Enhanced packs that failed to load; never retried by this instance. Bounded by the
    // enhanced pack count (OpusMtRoute.EnhancedPackIds).
    private readonly HashSet<string> _failedEnhancedPacks = new(StringComparer.Ordinal);
    // Guarded by _gate. Bounded 64-entry LRU cache of completed leading sentences and speculative clauses; cleared
    // whenever the language pair, glossary, or resident packs change, and on unload/dispose.
    private readonly OpusMtClauseCache _clauseCache = new();

    private IOpusMtNative? _native;
    private int _abiVersion;

    private CancellationTokenSource _sessionCts = new();
    private volatile string[] _loadedPackIds = [];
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

    /// <summary>
    /// One call at a time on the device. Constant: the caption scheduler paces committed prefixes from the call times
    /// it measures, so this translator never switches partial translation off.
    /// </summary>
    public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);

    /// <summary>Catalog ids of the packs currently held in memory, in route order (an enhanced pack replaces its light pack).</summary>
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
            RouteOutput output = await Task.Run(() => RunRoute(route, text, request.Glossary, request.IsPartial, linked.Token), linked.Token).ConfigureAwait(false);
            if (output.RetryUnavailableReason is not null)
            {
                return TranslationResult.Unavailable(output.RetryUnavailableReason);
            }

            if (output.RejectionReason is not null)
            {
                return TranslationResult.FailedValidation(output.RejectionReason);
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
                    "degeneration.rejected",
                    string.Create(CultureInfo.InvariantCulture, $"Retry output failed sanitisation ({sanitized.FailureReason}); suppressing source passthrough."));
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

    private readonly record struct RouteOutput(
        string Text,
        string? RejectionReason,
        string? RetryUnavailableReason,
        bool SingleSegmentRetried)
    {
        public bool Failed => RejectionReason is not null || RetryUnavailableReason is not null;
    }

    // Runs on a pool thread while holding _gate.
    private RouteOutput RunRoute(OpusMtRoute route, string text, Glossary? glossary, bool isPartial, CancellationToken cancellationToken)
    {
        IReadOnlyList<OpusMtPackModel> models = EnsureLoaded(route, cancellationToken);
        if (route.SourceLanguage == "en")
        {
            text = OpusMtText.CleanEnglishForTranslation(text);
        }

        // A single-segment input packs every sentence into one decode, where Marian stops at the first sentence's
        // <eos>. Decode such sentences separately instead; longer inputs are already split on sentence ends.
        if (text.Length <= OpusMtTranslatorOptions.DefaultMaxSegmentChars && OpusMtText.FindInnerSentenceEnd(text, 0) < text.Length)
        {
            return RunSentences(route, models, text, glossary, isPartial, cancellationToken);
        }

        bool forceTechnical = route.SourceLanguage == "en"
            && route.TargetLanguage == "vi"
            && OpusMtEnhancedTerms.IsTechnical(text, glossary);

        if (text.Length <= OpusMtTranslatorOptions.DefaultMaxSegmentChars && route.SourceLanguage is "en" or "vi")
        {
            _clauseCache.EnsureScope(route.SourceLanguage, route.TargetLanguage, glossary);
            if (!isPartial && OpusMtText.EndsWithCompletedClause(text) && _clauseCache.TryGet(text, out string cachedExact, forceTechnical))
            {
                return new RouteOutput(cachedExact, RejectionReason: null, RetryUnavailableReason: null, SingleSegmentRetried: false);
            }

            // Speculative partial-clause MT: on live partials or when any leading clause is already cached from an
            // earlier partial, reuse cached leading clauses in 0 ms and decode only the uncached trailing clause(s).
            // Cold finals <= LongClauseSplitThresholdChars without cached clauses stay a single batch=1 decode (faster
            // and lower peak native RAM on Transformer-big CPU packs than cold multi-clause batching).
            if (OpusMtText.TrySplitSpeculativeClauses(text) is { } speculativeClauses
                && (isPartial || HasCachedLeadingClause(speculativeClauses, forceTechnical)))
            {
                return RunClauses(route, models, speculativeClauses, glossary, forceTechnical, cancellationToken);
            }

            // Pre-split cold long single-sentence/run-on segments (> 140 chars) at clause/word boundaries so
            // MarianMT stays inside its fast latency envelope without truncation/timeout.
            if (OpusMtText.TrySplitLongClauses(text) is { } longClauses)
            {
                return RunClauses(route, models, longClauses, glossary, forceTechnical, cancellationToken);
            }
        }

        IReadOnlyList<string> originalSegments = OpusMtText.Segment(text, OpusMtTranslatorOptions.DefaultMaxSegmentChars, OpusMtTranslatorOptions.MaxSegments);
        var current = new string[originalSegments.Count];
        for (int i = 0; i < current.Length; i++)
        {
            current[i] = originalSegments[i];
        }

        RouteOutput output = TranslateSegments(route, models, current, glossary, cancellationToken);
        if (output.Failed)
        {
            return output;
        }

        string joined = OpusMtText.Join(current, route.TargetLanguage);
        if (isPartial && current.Length == 1 && route.SourceLanguage is "en" or "vi" && OpusMtText.EndsWithCompletedClause(text))
        {
            _clauseCache.EnsureScope(route.SourceLanguage, route.TargetLanguage, glossary);
            RememberClause(route, text, joined, forceTechnical);
        }

        return output with { Text = joined };
    }

    // Caller holds _gate.
    private bool HasCachedLeadingClause(string[] clauses, bool forceTechnicalContext)
    {
        for (int i = 0; i < clauses.Length - 1; i++)
        {
            if (_clauseCache.TryGet(clauses[i], out _, forceTechnicalContext))
            {
                return true;
            }
        }

        return false;
    }

    // Caller holds _gate. Reuses cached leading clauses, batch-decodes only uncached clauses while propagating the
    // full sentence's technical context, caches newly completed leading clauses, and lowercases continuation clauses.
    private RouteOutput RunClauses(
        OpusMtRoute route,
        IReadOnlyList<OpusMtPackModel> models,
        string[] sourceClauses,
        Glossary? glossary,
        bool forceTechnicalContext,
        CancellationToken cancellationToken)
    {
        _clauseCache.EnsureScope(route.SourceLanguage, route.TargetLanguage, glossary);

        var parts = new string[sourceClauses.Length];
        int pending = 0;
        for (int i = 0; i < sourceClauses.Length; i++)
        {
            // Completed leading clauses (and exact completed trailing clauses already cached from an earlier call)
            // are reused directly in 0 ms because local greedy decoding is deterministic within the cache scope.
            bool canReuse = i < sourceClauses.Length - 1 || OpusMtText.EndsWithCompletedClause(sourceClauses[i]);
            if (canReuse && _clauseCache.TryGet(sourceClauses[i], out string cached, forceTechnicalContext))
            {
                parts[i] = cached;
            }
            else
            {
                pending++;
            }
        }

        RouteOutput output = new(string.Empty, RejectionReason: null, RetryUnavailableReason: null, SingleSegmentRetried: false);
        if (pending > 0)
        {
            var batch = new string[pending];
            for (int i = 0, k = 0; i < sourceClauses.Length; i++)
            {
                if (parts[i] is null)
                {
                    batch[k++] = sourceClauses[i];
                }
            }

            output = TranslateSegments(route, models, batch, glossary, cancellationToken, forceTechnicalContext);
            if (output.Failed)
            {
                return output;
            }

            for (int i = 0, k = 0; i < sourceClauses.Length; i++)
            {
                if (parts[i] is not null)
                {
                    continue;
                }

                string translated = batch[k++];
                parts[i] = translated;
                if (i < sourceClauses.Length - 1 || OpusMtText.EndsWithCompletedClause(sourceClauses[i]))
                {
                    RememberClause(route, sourceClauses[i], translated, forceTechnicalContext);
                }
            }
        }

        // Preserve leading clause punctuation (','/';'/':') if Marian turned it into '.', and lowercase continuations.
        for (int i = 0; i < parts.Length - 1; i++)
        {
            parts[i] = OpusMtText.PreserveLeadingClausePunctuation(parts[i], sourceClauses[i]);
        }

        for (int i = 1; i < parts.Length; i++)
        {
            parts[i] = OpusMtText.LowercaseContinuation(parts[i], sourceClauses[i]);
        }

        return output with
        {
            Text = OpusMtText.Join(parts, route.TargetLanguage),
            SingleSegmentRetried = parts.Length == 1 && output.SingleSegmentRetried,
        };
    }

    // Completed leading sentences (and already-cached completed trailing sentences on finals) come from the cache.
    // Long or clause-cached inner sentences are delegated to RunClauses so cached leading clauses are reused in 0 ms
    // and multi-sentence segments stay bounded in latency.
    private RouteOutput RunSentences(OpusMtRoute route, IReadOnlyList<OpusMtPackModel> models, string text,
        Glossary? glossary, bool isPartial, CancellationToken cancellationToken)
    {
        _clauseCache.EnsureScope(route.SourceLanguage, route.TargetLanguage, glossary);
        bool forceTechnical = route.SourceLanguage == "en"
            && route.TargetLanguage == "vi"
            && OpusMtEnhancedTerms.IsTechnical(text, glossary);

        var sentences = new List<string>(4);
        int start = 0;
        while (start < text.Length)
        {
            int end = OpusMtText.FindInnerSentenceEnd(text, start);
            ReadOnlySpan<char> sentence = text.AsSpan(start, end - start).Trim();
            if (!sentence.IsEmpty)
            {
                sentences.Add(sentence.ToString());
            }

            start = end;
        }

        var parts = new string[sentences.Count];
        int pending = 0;
        bool latinClauseRoute = route.SourceLanguage is "en" or "vi";
        for (int i = 0; i < parts.Length; i++)
        {
            string sentence = sentences[i];
            bool isLeading = i < parts.Length - 1;
            bool canReuseWhole = isLeading || (!isPartial && OpusMtText.EndsWithCompletedClause(sentence));
            if (canReuseWhole && _clauseCache.TryGet(sentence, out string cached, forceTechnical))
            {
                parts[i] = cached;
                continue;
            }

            if (latinClauseRoute)
            {
                string[]? innerClauses = null;
                if (OpusMtText.TrySplitSpeculativeClauses(sentence) is { } spec
                    && ((isPartial && !isLeading) || HasCachedLeadingClause(spec, forceTechnical)))
                {
                    innerClauses = spec;
                }
                else if (OpusMtText.TrySplitLongClauses(sentence) is { } longParts)
                {
                    innerClauses = longParts;
                }

                if (innerClauses is not null)
                {
                    RouteOutput clauseOutput = RunClauses(route, models, innerClauses, glossary, forceTechnical, cancellationToken);
                    if (clauseOutput.Failed)
                    {
                        return clauseOutput;
                    }

                    parts[i] = clauseOutput.Text;
                    if (isLeading || (isPartial && OpusMtText.EndsWithCompletedClause(sentence)))
                    {
                        RememberClause(route, sentence, clauseOutput.Text, forceTechnical);
                    }

                    continue;
                }
            }

            pending++;
        }

        RouteOutput output = new(string.Empty, RejectionReason: null, RetryUnavailableReason: null, SingleSegmentRetried: false);
        if (pending > 0)
        {
            var batch = new string[pending];
            for (int i = 0, k = 0; i < parts.Length; i++)
            {
                if (parts[i] is null)
                {
                    batch[k++] = sentences[i];
                }
            }

            output = TranslateSegments(route, models, batch, glossary, cancellationToken, forceTechnical);
            if (output.Failed)
            {
                return output;
            }

            for (int i = 0, k = 0; i < parts.Length; i++)
            {
                if (parts[i] is not null)
                {
                    continue;
                }

                string translated = batch[k++];
                parts[i] = translated;
                if (i < parts.Length - 1 || (isPartial && OpusMtText.EndsWithCompletedClause(sentences[i])))
                {
                    RememberClause(route, sentences[i], translated, forceTechnical);
                }
            }
        }

        return output with
        {
            Text = OpusMtText.Join(parts, route.TargetLanguage),
            SingleSegmentRetried = parts.Length == 1 && output.SingleSegmentRetried,
        };
    }

    // Caller holds _gate.
    private void RememberClause(OpusMtRoute route, string source, string translated, bool technicalContext = false)
    {
        if (source.Length > OpusMtClauseCache.MaxSourceChars || translated.Length > OpusMtClauseCache.MaxTargetChars ||
            !_options.OutputSanitizer.Sanitize(translated, source, route.SourceLanguage, route.TargetLanguage).IsValid)
        {
            return;
        }

        _clauseCache.Remember(source, translated, technicalContext);
    }

    // Caller holds _gate.
    private void ClearSentenceCache() => _clauseCache.Clear();

    // Translates current in place through every leg of the route; the returned Text is empty.
    private RouteOutput TranslateSegments(OpusMtRoute route, IReadOnlyList<OpusMtPackModel> models, string[] current,
        Glossary? glossary, CancellationToken cancellationToken, bool forceTechnicalContext = false)
    {
        bool retriedAny = false;
        string? rejectionReason = null;
        string? retryUnavailableReason = null;
        for (int leg = 0; leg < models.Count; leg++)
        {
            string legSourceLanguage = leg == 0 ? route.SourceLanguage : "en";
            string legTargetLanguage = leg == models.Count - 1 ? route.TargetLanguage : "en";
            TranslateLegWithDegenerationGuard(
                models[leg],
                legSourceLanguage,
                legTargetLanguage,
                current,
                glossary,
                forceTechnicalContext && legSourceLanguage == "en" && legTargetLanguage == "vi",
                ref retriedAny,
                ref rejectionReason,
                ref retryUnavailableReason,
                cancellationToken);

            if (rejectionReason is not null || retryUnavailableReason is not null)
            {
                break;
            }
        }

        return new RouteOutput(string.Empty, rejectionReason, retryUnavailableReason, SingleSegmentRetried: current.Length == 1 && retriedAny);
    }

    private void TranslateLegWithDegenerationGuard(
        OpusMtPackModel model,
        string legSourceLanguage,
        string legTargetLanguage,
        string[] current,
        Glossary? glossary,
        bool forceTechnicalContext,
        ref bool retriedAny,
        ref string? rejectionReason,
        ref string? retryUnavailableReason,
        CancellationToken cancellationToken)
    {
        int segmentCount = current.Length;
        var shapes = new OpusMtSegmentShape[segmentCount];
        var shapedInputs = new string[segmentCount];
        bool englishToVietnamese = legSourceLanguage == "en" && legTargetLanguage == "vi";
        OpusMtPlaceholderMasker[]? masks = englishToVietnamese ? new OpusMtPlaceholderMasker[segmentCount] : null;
        for (int k = 0; k < segmentCount; k++)
        {
            (shapes[k], shapedInputs[k]) = PrepareInput(current[k], legSourceLanguage, model, glossary, masks, k, forceTechnicalContext);
        }

        long firstPassStart = _timeProvider.GetTimestamp();
        string[] initialRawOutputs = TranslateInBatches(model, shapedInputs, retry: false, cancellationToken, out int[] initialDecodeLimits);
        TimeSpan firstPassElapsed = _timeProvider.GetElapsedTime(firstPassStart);

        List<(int SegmentIndex, OpusMtDegenerationReason Reason, bool HitCap)>? degenerated = null;
        for (int k = 0; k < segmentCount; k++)
        {
            OpusMtPlaceholderMasker mask = masks?[k] ?? default;
            string restored = RestoreOutput(current[k], initialRawOutputs[k], mask, shapes[k], englishToVietnamese);
            if (IsRejected(current[k], restored, legSourceLanguage, legTargetLanguage, englishToVietnamese, mask, out OpusMtDegenerationReason reason))
            {
                bool hitCap = HitDecodingCap(initialRawOutputs[k], initialDecodeLimits[k]);
                degenerated ??= new List<(int, OpusMtDegenerationReason, bool)>(segmentCount);
                degenerated.Add((k, reason, hitCap));
            }
            else
            {
                current[k] = restored;
            }
        }

        if (degenerated is null)
        {
            return;
        }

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
        List<(int SegmentIndex, OpusMtDegenerationReason Reason)>? toRetry = null;
        int immediateRejections = 0;
        OpusMtDegenerationReason lastSkipReason = OpusMtDegenerationReason.None;
        bool skippedForCap = false;
        bool skippedForMissingToken = false;

        for (int d = 0; d < degenerated.Count; d++)
        {
            (int segmentIndex, OpusMtDegenerationReason reason, bool hitCap) = degenerated[d];
            bool missingToken = reason == OpusMtDegenerationReason.MissingSourceToken;
            if (budgetExceeded || hitCap || missingToken)
            {
                immediateRejections++;
                lastSkipReason = reason;
                skippedForCap |= hitCap;
                skippedForMissingToken |= missingToken;
            }
            else
            {
                toRetry ??= new List<(int, OpusMtDegenerationReason)>(degenerated.Count);
                toRetry.Add((segmentIndex, reason));
            }
        }

        if (immediateRejections > 0)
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
                "degeneration.rejected",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration detected ({lastSkipReason}); skipped retry ({skipCause}) and rejected {immediateRejections} segment(s) without source passthrough."));
            rejectionReason = string.Create(
                CultureInfo.InvariantCulture,
                $"Local translation rejected ({lastSkipReason}, {skipCause}); source text was not passed through.");
            return;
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

        // A numeric or unit mismatch retries with the English numbers written as digits, which Marian copies reliably.
        var retryInputs = new string[toRetry.Count];
        var retryShapes = new OpusMtSegmentShape[toRetry.Count];
        var retryMasks = new OpusMtPlaceholderMasker[toRetry.Count];
        for (int r = 0; r < toRetry.Count; r++)
        {
            int segmentIndex = toRetry[r].SegmentIndex;
            retryInputs[r] = shapedInputs[segmentIndex];
            retryShapes[r] = shapes[segmentIndex];
            retryMasks[r] = masks?[segmentIndex] ?? default;
            if (toRetry[r].Reason is OpusMtDegenerationReason.NumericMismatch or OpusMtDegenerationReason.UnitMismatch
                && OpusMtFactGuard.DigitizeEnglishNumbers(current[segmentIndex]) is { } digitized)
            {
                OpusMtPlaceholderMasker[] single = new OpusMtPlaceholderMasker[1];
                (retryShapes[r], retryInputs[r]) = PrepareInput(digitized, legSourceLanguage, model, glossary, masks is null ? null : single, 0, forceTechnicalContext);
                retryMasks[r] = single[0];
            }
        }

        TimeSpan retryTimeout = ComputeRetryAttemptTimeout(firstPassElapsed);

        string[] retryRawOutputs;
        using var retryTimeoutCts = new CancellationTokenSource(retryTimeout, _timeProvider);
        using var retryLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, retryTimeoutCts.Token);
        try
        {
            retryRawOutputs = TranslateInBatches(model, retryInputs, retry: true, retryLinked.Token, out _);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && retryTimeoutCts.IsCancellationRequested)
        {
            EmitLog(
                OpusMtLogLevel.Warning,
                "degeneration.rejected",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration retry exceeded {retryTimeout.TotalMilliseconds:F0} ms deadline; rejected {toRetry.Count} segment(s) without source passthrough."));
            retryUnavailableReason = string.Create(
                CultureInfo.InvariantCulture,
                $"Local translation retry timed out after {retryTimeout.TotalMilliseconds:F0} ms.");
            return;
        }
        catch (OpusMtException ex)
        {
            EmitLog(
                OpusMtLogLevel.Warning,
                "degeneration.rejected",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration retry failed ({ex.Kind}); rejected {toRetry.Count} segment(s) without source passthrough."));
            retryUnavailableReason = ex.ToReason();
            return;
        }

        int recoveredCount = 0;
        int rejectedCount = 0;
        OpusMtDegenerationReason lastRejectReason = OpusMtDegenerationReason.None;
        for (int r = 0; r < toRetry.Count; r++)
        {
            int segmentIndex = toRetry[r].SegmentIndex;
            OpusMtPlaceholderMasker mask = retryMasks[r];
            string candidate = RestoreOutput(current[segmentIndex], retryRawOutputs[r], mask, retryShapes[r], englishToVietnamese);
            OpusMtDegenerationReason retryReason = OpusMtDegenerationReason.None;
            if (string.IsNullOrWhiteSpace(candidate)
                || IsRejected(current[segmentIndex], candidate, legSourceLanguage, legTargetLanguage, englishToVietnamese, mask, out retryReason))
            {
                rejectedCount++;
                lastRejectReason = retryReason == OpusMtDegenerationReason.None ? toRetry[r].Reason : retryReason;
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

        if (rejectedCount > 0)
        {
            EmitLog(
                OpusMtLogLevel.Warning,
                "degeneration.rejected",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Degeneration persisted after retry ({lastRejectReason}); rejected {rejectedCount} segment(s) without source passthrough."));
            rejectionReason = string.Create(
                CultureInfo.InvariantCulture,
                $"Local translation failed quality guard after retry ({lastRejectReason}); source text was not passed through.");
        }
    }

    // en->vi legs mask technical terms: enhanced packs with the selective policy (OpusMtEnhancedTerms), light packs
    // with the default tech glossary.
    private static (OpusMtSegmentShape Shape, string Input) PrepareInput(
        string segment,
        string sourceLanguage,
        OpusMtPackModel model,
        Glossary? glossary,
        OpusMtPlaceholderMasker[]? masks,
        int index,
        bool forceTechnicalContext = false)
    {
        OpusMtSegmentShape shape = OpusMtText.ShapeSegment(segment, sourceLanguage);
        if (masks is null)
        {
            return (shape, shape.ShapedText);
        }

        Glossary terms = model.Spec.NeedsLanguageToken
            ? OpusMtEnhancedTerms.Select(shape.ShapedText, glossary, forceTechnicalContext)
            : DefaultTechGlossary.WithUserEntries(glossary);
        masks[index] = OpusMtPlaceholderMasker.Mask(shape.ShapedText, terms);
        return (shape, masks[index].Input);
    }

    private static string RestoreOutput(string source, string raw, OpusMtPlaceholderMasker mask, OpusMtSegmentShape shape, bool englishToVietnamese)
    {
        string restored = OpusMtText.RestoreShapedOutput(mask.Restore(raw), shape);
        if (!englishToVietnamese)
        {
            return restored;
        }

        restored = OpusMtText.RepairKnownNames(restored) ?? restored;
        return OpusMtText.RepairLiteralCalques(source, restored);
    }

    // Degeneration for every leg; for en->vi also number and unit fidelity, so a caption never shows a changed fact.
    private static bool IsRejected(
        string source,
        string output,
        string sourceLanguage,
        string targetLanguage,
        bool englishToVietnamese,
        OpusMtPlaceholderMasker mask,
        out OpusMtDegenerationReason reason)
    {
        if (OpusMtDegenerationGuard.IsDegenerated(source, output, sourceLanguage, targetLanguage, out reason, mask))
        {
            return true;
        }

        reason = englishToVietnamese ? OpusMtFactGuard.Check(source, output) : OpusMtDegenerationReason.None;
        return reason != OpusMtDegenerationReason.None;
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
        // Large multilingual Transformer-big packs (NeedsLanguageToken) retain per-batch-size oneDNN primitives
        // and KV-cache scratchpads inside CTranslate2's allocator; keeping them at batch=1 prevents multi-batch
        // private RAM growth, removes cross-clause padding overhead, and preserves immediate per-clause cancellation.
        int batchSize = model.Spec.NeedsLanguageToken ? 1 : OpusMtTranslatorOptions.MaxBatchSize;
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
            ? Math.Max(maxUnits * 3, (maxChars * 3) / 4) + 12
            : Math.Max(maxUnits * 4, maxChars) + 20;
        int floor = retry ? 16 : 24;
        return Math.Clamp(limit, floor, OpusMtTranslatorOptions.MaxDecodingLength);
    }

    // Caller holds _gate. Returns the route's packs in route order (the live _loaded list, which is then in that order).
    // Each leg runs on its first installed candidate (an enhanced pack, then the route's light pack); an enhanced pack
    // that fails to load is remembered and the leg falls back to the light pack. Every leg must have an installed
    // candidate before anything is released; packs the route does not need are released before new ones load, so at
    // most two are resident. A failed or cancelled load releases the legs it loaded itself, and LoadedPackIds always
    // mirrors what is resident.
    private IReadOnlyList<OpusMtPackModel> EnsureLoaded(OpusMtRoute route, CancellationToken cancellationToken)
    {
        if (IsLoadedInRouteOrder(route))
        {
            return _loaded;
        }

        ClearSentenceCache();
        IOpusMtNative native = GetNative();
        for (int leg = 0; leg < route.PackIds.Count; leg++)
        {
            if (FindLoaded(route.PackIds[leg]) is null && !HasUsableEnhancedPack(route, leg))
            {
                ThrowIfPackMissing(route.PackIds[leg]);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var added = new List<OpusMtPackModel>(route.PackIds.Count);
        try
        {
            for (int i = _loaded.Count - 1; i >= 0; i--)
            {
                if (!route.PackIds.Contains(_loaded[i].RoutePackId))
                {
                    string packId = _loaded[i].PackId;
                    _loaded[i].Dispose();
                    _loaded.RemoveAt(i);
                    EmitLog(OpusMtLogLevel.Information, "unload", $"Released pack {packId}.");
                }
            }

            var models = new OpusMtPackModel[route.PackIds.Count];
            for (int leg = 0; leg < models.Length; leg++)
            {
                OpusMtPackModel? model = FindLoaded(route.PackIds[leg]);
                if (model is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    model = LoadLeg(native, route, leg, cancellationToken);
                    _loaded.Add(model);
                    added.Add(model);
                }

                models[leg] = model;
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
            if (!string.Equals(_loaded[i].RoutePackId, route.PackIds[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // Caller holds _gate. The model serving the route leg whose light pack is routePackId.
    private OpusMtPackModel? FindLoaded(string routePackId)
    {
        foreach (OpusMtPackModel model in _loaded)
        {
            if (string.Equals(model.RoutePackId, routePackId, StringComparison.Ordinal))
            {
                return model;
            }
        }

        return null;
    }

    // Caller holds _gate (and has called GetNative, so _abiVersion is set).
    private bool IsUsableEnhancedPack(OpusMtPackSpec spec) =>
        _options.PreferEnhancedPacks
        && !_failedEnhancedPacks.Contains(spec.PackId)
        && (!spec.NeedsLanguageToken || _abiVersion >= OpusMtNative.TargetLanguageTokenAbiVersion)
        && IsInstalled(spec.PackId);

    // Caller holds _gate.
    private bool HasUsableEnhancedPack(OpusMtRoute route, int leg)
    {
        IReadOnlyList<OpusMtPackSpec> candidates = route.GetLegCandidates(leg);
        for (int i = 0; i < candidates.Count - 1; i++)
        {
            if (IsUsableEnhancedPack(candidates[i]))
            {
                return true;
            }
        }

        return false;
    }

    // Caller holds _gate. Tries the leg's enhanced packs first; any load failure falls back to the light pack.
    private OpusMtPackModel LoadLeg(IOpusMtNative native, OpusMtRoute route, int leg, CancellationToken cancellationToken)
    {
        string routePackId = route.PackIds[leg];
        IReadOnlyList<OpusMtPackSpec> candidates = route.GetLegCandidates(leg);
        for (int i = 0; i < candidates.Count - 1; i++)
        {
            OpusMtPackSpec spec = candidates[i];
            if (!IsUsableEnhancedPack(spec))
            {
                continue;
            }

            try
            {
                return LoadPack(native, spec, routePackId);
            }
            catch (OpusMtException ex)
            {
                _failedEnhancedPacks.Add(spec.PackId);
                EmitLog(
                    OpusMtLogLevel.Warning,
                    "load.fallback",
                    string.Create(CultureInfo.InvariantCulture, $"{ex.Kind}: pack {spec.PackId} did not load; using {routePackId}."));
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        ThrowIfPackMissing(routePackId);
        return LoadPack(native, candidates[^1], routePackId);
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

    private bool IsInstalled(string packId)
    {
        string directory = Path.Combine(_options.PackRootDirectory, packId);
        foreach (string file in RequiredPackFiles)
        {
            if (!File.Exists(Path.Combine(directory, file)))
            {
                return false;
            }
        }

        return true;
    }

    private void ThrowIfPackMissing(string packId)
    {
        if (!IsInstalled(packId))
        {
            EmitLog(OpusMtLogLevel.Warning, "load.failed", string.Create(CultureInfo.InvariantCulture, $"{OpusMtErrorKind.PackMissing}: pack {packId}."));
            throw new OpusMtException(OpusMtErrorKind.PackMissing, $"Translation pack '{packId}' is not installed.");
        }
    }

    private OpusMtPackModel LoadPack(IOpusMtNative native, OpusMtPackSpec spec, string routePackId)
    {
        string packId = spec.PackId;
        string directory = Path.Combine(_options.PackRootDirectory, packId);
        try
        {
            long started = Stopwatch.GetTimestamp();
            OpusMtPackModel model = OpusMtPackModel.Load(native, spec, routePackId, directory, _options.IntraThreads);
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
        if (version < OpusMtNative.MinimumAbiVersion || version > OpusMtNative.ExpectedAbiVersion)
        {
            EmitLog(OpusMtLogLevel.Warning, "native.incompatible", string.Create(CultureInfo.InvariantCulture, $"ABI {version}."));
            throw new OpusMtException(
                OpusMtErrorKind.IncompatibleNativeLibrary,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The local translation engine has ABI version {version}; versions {OpusMtNative.MinimumAbiVersion} to {OpusMtNative.ExpectedAbiVersion} are supported."));
        }

        _abiVersion = version;
        _native = native;
        return native;
    }

    // Caller holds _gate.
    private void UnloadAll()
    {
        ClearSentenceCache();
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
