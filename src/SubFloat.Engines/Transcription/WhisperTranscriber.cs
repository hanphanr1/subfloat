using System.Collections.Frozen;
using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Languages;
using SubFloat.Core.Transcription;
using SubFloat.Engines.Memory;
using Whisper.net;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// Speech-to-text adapter backed by Whisper.net (<see cref="ITranscriber"/>).
/// <para>
/// Resource and concurrency guarantees:
/// <list type="bullet">
/// <item>Lazy-loads the native ggml model on demand (or on explicit <see cref="LoadAsync(CancellationToken)"/>) and releases all native handles on <see cref="UnloadAsync(bool, CancellationToken)"/> / <see cref="DisposeAsync"/>.</item>
/// <item>Serialises every load, unload, and decode through a single <see cref="SemaphoreSlim"/> gate so concurrent calls on one instance never race on native state.</item>
/// <item>Runs with <c>WithNoContext()</c> on every decode so segments never inherit hidden cross-segment state; only an explicit <see cref="TranscriptionOptions.Prompt"/> is passed.</item>
/// <item>Passes caller <see cref="ReadOnlyMemory{T}"/> directly to Whisper.net with zero audio-buffer copy and creates no background polling timers.</item>
/// <item>UI callers must use <see cref="DisposeAsync"/> and <see cref="UnloadAsync(bool, CancellationToken)"/> rather than synchronous <see cref="Dispose"/> / <see cref="Unload"/>, which block until an active native decode returns.</item>
/// </list>
/// </para>
/// </summary>
public sealed class WhisperTranscriber : ITranscriber, IDisposable, IAsyncDisposable
{
    // Exact ISO-639 decoder language codes supported by whisper.cpp (IDs 0..99, including yue in v3).
    private static readonly FrozenSet<string> SupportedWhisperLanguages = new HashSet<string>(StringComparer.Ordinal)
    {
        "en", "zh", "de", "es", "ru", "ko", "fr", "ja", "pt", "tr",
        "pl", "ca", "nl", "ar", "sv", "it", "id", "hi", "fi", "vi",
        "he", "uk", "el", "ms", "cs", "ro", "da", "hu", "ta", "no",
        "th", "ur", "hr", "bg", "lt", "la", "mi", "ml", "cy", "sk",
        "te", "fa", "lv", "bn", "sr", "az", "sl", "kn", "et", "mk",
        "br", "eu", "is", "hy", "ne", "mn", "bs", "kk", "sq", "sw",
        "gl", "mr", "pa", "si", "km", "sn", "yo", "so", "af", "oc",
        "ka", "be", "tg", "sd", "gu", "am", "yi", "lo", "uz", "fo",
        "ht", "ps", "tk", "nn", "mt", "sa", "lb", "my", "bo", "tl",
        "mg", "as", "tt", "haw", "ln", "ha", "ba", "jw", "su", "yue",
    }.ToFrozenSet(StringComparer.Ordinal);

    // Standard BCP-47 / ISO-639 aliases mapped to whisper.cpp's canonical language codes
    // (e.g., Windows Norwegian Bokmål culture nb-NO -> no).
    private static readonly FrozenDictionary<string, string> WhisperLanguageAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["nb"] = "no",
            ["jv"] = "jw",
            ["iw"] = "he",
            ["fil"] = "tl",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly WhisperTranscriberOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _activeDecodeLock = new();
    private CancellationTokenSource? _activeDecodeCts;
    private int _pendingUnloadCancels;
    private WhisperFactory? _factory;
    private string? _loadedModelPath;
    private volatile bool _englishOnly;
    private long _warmupTicks = -1;
    private int _disposed;

    public WhisperTranscriber(WhisperTranscriberOptions? options = null)
    {
        _options = options ?? new WhisperTranscriberOptions();
        _options.Validate();
    }

    public WhisperTranscriberOptions Options => _options;

    public bool IsLoaded => Volatile.Read(ref _factory) is not null;

    public string? LoadedModelPath => Volatile.Read(ref _loadedModelPath);

    /// <summary>
    /// True when the loaded model is English-only (a <c>.en</c> model). Such a model has no language tokens, so every
    /// decode runs as English and never pays for language detection.
    /// </summary>
    public bool IsEnglishOnly => _englishOnly;

