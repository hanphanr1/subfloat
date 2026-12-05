using System.Buffers.Binary;
using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Languages;
using SubFloat.Core.Transcription;
using Whisper.net;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// Speech-to-text adapter backed by Whisper.net (<see cref="ITranscriber"/>).
/// <para>
/// Resource and concurrency guarantees:
/// <list type="bullet">
/// <item>Lazy-loads the native ggml model on demand (or on explicit <see cref="LoadAsync(CancellationToken)"/>) and releases all native handles on <see cref="UnloadAsync"/> / <see cref="DisposeAsync"/>.</item>
/// <item>Serialises every load, unload, and decode through a single <see cref="SemaphoreSlim"/> gate so concurrent calls on one instance never race on native state.</item>
/// <item>Runs with <c>WithNoContext()</c> on every decode so segments never inherit hidden cross-segment state; only an explicit <see cref="TranscriptionOptions.Prompt"/> is passed.</item>
/// <item>Passes caller <see cref="ReadOnlyMemory{T}"/> directly to Whisper.net with zero audio-buffer copy and creates no background polling timers.</item>
/// </list>
/// </para>
/// </summary>
public sealed class WhisperTranscriber : ITranscriber, IDisposable, IAsyncDisposable
{
    // Standard ggml Whisper file magic: "lmgg" (0x67676d6c little-endian) + 11 int32 hparams = 48 bytes minimum.
    private const uint GgmlMagicLittleEndian = 0x67676d6c;
    private const int MinimumModelHeaderBytes = 48;
    private const int MaxReasonableMelDimension = 4_096;
    private const int MaxReasonableVocabCount = 200_000;
    private const int MaxReasonableTokenBytes = 4_096;

    private readonly WhisperTranscriberOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private WhisperFactory? _factory;
    private string? _loadedModelPath;
    private int _disposed;

    public WhisperTranscriber(WhisperTranscriberOptions? options = null)
    {
        _options = options ?? new WhisperTranscriberOptions();
        _options.Validate();
    }

    public WhisperTranscriberOptions Options => _options;

    public bool IsLoaded => Volatile.Read(ref _factory) is not null;

    public string? LoadedModelPath => Volatile.Read(ref _loadedModelPath);

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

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

