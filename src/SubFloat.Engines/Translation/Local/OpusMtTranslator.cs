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
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(10);
    private static readonly string[] RequiredPackFiles = ["model.bin", "config.json", "source.spm", "target.spm"];

    private readonly OpusMtTranslatorOptions _options;
    private readonly Func<IOpusMtNative> _nativeFactory;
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
        : this(options, () => OpusMtNative.Load(options.NativeLibraryPath))
    {
    }

    internal OpusMtTranslator(OpusMtTranslatorOptions options, Func<IOpusMtNative> nativeFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(nativeFactory);
        _options = options;
        _nativeFactory = nativeFactory;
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
            string raw = await Task.Run(() => RunRoute(route, text, linked.Token), linked.Token).ConfigureAwait(false);
            return _options.OutputSanitizer
                .Sanitize(raw, request.SourceText, request.SourceLanguage, request.TargetLanguage)
                .ToTranslationResult();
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

    // Runs on a pool thread while holding _gate. Latency is measured after loading, so a cold load never counts
    // against the partial-caption budget.
    private string RunRoute(OpusMtRoute route, string text, CancellationToken cancellationToken)
    {
        IReadOnlyList<OpusMtPackModel> models = EnsureLoaded(route, cancellationToken);
        long started = Stopwatch.GetTimestamp();
        IReadOnlyList<string> segments = OpusMtText.Segment(text, OpusMtTranslatorOptions.DefaultMaxSegmentChars, OpusMtTranslatorOptions.MaxSegments);
        OpusMtNativeTranslateOptions options = CreateTranslateOptions();
        for (int i = 0; i < models.Count; i++)
        {
            segments = TranslateInBatches(models[i], segments, options, cancellationToken);
        }

        string joined = OpusMtText.Join(segments, route.TargetLanguage);
        RecordLatency(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return joined;
    }

    private static string[] TranslateInBatches(
        OpusMtPackModel model,
        IReadOnlyList<string> segments,
        OpusMtNativeTranslateOptions options,
        CancellationToken cancellationToken)
    {
        var translated = new string[segments.Count];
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

            string[] output = model.Translate(batch, options, cancellationToken);
            Array.Copy(output, 0, translated, offset, count);
        }

        return translated;
    }

    private OpusMtNativeTranslateOptions CreateTranslateOptions() => new()
    {
        StructSize = Marshal.SizeOf<OpusMtNativeTranslateOptions>(),
        BeamSize = _options.BeamSize,
        NoRepeatNgramSize = _options.NoRepeatNgramSize,
        RepetitionPenalty = _options.RepetitionPenalty,
        MaxInputTokens = OpusMtTranslatorOptions.MaxInputTokens,
        MaxDecodingLength = OpusMtTranslatorOptions.MaxDecodingLength,
    };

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