    /// <summary>What the ASR runs on (native runtime, threads, cores, SIMD), for the startup log.</summary>
    public WhisperRuntimeDiagnostics GetRuntimeDiagnostics()
    {
        long warmup = Interlocked.Read(ref _warmupTicks);
        return WhisperRuntimeDiagnostics.Capture(
            _options.ResolveEffectiveThreads(), _englishOnly, warmup >= 0 ? TimeSpan.FromTicks(warmup) : null);
    }

    /// <summary>
    /// Runs one short deterministic decode (one second of fixed low-level noise, at most four tokens) so the first real
    /// segment does not pay for first-touch weight paging and compute-buffer allocation. Loads the model first if needed.
    /// Returns the warmup decode time.
    /// </summary>
    public async Task<TimeSpan> WarmupAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        using CancellationTokenSource linkedCts = CreateLinkedCtsOrThrowDisposed(cancellationToken);
        await AcquireGateAsync(cancellationToken, linkedCts.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_factory is null)
            {
                if (string.IsNullOrWhiteSpace(_options.ModelPath))
                {
                    throw new WhisperTranscriptionException(
                        WhisperTranscriptionErrorKind.ModelNotLoaded,
                        "Whisper model is not loaded. Call LoadAsync before warming up.");
                }

                await LoadModelLockedAsync(Path.GetFullPath(_options.ModelPath.Trim()), linkedCts.Token).ConfigureAwait(false);
            }

            float[] noise = WarmupSignal();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            WhisperProcessor processor = _factory!.CreateBuilder()
                .WithThreads(_options.ResolveEffectiveThreads())
                .WithNoContext()
                .WithLanguage("en")
                .WithSingleSegment()
                .WithMaxTokensPerSegment(4)
                .WithAudioContextSize(Math.Clamp(_options.MinAudioContextSize, 1, WhisperAudioContext.MaxSteps - 1))
                .Build();
            try
            {
                await foreach (SegmentData _ in processor.ProcessAsync(noise, linkedCts.Token).ConfigureAwait(false))
                {
                    // Output is discarded.
                }
            }
            catch (WhisperProcessingException ex)
            {
                throw new WhisperTranscriptionException(
                    WhisperTranscriptionErrorKind.ProcessingFailed,
                    $"Whisper warmup decoding failed with error code {ex.ErrorCode}.",
                    _loadedModelPath,
                    ex);
            }
            finally
            {
                await processor.DisposeAsync().ConfigureAwait(false);
            }

            TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            Interlocked.Exchange(ref _warmupTicks, elapsed.Ticks);
            return elapsed;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One second of fixed pseudo-random noise at about -50 dBFS (same values every call).</summary>
    internal static float[] WarmupSignal()
    {
        var samples = new float[AudioFormat.CaptionSampleRate];
        uint state = 0x9E3779B9;
        for (int i = 0; i < samples.Length; i++)
        {
            state = (state * 1_664_525) + 1_013_904_223;
            samples[i] = ((state >> 8) / (float)(1 << 24) - 0.5f) * 0.006f;
        }

        return samples;
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Structurally validates a Whisper GGML model file (magic, bounded &amp; cross-checked hyperparameters,
    /// mel filter dimensions, vocabulary table, and every tensor header/payload through exact EOF)
    /// without invoking native <c>whisper_init</c>.
    /// </summary>
    public static void ValidateModelFile(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                "Model path must not be empty.");
        }

        WhisperGgmlValidator.ValidateFile(Path.GetFullPath(modelPath.Trim()));
    }

