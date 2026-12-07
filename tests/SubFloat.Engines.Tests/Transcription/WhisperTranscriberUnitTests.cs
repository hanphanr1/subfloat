using SubFloat.Core.Audio;
using SubFloat.Core.Transcription;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Transcription;
using Whisper.net.LibraryLoader;
using Xunit;

namespace SubFloat.Engines.Tests.Transcription;

[Collection(WhisperModelCollection.Name)]
public sealed class WhisperTranscriberUnitTests
{
    [Fact]
    public void Options_defaults_are_cpu_first_lazy_and_deterministic()
    {
        var options = new WhisperTranscriberOptions();

        Assert.False(options.UseGpu);
        Assert.True(options.LazyLoad);
        Assert.True(options.AutoScaleAudioContext);
        Assert.Equal(256, options.MinAudioContextSize);
        Assert.Equal(WhisperAudioContext.DefaultPaddingSteps, options.AudioContextPaddingSteps);
        Assert.Equal(0.0f, options.Temperature);
        Assert.Equal(0.0f, options.TemperatureInc);
        Assert.Equal(192, options.MaxTokensPerSegment);
        Assert.Equal(0.6f, options.NoSpeechThreshold);
        Assert.True(options.FilterNoSpeechSegments);
        Assert.True(options.SuppressNonSpeechAnnotations);
        Assert.Equal(
            Math.Clamp(SubFloat.Engines.Compute.CpuTopology.PhysicalCoreCount, 1, 4),
            options.ResolveEffectiveThreads());
        Assert.Equal(
            [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx],
            WhisperRuntimeConfigurator.GetEffectiveOrder(options.RuntimeLibraryOrder));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    public void Options_explicit_threads_overrides_cpu_light_default(int threads)
    {
        var options = new WhisperTranscriberOptions { Threads = threads };
        Assert.Equal(threads, options.ResolveEffectiveThreads());
    }

    [Theory]
    [InlineData(false, 64)]
    [InlineData(false, 256)]
    [InlineData(true, 64)]
    [InlineData(true, 128)]
    [InlineData(true, 512)]
    public void Options_can_override_audio_context_scaling_and_min_size(bool autoScale, int minSize)
    {
        var options = new WhisperTranscriberOptions
        {
            AutoScaleAudioContext = autoScale,
            MinAudioContextSize = minSize,
        };

        options.Validate();

        using var transcriber = new WhisperTranscriber(options);
        Assert.Equal(autoScale, transcriber.Options.AutoScaleAudioContext);
        Assert.Equal(minSize, transcriber.Options.MinAudioContextSize);
    }

    [Fact]
    public void RuntimeConfigurator_applies_cpu_first_order_before_native_load_and_reports_status()
    {
        if (WhisperRuntimeConfigurator.LoadedLibrary is null)
        {
            Assert.Equal(
                [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx],
                RuntimeOptions.RuntimeLibraryOrder);
            Assert.True(WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad());
        }
        else
        {
            Assert.False(WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad());
        }
    }

    [Fact]
    public async Task LoadAsync_with_null_runtime_order_preserves_preconfigured_order()
    {
        if (WhisperRuntimeConfigurator.LoadedLibrary is not null)
        {
            // Native runtime was already loaded by an earlier integration test in this process;
            // ConfigureBeforeFirstLoad correctly refuses further changes.
            Assert.False(WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad([RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu]));
            return;
        }

        RuntimeLibrary[] preconfigured = [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu];
        Assert.True(WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad(preconfigured));
        try
        {
            Assert.Equal(preconfigured, RuntimeOptions.RuntimeLibraryOrder);

            string missingPath = Path.Combine(Path.GetTempPath(), $"subfloat-missing-{Guid.NewGuid():N}.bin");
            await using var defaultOrderTranscriber = new WhisperTranscriber(new WhisperTranscriberOptions
            {
                RuntimeLibraryOrder = null,
            });

            WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
                () => defaultOrderTranscriber.LoadAsync(missingPath, TestContext.Current.CancellationToken));

            Assert.Equal(WhisperTranscriptionErrorKind.ModelNotFound, ex.ErrorKind);
            Assert.Equal(preconfigured, RuntimeOptions.RuntimeLibraryOrder);

            RuntimeLibrary[] explicitOrder = [RuntimeLibrary.CpuNoAvx, RuntimeLibrary.Cpu];
            await using var explicitOrderTranscriber = new WhisperTranscriber(new WhisperTranscriberOptions
            {
                RuntimeLibraryOrder = explicitOrder,
            });

            WhisperTranscriptionException explicitEx = await Assert.ThrowsAsync<WhisperTranscriptionException>(
                () => explicitOrderTranscriber.LoadAsync(missingPath, TestContext.Current.CancellationToken));

            Assert.Equal(WhisperTranscriptionErrorKind.ModelNotFound, explicitEx.ErrorKind);
            Assert.Equal(explicitOrder, RuntimeOptions.RuntimeLibraryOrder);
        }
        finally
        {
            WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Options_validate_rejects_non_positive_threads(int threads)
    {
        var options = new WhisperTranscriberOptions { Threads = threads };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Fact]
    public void Options_validate_rejects_negative_gpu_device()
    {
        var options = new WhisperTranscriberOptions { GpuDevice = -1 };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(1501)]
    public void Options_validate_rejects_out_of_range_min_audio_context_size(int minSize)
    {
        var options = new WhisperTranscriberOptions { MinAudioContextSize = minSize };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1501)]
    public void Options_validate_rejects_out_of_range_audio_context_padding(int padding)
    {
        var options = new WhisperTranscriberOptions { AudioContextPaddingSteps = padding };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Options_validate_rejects_invalid_temperature(float temperature)
    {
        var options = new WhisperTranscriberOptions { Temperature = temperature };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(1.1f)]
    [InlineData(float.NaN)]
    public void Options_validate_rejects_invalid_no_speech_threshold(float threshold)
    {
        var options = new WhisperTranscriberOptions { NoSpeechThreshold = threshold };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Theory]
    [InlineData(0, 64, 64, 64)]
    [InlineData(16_000, 64, 0, 64)]
    [InlineData(16_000, 64, 64, 114)]
    [InlineData(16_000, 256, 64, 256)]
    [InlineData(16_000 * 5, 64, 64, 314)]
    [InlineData(16_000 * 5, 256, 64, 314)]
    [InlineData(16_000 * 30, 64, 64, WhisperAudioContext.MaxSteps)]
    [InlineData(16_000 * 45, 64, 64, WhisperAudioContext.MaxSteps)]
    public void AudioContext_compute_scales_window_and_clamps_to_valid_range(
        int sampleCount,
        int minSteps,
        int paddingSteps,
        int expected)
    {
        int actual = WhisperAudioContext.Compute(sampleCount, minSteps, paddingSteps);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null, 64, null)]
    [InlineData(0, 64, null)]
    [InlineData(-5, 64, null)]
    [InlineData(20, 64, 64)]
    [InlineData(128, 64, 128)]
    [InlineData(128, 256, 256)]
    [InlineData(512, 256, 512)]
    [InlineData(1500, 64, null)]
    [InlineData(2000, 64, null)]
    public void AudioContext_normalize_override_clamps_and_omits_full_context(
        int? requested,
        int minSteps,
        int? expected)
    {
        int? actual = WhisperAudioContext.NormalizeOverride(requested, minSteps);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("auto", null)]
    [InlineData("AUTO", null)]
    [InlineData("en", "en")]
    [InlineData("EN", "en")]
    [InlineData("en-US", "en")]
    [InlineData("vi", "vi")]
    [InlineData("vi_VN", "vi")]
    [InlineData("ja", "ja")]
    [InlineData("ko", "ko")]
    [InlineData("zh", "zh")]
    [InlineData("nb", "no")]
    [InlineData("nb-NO", "no")]
    [InlineData("jv", "jw")]
    [InlineData("jv-ID", "jw")]
    [InlineData("iw", "he")]
    [InlineData("iw-IL", "he")]
    [InlineData("fil", "tl")]
    [InlineData("fil-PH", "tl")]
    public void NormalizeLanguage_maps_auto_to_null_and_normalizes_codes(string? input, string? expected)
    {
        Assert.Equal(expected, WhisperTranscriber.NormalizeLanguageCode(input));
    }

    [Theory]
    [InlineData("xx")]
    [InlineData("zz-ZZ")]
    [InlineData("klingon")]
    [InlineData("123")]
    public void NormalizeLanguage_rejects_unknown_language_codes_with_typed_error(string invalidLanguage)
    {
        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(
            () => WhisperTranscriber.NormalizeLanguageCode(invalidLanguage));

        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Fact]
    public async Task TranscribeAsync_rejects_unknown_language_before_loading_model()
    {
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            LazyLoad = true,
        });

        WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
            () => transcriber.TranscribeAsync(
                new float[320],
                new TranscriptionOptions(Language: "klingon"),
                TestContext.Current.CancellationToken));

        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
        Assert.False(transcriber.IsLoaded);
    }

    [Fact]
    public async Task UnloadAsync_with_cancel_in_flight_is_safe_when_unloaded()
    {
        await using var transcriber = new WhisperTranscriber();
        await transcriber.UnloadAsync(cancelInFlight: true, TestContext.Current.CancellationToken);
        Assert.False(transcriber.IsLoaded);
    }

    [Fact]
    public void ValidateModelFile_accepts_synthetic_tiny_small_q5_1_and_large_v3_turbo_q5_0_headers()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-ggml-valid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string tinyPath = Path.Combine(tempDir, "tiny.bin");
            SyntheticGgmlBuilder.WriteModel(tinyPath, SyntheticGgmlBuilder.TinyHeader, tensors: SyntheticGgmlBuilder.DefaultTwoTensors);

            string tinyEnPath = Path.Combine(tempDir, "tiny.en.bin");
            SyntheticGgmlBuilder.WriteModel(
                tinyEnPath,
                SyntheticGgmlBuilder.TinyHeader with { NVocab = 51_864 },
                tensors: SyntheticGgmlBuilder.DefaultTwoTensors);

            string smallQ5Path = Path.Combine(tempDir, "small-q5_1.bin");
            SyntheticGgmlBuilder.WriteModel(smallQ5Path, SyntheticGgmlBuilder.SmallQ5_1Header, tensors: SyntheticGgmlBuilder.SmallQ5_1Tensors);

            string turboQ5Path = Path.Combine(tempDir, "large-v3-turbo-q5_0.bin");
            SyntheticGgmlBuilder.WriteModel(turboQ5Path, SyntheticGgmlBuilder.LargeV3TurboQ5_0Header, tensors: SyntheticGgmlBuilder.LargeV3TurboQ5_0Tensors);

            WhisperTranscriber.ValidateModelFile(tinyPath);
            WhisperTranscriber.ValidateModelFile(tinyEnPath);
            WhisperTranscriber.ValidateModelFile(smallQ5Path);
            WhisperTranscriber.ValidateModelFile(turboQ5Path);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("audio-state-intmax")]
    [InlineData("ftype-9999")]
    [InlineData("ftype-4")]
    [InlineData("ftype-1004")]
    [InlineData("ftype-2004")]
    [InlineData("ftype-unknown-raw-5")]
    [InlineData("ftype-bad-qnt-version")]
    [InlineData("vocab-intmax")]
    [InlineData("vocab-50300")]
    [InlineData("vocab-51863")]
    [InlineData("vocab-51867")]
    [InlineData("audio-layer-100000")]
    [InlineData("text-layer-100000")]
    [InlineData("audio-ctx-overflow")]
    [InlineData("audio-ctx-too-small")]
    [InlineData("text-ctx-overflow")]
    [InlineData("text-ctx-too-small")]
    [InlineData("mels-invalid")]
    [InlineData("mels-mismatch")]
    [InlineData("mel-fft-invalid")]
    [InlineData("audio-state-not-divisible-by-head")]
    [InlineData("text-state-not-divisible-by-head")]
    [InlineData("second-tensor-ndims-intmax")]
    [InlineData("second-tensor-namelen-intmax")]
    [InlineData("second-tensor-unknown-ttype")]
    [InlineData("second-tensor-unaligned-quant")]
    [InlineData("second-tensor-truncated-payload")]
    [InlineData("trailing-garbage")]
    public void ValidateModelFile_rejects_corrupted_and_crafted_ggml_files_with_model_load_failed(string scenario)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-ggml-bad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = Path.Combine(tempDir, $"{scenario}.bin");
            WriteCraftedInvalidModel(path, scenario);

            WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(
                () => WhisperTranscriber.ValidateModelFile(path));

            Assert.Equal(WhisperTranscriptionErrorKind.ModelLoadFailed, ex.ErrorKind);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void WriteCraftedInvalidModel(string path, string scenario)
    {
        switch (scenario)
        {
            case "audio-state-intmax":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NAudioState = int.MaxValue });
                break;
            case "ftype-9999":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { FType = 9_999 });
                break;
            case "ftype-4":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { FType = 4 });
                break;
            case "ftype-1004":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { FType = 1_004 });
                break;
            case "ftype-2004":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { FType = 2_004 });
                break;
            case "ftype-unknown-raw-5":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { FType = 5 });
                break;
            case "ftype-bad-qnt-version":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { FType = 3_001 });
                break;
            case "vocab-intmax":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NVocab = int.MaxValue });
                break;
            case "vocab-50300":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NVocab = 50_300 });
                break;
            case "vocab-51863":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NVocab = 51_863 });
                break;
            case "vocab-51867":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NVocab = 51_867 });
                break;
            case "audio-layer-100000":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NAudioLayer = 100_000 });
                break;
            case "text-layer-100000":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NTextLayer = 100_000 });
                break;
            case "audio-ctx-overflow":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NAudioCtx = 2_000 });
                break;
            case "audio-ctx-too-small":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NAudioCtx = 100 });
                break;
            case "text-ctx-overflow":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NTextCtx = 1_000 });
                break;
            case "text-ctx-too-small":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NTextCtx = 16 });
                break;
            case "mels-invalid":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NMels = 96 });
                break;
            case "mels-mismatch":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader, melRowsOverride: 128);
                break;
            case "mel-fft-invalid":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader, melFft: 128);
                break;
            case "audio-state-not-divisible-by-head":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NAudioHead = 7 });
                break;
            case "text-state-not-divisible-by-head":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.TinyHeader with { NTextHead = 7 });
                break;
            case "second-tensor-ndims-intmax":
                SyntheticGgmlBuilder.WriteModel(path, tensors:
                [
                    SyntheticGgmlBuilder.DefaultTwoTensors[0],
                    new("encoder.conv1.weight", TensorType: 1, Dimensions: [4, 2], OverrideNDims: int.MaxValue),
                ]);
                break;
            case "second-tensor-namelen-intmax":
                SyntheticGgmlBuilder.WriteModel(path, tensors:
                [
                    SyntheticGgmlBuilder.DefaultTwoTensors[0],
                    new("encoder.conv1.weight", TensorType: 1, Dimensions: [4, 2], OverrideNameLen: int.MaxValue),
                ]);
                break;
            case "second-tensor-unknown-ttype":
                SyntheticGgmlBuilder.WriteModel(path, tensors:
                [
                    SyntheticGgmlBuilder.DefaultTwoTensors[0],
                    new("encoder.conv1.weight", TensorType: 99, Dimensions: [4, 2]),
                ]);
                break;
            case "second-tensor-unaligned-quant":
                SyntheticGgmlBuilder.WriteModel(path, SyntheticGgmlBuilder.SmallQ5_1Header, tensors:
                [
                    SyntheticGgmlBuilder.SmallQ5_1Tensors[0],
                    new("encoder.blocks.0.attn.query.weight", TensorType: 7 /* Q5_1 */, Dimensions: [30, 2], OverridePayloadBytes: 24),
                ]);
                break;
            case "second-tensor-truncated-payload":
                SyntheticGgmlBuilder.WriteModel(path, tensors:
                [
                    SyntheticGgmlBuilder.DefaultTwoTensors[0],
                    new("encoder.conv1.weight", TensorType: 1, Dimensions: [16, 4], OverridePayloadBytes: 16),
                ]);
                break;
            case "trailing-garbage":
                SyntheticGgmlBuilder.WriteModel(path, trailingGarbageBytes: 16);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    [Fact]
    public void Constructor_is_lazy_and_does_not_load_model()
    {
        string nonExistentPath = Path.Combine(Path.GetTempPath(), $"subfloat-missing-{Guid.NewGuid():N}.bin");
        using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = nonExistentPath,
            LazyLoad = true,
        });

        Assert.False(transcriber.IsLoaded);
        Assert.Null(transcriber.LoadedModelPath);
    }

    [Fact]
    public async Task TranscribeAsync_with_lazy_load_disabled_and_unloaded_model_throws_typed_error()
    {
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            LazyLoad = false,
        });

        float[] samples = new float[AudioFormat.CaptionSampleRate / 2];
        WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
            () => transcriber.TranscribeAsync(samples, new TranscriptionOptions(), TestContext.Current.CancellationToken));

        Assert.Equal(WhisperTranscriptionErrorKind.ModelNotLoaded, ex.ErrorKind);
    }

    [Fact]
    public async Task LoadAsync_with_missing_model_file_throws_model_not_found()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), $"subfloat-missing-{Guid.NewGuid():N}.bin");
        await using var transcriber = new WhisperTranscriber();

        WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
            () => transcriber.LoadAsync(missingPath, TestContext.Current.CancellationToken));

        Assert.Equal(WhisperTranscriptionErrorKind.ModelNotFound, ex.ErrorKind);
        Assert.False(transcriber.IsLoaded);
    }

    [Fact]
    public async Task LoadAsync_with_empty_or_invalid_magic_or_short_truncated_file_throws_model_load_failed()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-whisper-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string emptyPath = Path.Combine(tempDir, "empty.bin");
            await File.WriteAllBytesAsync(emptyPath, Array.Empty<byte>(), TestContext.Current.CancellationToken);

            string badMagicPath = Path.Combine(tempDir, "bad-magic.bin");
            await File.WriteAllBytesAsync(badMagicPath, new byte[256], TestContext.Current.CancellationToken);

            string tinyTruncatedPath = Path.Combine(tempDir, "truncated-header.bin");
            byte[] headerOnly = new byte[64];
            headerOnly[0] = (byte)'l';
            headerOnly[1] = (byte)'m';
            headerOnly[2] = (byte)'g';
            headerOnly[3] = (byte)'g';
            await File.WriteAllBytesAsync(tinyTruncatedPath, headerOnly, TestContext.Current.CancellationToken);

            await using var transcriber = new WhisperTranscriber();

            foreach (string path in new[] { emptyPath, badMagicPath, tinyTruncatedPath })
            {
                WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
                    () => transcriber.LoadAsync(path, TestContext.Current.CancellationToken));
                Assert.Equal(WhisperTranscriptionErrorKind.ModelLoadFailed, ex.ErrorKind);
                Assert.False(transcriber.IsLoaded);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Dispose_is_idempotent_and_subsequent_operations_throw_object_disposed()
    {
        var transcriber = new WhisperTranscriber();
        await transcriber.DisposeAsync();
        await transcriber.DisposeAsync();
        transcriber.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => transcriber.LoadAsync("model.bin", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => transcriber.TranscribeAsync(new float[320], new TranscriptionOptions(), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Options_validate_rejects_invalid_temperature_inc(float temperatureInc)
    {
        var options = new WhisperTranscriberOptions { TemperatureInc = temperatureInc };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Fact]
    public void Options_validate_rejects_negative_max_tokens_per_segment()
    {
        var options = new WhisperTranscriberOptions { MaxTokensPerSegment = -1 };

        WhisperTranscriptionException ex = Assert.Throws<WhisperTranscriptionException>(() => options.Validate());
        Assert.Equal(WhisperTranscriptionErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Theory]
    [InlineData("[BLANK_AUDIO]", true)]
    [InlineData(" [Bell] ", true)]
    [InlineData("(water running)", true)]
    [InlineData("（拍手）", true)]
    [InlineData("【音楽】", true)]
    [InlineData("*sighs*", true)]
    [InlineData("♪ music ♪", true)]
    [InlineData("(hello) world (bye)", false)]
    [InlineData("Hello (world)", false)]
    [InlineData("Good evening everyone.", false)]
    [InlineData("*first* and *second*", false)]
    [InlineData("", false)]
    [InlineData("(", false)]
    public void IsStandaloneNonSpeechAnnotation_detects_only_whole_segment_annotations(string input, bool expected)
    {
        Assert.Equal(expected, WhisperTranscriber.IsStandaloneNonSpeechAnnotation(input.AsSpan()));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public async Task TranscribeAsync_rejects_non_finite_samples_with_typed_error(float badSample)
    {
        await using var transcriber = new WhisperTranscriber();
        float[] samples = [0.0f, badSample, 0.0f];

        WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
            () => transcriber.TranscribeAsync(samples, new TranscriptionOptions(), TestContext.Current.CancellationToken));

        Assert.Equal(WhisperTranscriptionErrorKind.UnsupportedAudio, ex.ErrorKind);
    }

    [Fact]
    public async Task TranscribeAsync_with_empty_samples_returns_empty_without_loading_model()
    {
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions { LazyLoad = true });

        TranscriptionResult result = await transcriber.TranscribeAsync(
            ReadOnlyMemory<float>.Empty,
            new TranscriptionOptions(Language: "en"),
            TestContext.Current.CancellationToken);

        Assert.Equal(string.Empty, result.Text);
        Assert.Equal("en", result.Language);
        Assert.Equal(TimeSpan.Zero, result.Duration);
        Assert.False(transcriber.IsLoaded);
    }

    [Fact]
    public void Exception_ToString_includes_error_kind_and_message()
    {
        var ex = new WhisperTranscriptionException(
            WhisperTranscriptionErrorKind.ModelLoadFailed,
            "Model file is corrupt.");

        string formatted = ex.ToString();
        Assert.Contains("ModelLoadFailed", formatted, StringComparison.Ordinal);
        Assert.Contains("Model file is corrupt.", formatted, StringComparison.Ordinal);
    }
}
