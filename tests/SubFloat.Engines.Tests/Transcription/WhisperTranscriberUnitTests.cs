using SubFloat.Core.Audio;
using SubFloat.Core.Transcription;
using SubFloat.Engines.Transcription;
using Whisper.net.LibraryLoader;
using Xunit;

namespace SubFloat.Engines.Tests.Transcription;

public sealed class WhisperTranscriberUnitTests
{
    [Fact]
    public void Options_defaults_are_cpu_first_lazy_and_deterministic()
    {
        var options = new WhisperTranscriberOptions();

        Assert.False(options.UseGpu);
        Assert.True(options.LazyLoad);
        Assert.False(options.AutoScaleAudioContext);
        Assert.Equal(0.0f, options.Temperature);
        Assert.Equal(0.0f, options.TemperatureInc);
        Assert.Equal(192, options.MaxTokensPerSegment);
        Assert.Equal(0.6f, options.NoSpeechThreshold);
        Assert.True(options.FilterNoSpeechSegments);
        Assert.True(options.SuppressNonSpeechAnnotations);
        Assert.Equal(
            [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx],
            WhisperRuntimeConfigurator.GetEffectiveOrder(options.RuntimeLibraryOrder));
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
    [InlineData(16_000 * 5, 64, 64, 314)]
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
    public void NormalizeLanguage_maps_auto_to_null_and_normalizes_codes(string? input, string? expected)
    {
        Assert.Equal(expected, WhisperTranscriber.NormalizeLanguageCode(input));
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