    /// <summary>Loads the configured <see cref="WhisperTranscriberOptions.ModelPath"/> into native memory.</summary>
    public Task LoadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (string.IsNullOrWhiteSpace(_options.ModelPath))
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                "ModelPath must be configured or supplied to LoadAsync.");
        }

        return LoadAsync(_options.ModelPath, cancellationToken);
    }

    /// <summary>Loads (or switches to) the ggml Whisper model at <paramref name="modelPath"/>.</summary>
    public async Task LoadAsync(string modelPath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                "Model path must not be empty.");
        }

        string fullPath = Path.GetFullPath(modelPath.Trim());
        using CancellationTokenSource linkedCts = CreateLinkedCtsOrThrowDisposed(cancellationToken);

        await AcquireGateAsync(cancellationToken, linkedCts.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_factory is not null && string.Equals(_loadedModelPath, fullPath, PathComparison))
            {
                return;
            }

            await LoadModelLockedAsync(fullPath, linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Releases the loaded native Whisper model handle after any active decode finishes.</summary>
    public Task UnloadAsync(CancellationToken cancellationToken = default)
        => UnloadAsync(cancelInFlight: false, cancellationToken);

    /// <summary>
    /// Releases the loaded native Whisper model handle, returning its memory to the OS.
    /// When <paramref name="cancelInFlight"/> is <see langword="true"/>, signals cancellation to any active decode
    /// before waiting to acquire the serialisation gate so switching subtitles off stops decoding as soon as native
    /// execution reaches a cancellation point.
    /// <para>
    /// Cancelling an in-flight decode raises <see cref="OperationCanceledException"/> to that decode's caller even
    /// when the caller's own <see cref="CancellationToken"/> was not cancelled. Callers should stop submitting new
    /// transcription requests before calling <see cref="UnloadAsync(bool, CancellationToken)"/>, because a subsequent
    /// decode on an instance with <see cref="WhisperTranscriberOptions.LazyLoad"/> enabled will lazily reload the model.
    /// </para>
    /// </summary>
    public async Task UnloadAsync(bool cancelInFlight, CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
        {
            return;
        }

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CreateLinkedCtsOrThrowDisposed(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (cancelInFlight)
        {
            Interlocked.Increment(ref _pendingUnloadCancels);
            TryCancelActiveDecode();
        }

        bool pendingDecremented = false;
        try
        {
            using (linkedCts)
            {
                try
                {
                    await AcquireGateAsync(cancellationToken, linkedCts.Token).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                try
                {
                    UnloadModelLocked();
                }
                finally
                {
                    if (cancelInFlight)
                    {
                        Interlocked.Decrement(ref _pendingUnloadCancels);
                        pendingDecremented = true;
                    }

                    _gate.Release();
                }
            }
        }
        finally
        {
            if (cancelInFlight && !pendingDecremented)
            {
                Interlocked.Decrement(ref _pendingUnloadCancels);
            }
        }
    }

    /// <summary>
    /// Synchronously releases the loaded native Whisper model handle.
    /// UI threads must call <see cref="UnloadAsync(bool, CancellationToken)"/> instead because this method blocks
    /// until any in-flight native decode completes.
    /// </summary>
    public void Unload()
    {
        if (IsDisposed)
        {
            return;
        }

        _gate.Wait();
        try
        {
            UnloadModelLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples,
        TranscriptionOptions options,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        ValidateFiniteSamples(samples.Span);

        string? normalizedLanguage = NormalizeLanguageCode(options.Language);
        if (samples.IsEmpty)
        {
            if (!_options.LazyLoad && !IsLoaded)
            {
                throw new WhisperTranscriptionException(
                    WhisperTranscriptionErrorKind.ModelNotLoaded,
                    "Whisper model is not loaded. Call LoadAsync before transcribing or enable LazyLoad.");
            }

            return new TranscriptionResult(string.Empty, normalizedLanguage, TimeSpan.Zero);
        }

        using CancellationTokenSource linkedCts = CreateLinkedCtsOrThrowDisposed(cancellationToken);
        await AcquireGateAsync(cancellationToken, linkedCts.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            linkedCts.Token.ThrowIfCancellationRequested();

            if (_factory is null)
            {
                if (!_options.LazyLoad)
                {
                    throw new WhisperTranscriptionException(
                        WhisperTranscriptionErrorKind.ModelNotLoaded,
                        "Whisper model is not loaded. Call LoadAsync before transcribing or enable LazyLoad.");
                }

                if (string.IsNullOrWhiteSpace(_options.ModelPath))
                {
                    throw new WhisperTranscriptionException(
                        WhisperTranscriptionErrorKind.InvalidConfiguration,
                        "ModelPath must be configured when LazyLoad is enabled.");
                }

                await LoadModelLockedAsync(Path.GetFullPath(_options.ModelPath.Trim()), linkedCts.Token).ConfigureAwait(false);
            }

            return await TranscribeLockedAsync(
                _factory!,
                samples,
                options,
                _englishOnly ? "en" : normalizedLanguage,
                cancellationToken,
                linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Synchronously cancels any active decode and disposes the loaded native Whisper handle.
    /// UI threads must call <see cref="DisposeAsync"/> instead because this method blocks the calling thread
    /// until an in-flight native decode (up to one encoder pass) returns.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TryCancelDisposeCts();

        _gate.Wait();
        try
        {
            UnloadModelLocked();
        }
        finally
        {
            _gate.Release();
        }

        _disposeCts.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TryCancelDisposeCts();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            UnloadModelLocked();
        }
        finally
        {
            _gate.Release();
        }

        _disposeCts.Dispose();
    }

    /// <summary>
    /// Normalises a caller language code to Whisper's decoder language code, or <see langword="null"/> for auto-detection.
    /// Rejects unknown language codes with <see cref="WhisperTranscriptionErrorKind.InvalidConfiguration"/>.
    /// </summary>
    public static string? NormalizeLanguageCode(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        string trimmed = language.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? normalized = TryNormalizeKnownLanguageCode(trimmed);
        if (normalized is null)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"Unsupported Whisper language code '{trimmed}'.");
        }

        return normalized;
    }

    internal static string? TryNormalizeKnownLanguageCode(string trimmed)
    {
        LanguageInfo? known = LanguageCatalog.FindByCode(trimmed);
        if (known is not null)
        {
            return known.DecoderCode;
        }

        int separator = trimmed.IndexOfAny(['-', '_']);
        string primary = separator > 0 ? trimmed[..separator] : trimmed;
        if (string.IsNullOrWhiteSpace(primary))
        {
            return null;
        }

        LanguageInfo? primaryKnown = LanguageCatalog.FindByCode(primary);
        if (primaryKnown is not null)
        {
            return primaryKnown.DecoderCode;
        }

        string lowered = primary.ToLowerInvariant();
        if (WhisperLanguageAliases.TryGetValue(lowered, out string? aliased))
        {
            return aliased;
        }

        return SupportedWhisperLanguages.Contains(lowered) ? lowered : null;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private CancellationTokenSource CreateLinkedCtsOrThrowDisposed(CancellationToken callerToken)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(callerToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(WhisperTranscriber));
        }
    }

    private static void ValidateFiniteSamples(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            if (!float.IsFinite(samples[i]))
            {
                throw new WhisperTranscriptionException(
                    WhisperTranscriptionErrorKind.UnsupportedAudio,
                    $"Audio buffer contains a non-finite sample at index {i}.");
            }
        }
    }

    private async Task AcquireGateAsync(CancellationToken callerToken, CancellationToken linkedToken)
    {
        try
        {
            await _gate.WaitAsync(linkedToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed && !callerToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(WhisperTranscriber));
        }
    }

    private async Task LoadModelLockedAsync(string fullPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_options.RuntimeLibraryOrder is not null)
        {
            WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad(_options.RuntimeLibraryOrder);
        }

        NativeHeap.ConfigureForModels();

        var factoryOptions = new WhisperFactoryOptions
        {
            UseGpu = _options.UseGpu,
            GpuDevice = _options.GpuDevice,
            DelayInitialization = false,
        };

        UnloadModelLocked();

        WhisperFactory? factory = null;
        int vocabularySize = WhisperGgmlValidator.MultilingualVocabSize;
        try
        {
            factory = await Task.Run(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    vocabularySize = WhisperGgmlValidator.ValidateFile(fullPath);

                    WhisperFactory created = WhisperFactory.FromPath(fullPath, factoryOptions);
                    try
                    {
                        // WhisperFactory.CreateBuilder() validates that the native whisper_context pointer is non-null
                        // and throws WhisperModelLoadException if whisper_init_from_file_with_params returned NULL.
                        _ = created.CreateBuilder();
                        if (cancellationToken.IsCancellationRequested)
                        {
                            created.Dispose();
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        return created;
                    }
                    catch
                    {
                        created.Dispose();
                        throw;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (WhisperTranscriptionException)
        {
            factory?.Dispose();
            throw;
        }
        catch (OperationCanceledException)
        {
            factory?.Dispose();
            throw;
        }
        catch (WhisperModelLoadException ex)
        {
            factory?.Dispose();
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Failed to load Whisper model weights; the file may be truncated or corrupt.",
                fullPath,
                ex);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            factory?.Dispose();
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.RuntimeUnavailable,
                "Whisper native runtime library could not be loaded.",
                fullPath,
                ex);
        }
        catch (FileNotFoundException ex)
        {
            factory?.Dispose();
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelNotFound,
                "Whisper model file was not found.",
                fullPath,
                ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            factory?.Dispose();
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelNotFound,
                "Whisper model directory was not found.",
                fullPath,
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            factory?.Dispose();
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file could not be read.",
                fullPath,
                ex);
        }
        catch (Exception ex)
        {
            factory?.Dispose();
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Unexpected failure while loading the Whisper model.",
                fullPath,
                ex);
        }

        _englishOnly = vocabularySize < WhisperGgmlValidator.MultilingualVocabSize;
        Interlocked.Exchange(ref _warmupTicks, -1);
        Volatile.Write(ref _factory, factory);
        Volatile.Write(ref _loadedModelPath, fullPath);
    }

    private void UnloadModelLocked()
    {
        WhisperFactory? factory = Volatile.Read(ref _factory);
        Volatile.Write(ref _factory, null);
        Volatile.Write(ref _loadedModelPath, null);
        _englishOnly = false;
        Interlocked.Exchange(ref _warmupTicks, -1);
        if (factory is not null)
        {
            factory.Dispose();
            NativeHeap.Trim();
        }
    }

    private async Task<TranscriptionResult> TranscribeLockedAsync(
        WhisperFactory factory,
        ReadOnlyMemory<float> samples,
        TranscriptionOptions options,
        string? normalizedLanguage,
        CancellationToken callerToken,
        CancellationToken linkedToken)
    {
        using var decodeCts = CancellationTokenSource.CreateLinkedTokenSource(linkedToken);
        lock (_activeDecodeLock)
        {
            _activeDecodeCts = decodeCts;
        }

        if (Volatile.Read(ref _pendingUnloadCancels) > 0)
        {
            decodeCts.Cancel();
        }

        WhisperProcessor? processor = null;
        try
        {
            decodeCts.Token.ThrowIfCancellationRequested();
            processor = BuildProcessor(factory, samples.Length, options, normalizedLanguage);

            var collector = new WhisperSegmentCollector(_options, normalizedLanguage);

            await foreach (SegmentData segment in processor.ProcessAsync(samples, decodeCts.Token).ConfigureAwait(false))
            {
                decodeCts.Token.ThrowIfCancellationRequested();
                collector.Add(segment.Text, segment.Language, segment.NoSpeechProbability);
            }

            TimeSpan duration = TimeSpan.FromTicks(samples.Length * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
            return new TranscriptionResult(collector.Text, collector.Language, duration);
        }
        catch (OperationCanceledException) when (IsDisposed && !callerToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(WhisperTranscriber));
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(callerToken);
        }
        catch (WhisperProcessingException ex)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ProcessingFailed,
                $"Whisper native decoding failed with error code {ex.ErrorCode}.",
                _loadedModelPath,
                ex);
        }
        catch (Exception ex) when (ex is not WhisperTranscriptionException and not OperationCanceledException)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ProcessingFailed,
                "Whisper decoding failed unexpectedly.",
                _loadedModelPath,
                ex);
        }
        finally
        {
            lock (_activeDecodeLock)
            {
                if (ReferenceEquals(_activeDecodeCts, decodeCts))
                {
                    _activeDecodeCts = null;
                }
            }

            if (processor is not null)
            {
                await processor.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private WhisperProcessor BuildProcessor(
        WhisperFactory factory,
        int sampleCount,
        TranscriptionOptions options,
        string? normalizedLanguage)
    {
        WhisperProcessorBuilder builder = factory.CreateBuilder()
            .WithThreads(_options.ResolveEffectiveThreads())
            .WithNoContext()
            .WithTemperature(_options.Temperature)
            .WithTemperatureInc(_options.TemperatureInc)
            .WithNoSpeechThreshold(_options.NoSpeechThreshold);

        builder.WithGreedySamplingStrategy();

        if (_options.SingleSegment)
        {
            builder.WithSingleSegment();
        }

        if (_options.MaxTokensPerSegment > 0)
        {
            builder.WithMaxTokensPerSegment(_options.MaxTokensPerSegment);
        }

        if (_options.FilterNoSpeechSegments)
        {
            builder.WithProbabilities();
        }

        if (normalizedLanguage is null)
        {
            builder.WithLanguageDetection();
        }
        else
        {
            builder.WithLanguage(normalizedLanguage);
        }

        if (!string.IsNullOrWhiteSpace(options.Prompt))
        {
            builder.WithPrompt(options.Prompt.Trim());
        }

        int? audioContextSize = ResolveAudioContextSize(sampleCount, options.AudioContextSize);
        if (audioContextSize is { } ctx)
        {
            builder.WithAudioContextSize(ctx);
        }

        if (_options.EnableTokenTimestamps)
        {
            builder.WithTokenTimestamps();
        }

        return builder.Build();
    }

    private int? ResolveAudioContextSize(int sampleCount, int? requestedOverride)
    {
        int? normalized = WhisperAudioContext.NormalizeOverride(requestedOverride, _options.MinAudioContextSize);
        if (normalized.HasValue)
        {
            return normalized;
        }

        if (!_options.AutoScaleAudioContext)
        {
            return null;
        }

        int computed = WhisperAudioContext.Compute(
            sampleCount,
            _options.MinAudioContextSize,
            _options.AudioContextPaddingSteps);
        return computed < WhisperAudioContext.MaxSteps ? computed : null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the entire trimmed segment is a single balanced non-speech
    /// SDH annotation such as <c>[BLANK_AUDIO]</c>, <c>(water running)</c>, <c>（拍手）</c>, or <c>*sighs*</c>.
    /// </summary>
    public static bool IsStandaloneNonSpeechAnnotation(ReadOnlySpan<char> text)
    {
        ReadOnlySpan<char> trimmed = text.Trim();
        if (trimmed.Length < 2)
        {
            return false;
        }

        char open = trimmed[0];
        char close = open switch
        {
            '(' => ')',
            '[' => ']',
            '（' => '）',
            '【' => '】',
            '［' => '］',
            '*' => '*',
            '♪' => '♪',
            '♫' => '♫',
            _ => '\0',
        };

        if (close == '\0' || trimmed[^1] != close)
        {
            return false;
        }

        if (open == close)
        {
            // Symmetric delimiters (*...*, ♪...♪): must not close before the final character.
            for (int i = 1; i < trimmed.Length - 1; i++)
            {
                if (trimmed[i] == close)
                {
                    return false;
                }
            }

            return true;
        }

        int depth = 0;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == open)
            {
                depth++;
            }
            else if (c == close)
            {
                depth--;
                if (depth == 0 && i < trimmed.Length - 1)
                {
                    return false;
                }

                if (depth < 0)
                {
                    return false;
                }
            }
        }

        return depth == 0;
    }

    internal static void AppendSegmentText(StringBuilder builder, string rawSegmentText)
    {
        ReadOnlySpan<char> trimmed = rawSegmentText.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return;
        }

        if (builder.Length > 0 && !char.IsWhiteSpace(builder[^1]))
        {
            builder.Append(' ');
        }

        builder.Append(trimmed);
    }

    private void TryCancelActiveDecode()
    {
        CancellationTokenSource? active;
        lock (_activeDecodeLock)
        {
            active = _activeDecodeCts;
        }

        if (active is null)
        {
            return;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void TryCancelDisposeCts()
    {
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// Joins the text of decoded segments, dropping no-speech segments and standalone annotations such as
/// <c>[Music]</c>. The reported language comes only from kept segments: Whisper still guesses a language for intro
/// music or noise, and an auto-detect run must not lock onto that guess.
/// </summary>
internal sealed class WhisperSegmentCollector(WhisperTranscriberOptions options, string? requestedLanguage)
{
    private readonly StringBuilder text = new();

    public string Text => text.ToString().Trim();

    /// <summary>The language of the last kept segment, or the requested language when nothing was kept.</summary>
    public string? Language { get; private set; } = requestedLanguage;

    /// <summary>Adds one decoded segment; returns whether it was kept as speech.</summary>
    public bool Add(string? segmentText, string? segmentLanguage, float noSpeechProbability)
    {
        if (string.IsNullOrWhiteSpace(segmentText)
            || (options.FilterNoSpeechSegments && options.NoSpeechThreshold < 1.0f && noSpeechProbability >= options.NoSpeechThreshold)
            || (options.SuppressNonSpeechAnnotations && WhisperTranscriber.IsStandaloneNonSpeechAnnotation(segmentText.AsSpan())))
        {
            return false;
        }

        WhisperTranscriber.AppendSegmentText(text, segmentText);
        if (!string.IsNullOrWhiteSpace(segmentLanguage))
        {
            Language = WhisperTranscriber.TryNormalizeKnownLanguageCode(segmentLanguage.Trim()) ?? Language;
        }

        return true;
    }
}