    /// <summary>Releases the loaded native Whisper model handle, returning its memory to the OS.</summary>
    public async Task UnloadAsync(CancellationToken cancellationToken = default)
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
                _gate.Release();
            }
        }
    }

    /// <summary>Synchronously releases the loaded native Whisper model handle.</summary>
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
                normalizedLanguage,
                cancellationToken,
                linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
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
    /// Normalises a caller language code to Whisper's two-letter decoder code, or <see langword="null"/> for auto-detection.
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

        LanguageInfo? known = LanguageCatalog.FindByCode(trimmed);
        if (known is not null)
        {
            return known.DecoderCode;
        }

        int separator = trimmed.IndexOfAny(['-', '_']);
        string primary = separator > 0 ? trimmed[..separator] : trimmed;
        if (string.IsNullOrWhiteSpace(primary) || string.Equals(primary, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        LanguageInfo? primaryKnown = LanguageCatalog.FindByCode(primary);
        return primaryKnown is not null ? primaryKnown.DecoderCode : primary.ToLowerInvariant();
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

        WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad(_options.RuntimeLibraryOrder);

        var factoryOptions = new WhisperFactoryOptions
        {
            UseGpu = _options.UseGpu,
            GpuDevice = _options.GpuDevice,
            DelayInitialization = false,
        };

        UnloadModelLocked();

        WhisperFactory? factory = null;
        try
        {
            factory = await Task.Run(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateModelFileHeader(fullPath);

                    WhisperFactory created = WhisperFactory.FromPath(fullPath, factoryOptions);
                    try
                    {
                        // Whisper.net initializes and validates the native context/state when building a processor,
                        // throwing WhisperModelLoadException if whisper_init_from_file_with_params returned NULL.
                        using WhisperProcessor probe = created.CreateBuilder().WithThreads(1).Build();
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

        _factory = factory;
        _loadedModelPath = fullPath;
    }

    private static void ValidateModelFileHeader(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelNotFound,
                "Whisper model file was not found.",
                fullPath);
        }

        try
        {
            using var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 8192);
            ValidateGgmlStreamStructure(fileStream, fullPath);
        }
        catch (WhisperTranscriptionException)
        {
            throw;
        }
        catch (FileNotFoundException ex)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelNotFound,
                "Whisper model file was not found.",
                fullPath,
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file could not be read or is truncated.",
                fullPath,
                ex);
        }
    }

    private static void ValidateGgmlStreamStructure(FileStream stream, string fullPath)
    {
        long fileLength = stream.Length;
        if (fileLength < MinimumModelHeaderBytes)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                $"Whisper model file is truncated ({fileLength} bytes; expected at least {MinimumModelHeaderBytes} bytes).",
                fullPath);
        }

        Span<byte> header = stackalloc byte[MinimumModelHeaderBytes];
        stream.ReadExactly(header);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        if (magic != GgmlMagicLittleEndian)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file does not have a valid GGML header.",
                fullPath);
        }

        // Whisper GGML header: 10 positive int32 model dimensions (n_vocab..n_mels) followed by non-negative ftype.
        for (int i = 0; i < 10; i++)
        {
            int dim = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4 + (i * 4), 4));
            if (dim <= 0)
            {
                throw new WhisperTranscriptionException(
                    WhisperTranscriptionErrorKind.ModelLoadFailed,
                    "Whisper model file header contains invalid model dimensions.",
                    fullPath);
            }
        }

        int ftype = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(44, 4));
        if (ftype < 0)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file header contains an invalid tensor type.",
                fullPath);
        }

        // Mel filter bank: int32 n_mel, int32 n_fft, followed by n_mel * n_fft float32 weights.
        Span<byte> pair = stackalloc byte[8];
        if (!TryReadExactly(stream, pair))
        {
            throw TruncatedModelException(fullPath, "file ended inside mel filter header");
        }

        int nMel = BinaryPrimitives.ReadInt32LittleEndian(pair[..4]);
        int nFft = BinaryPrimitives.ReadInt32LittleEndian(pair[4..8]);
        if (nMel <= 0 || nMel > MaxReasonableMelDimension || nFft <= 0 || nFft > MaxReasonableMelDimension)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file contains invalid mel filter dimensions.",
                fullPath);
        }

        long melFilterBytes = (long)nMel * nFft * sizeof(float);
        if (stream.Position + melFilterBytes > fileLength)
        {
            throw TruncatedModelException(fullPath, "file ended inside mel filter table");
        }

        stream.Seek(melFilterBytes, SeekOrigin.Current);

        // Vocabulary table: int32 n_vocab followed by n_vocab length-prefixed UTF-8 entries.
        // Note: whisper.cpp allows 0-tensor files as "empty model for testing"; validating that
        // the vocab completes and at least one tensor header follows prevents silent acceptance of
        // files truncated before tensor weights begin.
        Span<byte> intBuf = stackalloc byte[4];
        if (!TryReadExactly(stream, intBuf))
        {
            throw TruncatedModelException(fullPath, "file ended before vocabulary table");
        }

        int vocabCount = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
        if (vocabCount <= 0 || vocabCount > MaxReasonableVocabCount)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file contains an invalid vocabulary size.",
                fullPath);
        }

        for (int i = 0; i < vocabCount; i++)
        {
            if (!TryReadExactly(stream, intBuf))
            {
                throw TruncatedModelException(fullPath, "file ended inside vocabulary table");
            }

            int tokenLen = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
            if (tokenLen < 0 || tokenLen > MaxReasonableTokenBytes || stream.Position + tokenLen > fileLength)
            {
                throw TruncatedModelException(fullPath, "file ended inside vocabulary entry");
            }

            if (tokenLen > 0)
            {
                stream.Seek(tokenLen, SeekOrigin.Current);
            }
        }

        // First tensor header: int32 n_dims (1..4), int32 name_len (1..256), int32 tensor_ftype (>= 0), plus dims + name + data.
        Span<byte> tensorHeader = stackalloc byte[12];
        if (!TryReadExactly(stream, tensorHeader))
        {
            throw TruncatedModelException(fullPath, "file contains no tensor weights");
        }

        int nDims = BinaryPrimitives.ReadInt32LittleEndian(tensorHeader[..4]);
        int nameLen = BinaryPrimitives.ReadInt32LittleEndian(tensorHeader[4..8]);
        int tensorType = BinaryPrimitives.ReadInt32LittleEndian(tensorHeader[8..12]);
        if (nDims < 1 || nDims > 4 || nameLen <= 0 || nameLen > 256 || tensorType < 0)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file contains a malformed tensor header.",
                fullPath);
        }

        long minFirstTensorMetaBytes = ((long)nDims * sizeof(int)) + nameLen + 1;
        if (stream.Position + minFirstTensorMetaBytes > fileLength)
        {
            throw TruncatedModelException(fullPath, "file ended inside first tensor");
        }
    }

    private static bool TryReadExactly(Stream stream, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = stream.Read(destination[totalRead..]);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    private static WhisperTranscriptionException TruncatedModelException(string fullPath, string detail)
        => new(
            WhisperTranscriptionErrorKind.ModelLoadFailed,
            $"Whisper model file is truncated ({detail}).",
            fullPath);

    private void UnloadModelLocked()
    {
        WhisperFactory? factory = _factory;
        _factory = null;
        _loadedModelPath = null;
        factory?.Dispose();
    }

    private async Task<TranscriptionResult> TranscribeLockedAsync(
        WhisperFactory factory,
        ReadOnlyMemory<float> samples,
        TranscriptionOptions options,
        string? normalizedLanguage,
        CancellationToken callerToken,
        CancellationToken linkedToken)
    {
        WhisperProcessor processor = BuildProcessor(factory, samples.Length, options, normalizedLanguage);
        try
        {
            var textBuilder = new StringBuilder();
            string? detectedLanguage = normalizedLanguage;

            await foreach (SegmentData segment in processor.ProcessAsync(samples, linkedToken).ConfigureAwait(false))
            {
                linkedToken.ThrowIfCancellationRequested();

                if (!string.IsNullOrWhiteSpace(segment.Language))
                {
                    detectedLanguage = NormalizeLanguageCode(segment.Language) ?? detectedLanguage;
                }

                if (_options.FilterNoSpeechSegments
                    && _options.NoSpeechThreshold < 1.0f
                    && segment.NoSpeechProbability >= _options.NoSpeechThreshold)
                {
                    continue;
                }

                if (_options.SuppressNonSpeechAnnotations
                    && IsStandaloneNonSpeechAnnotation(segment.Text.AsSpan()))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(segment.Text))
                {
                    AppendSegmentText(textBuilder, segment.Text);
                }
            }

            TimeSpan duration = TimeSpan.FromTicks(samples.Length * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
            return new TranscriptionResult(textBuilder.ToString().Trim(), detectedLanguage, duration);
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
            await processor.DisposeAsync().ConfigureAwait(false);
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

    private static void AppendSegmentText(StringBuilder builder, string rawSegmentText)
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
