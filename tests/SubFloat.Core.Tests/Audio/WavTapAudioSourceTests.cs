using System.Runtime.CompilerServices;
using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.Core.Tests.Audio;

public sealed class WavTapAudioSourceTests : IDisposable
{
    private readonly string tempDir;

    public WavTapAudioSourceTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-wavtap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task Writes_canonical_16khz_mono_pcm16_wav_with_exact_sample_equality()
    {
        var token = TestContext.Current.CancellationToken;
        string wavPath = Path.Combine(tempDir, "nested", "capture.wav");
        float[] sourceSamples = TestSignals.Sine(AudioFormat.CaptionSampleRate, 320 * 10, 1_000, 0.5f);
        var inner = new InMemoryAudioSource(AudioFormat.Caption, sourceSamples, frameSize: 320);

        List<float> passthrough = [];
        await using (var tap = new WavTapAudioSource(inner, wavPath))
        {
            // Lazy open: file does not exist until first frame is read.
            Assert.False(File.Exists(wavPath));

            await foreach (AudioFrame frame in tap.ReadFramesAsync(token))
            {
                passthrough.AddRange(frame.Samples.ToArray());
            }

            Assert.Equal(sourceSamples.Length, tap.WrittenSamples);
            Assert.False(tap.CapReached);
        }

        Assert.Equal(sourceSamples, passthrough.ToArray());
        Assert.True(File.Exists(wavPath));

        using var file = File.OpenRead(wavPath);
        var reader = new WavReader(file);
        Assert.Equal(AudioFormat.CaptionSampleRate, reader.Format.SampleRate);
        Assert.Equal(1, reader.Format.Channels);
        Assert.Equal(WavEncoding.Pcm16, reader.Encoding);
        Assert.Equal(sourceSamples.Length, reader.FrameCount);

        var decoded = new float[sourceSamples.Length];
        Assert.Equal(sourceSamples.Length, reader.ReadFrames(decoded));
        for (int i = 0; i < sourceSamples.Length; i++)
        {
            float expected = Pcm16.ToFloat(Pcm16.FromFloat(sourceSamples[i]));
            Assert.Equal(expected, decoded[i]);
        }
    }

    [Fact]
    public async Task Lazily_resamples_non_caption_input_to_16khz_mono_pcm16_wav_while_passing_frames_untouched()
    {
        var token = TestContext.Current.CancellationToken;
        string wavPath = Path.Combine(tempDir, "resampled.wav");
        var stereo48k = new AudioFormat(48_000, 2);
        float[] monoTone = TestSignals.Sine(48_000, 9_600, 1_000, 0.5f); // 200 ms
        float[] interleaved = new float[9_600 * 2];
        for (int i = 0; i < 9_600; i++)
        {
            interleaved[i * 2] = monoTone[i];
            interleaved[i * 2 + 1] = monoTone[i];
        }

        var inner = new InMemoryAudioSource(stereo48k, interleaved, frameSize: 960);
        int passthroughFrames = 0;
        await using (var tap = new WavTapAudioSource(inner, wavPath))
        {
            await foreach (AudioFrame frame in tap.ReadFramesAsync(token))
            {
                Assert.Equal(stereo48k, frame.Format);
                passthroughFrames++;
            }
        }

        Assert.Equal(10, passthroughFrames);
        using var file = File.OpenRead(wavPath);
        var reader = new WavReader(file);
        Assert.Equal(AudioFormat.CaptionSampleRate, reader.Format.SampleRate);
        Assert.Equal(1, reader.Format.Channels);
        Assert.Equal(WavEncoding.Pcm16, reader.Encoding);
        Assert.Equal(3_200, reader.FrameCount);
    }

    [Fact]
    public async Task Enforces_duration_cap_logs_once_and_passes_subsequent_frames_through_untouched()
    {
        var token = TestContext.Current.CancellationToken;
        string wavPath = Path.Combine(tempDir, "capped.wav");
        // 1 second of audio (50 frames of 320 samples), capped at 200 ms (3,200 samples).
        float[] sourceSamples = TestSignals.Sine(AudioFormat.CaptionSampleRate, 16_000, 440, 0.4f);
        var inner = new InMemoryAudioSource(AudioFormat.Caption, sourceSamples, frameSize: 320);

        List<string> warnings = [];
        int receivedFrames = 0;
        await using (var tap = new WavTapAudioSource(
            inner,
            wavPath,
            maxDuration: TimeSpan.FromMilliseconds(200),
            onWarning: warnings.Add))
        {
            await foreach (AudioFrame _ in tap.ReadFramesAsync(token))
            {
                receivedFrames++;
            }

            Assert.True(tap.CapReached);
            Assert.Equal(3_200, tap.WrittenSamples);
        }

        Assert.Equal(50, receivedFrames);
        string warning = Assert.Single(warnings);
        Assert.Contains("cap", warning, StringComparison.OrdinalIgnoreCase);

        // Exact file size = 44-byte header + 3,200 * 2 bytes = 6,444 bytes.
        Assert.Equal(44 + 3_200 * 2, new FileInfo(wavPath).Length);
        using var file = File.OpenRead(wavPath);
        var reader = new WavReader(file);
        Assert.Equal(3_200, reader.FrameCount);
    }

    [Fact]
    public async Task Periodically_patches_riff_header_so_mid_stream_file_is_immediately_playable()
    {
        var token = TestContext.Current.CancellationToken;
        string wavPath = Path.Combine(tempDir, "crash-safe.wav");
        // 20 frames = 400 ms, periodic header flush every 100 ms (5 frames).
        float[] sourceSamples = TestSignals.Sine(AudioFormat.CaptionSampleRate, 320 * 20, 880, 0.3f);
        var inner = new InMemoryAudioSource(AudioFormat.Caption, sourceSamples, frameSize: 320);

        await using var tap = new WavTapAudioSource(
            inner,
            wavPath,
            headerFlushInterval: TimeSpan.FromMilliseconds(100));
        await using var enumerator = tap.ReadFramesAsync(token).GetAsyncEnumerator(token);

        for (int i = 0; i < 6; i++)
        {
            Assert.True(await enumerator.MoveNextAsync());
        }

        // Open the still-active WAV before DisposeAsync (simulating an external reader after a crash/kill).
        using var snapshot = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var reader = new WavReader(snapshot);
        Assert.Equal(AudioFormat.CaptionSampleRate, reader.Format.SampleRate);
        Assert.Equal(1, reader.Format.Channels);
        Assert.Equal(WavEncoding.Pcm16, reader.Encoding);
        Assert.True(reader.FrameCount >= 1_600, $"Expected >= 1,600 flushed frames mid-stream, got {reader.FrameCount}.");
    }

    [Fact]
    public async Task Hot_caption_frame_tap_allocates_zero_managed_bytes_after_first_frame()
    {
        var token = TestContext.Current.CancellationToken;
        string wavPath = Path.Combine(tempDir, "zero-alloc.wav");
        float[] sourceSamples = TestSignals.Sine(AudioFormat.CaptionSampleRate, 320 * 60, 1_000, 0.25f);
        var inner = new InMemoryAudioSource(AudioFormat.Caption, sourceSamples, frameSize: 320);

        await using var tap = new WavTapAudioSource(inner, wavPath);
        await using var enumerator = tap.ReadFramesAsync(token).GetAsyncEnumerator(token);

        // Warm up lazy FileStream open & JIT on first 5 frames.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(await enumerator.MoveNextAsync());
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++)
        {
            Assert.True(await enumerator.MoveNextAsync());
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task Write_error_warns_once_without_breaking_frame_passthrough()
    {
        var token = TestContext.Current.CancellationToken;
        // Pointing outputPath at an existing directory forces FileStream creation to throw UnauthorizedAccessException/IOException.
        string badPath = tempDir;
        float[] sourceSamples = TestSignals.Sine(AudioFormat.CaptionSampleRate, 320 * 4, 1_000, 0.4f);
        var inner = new InMemoryAudioSource(AudioFormat.Caption, sourceSamples, frameSize: 320);

        List<string> warnings = [];
        int receivedFrames = 0;
        await using (var tap = new WavTapAudioSource(inner, badPath, onWarning: warnings.Add))
        {
            await foreach (AudioFrame _ in tap.ReadFramesAsync(token))
            {
                receivedFrames++;
            }
        }

        Assert.Equal(4, receivedFrames);
        string warning = Assert.Single(warnings);
        Assert.DoesNotContain(tempDir, warning, StringComparison.Ordinal);
    }

    private sealed class InMemoryAudioSource(AudioFormat format, float[] interleaved, int frameSize) : IAudioSource
    {
        public async IAsyncEnumerable<AudioFrame> ReadFramesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int stride = frameSize * format.Channels;
            int totalFrames = interleaved.Length / format.Channels;
            for (int frameIndex = 0; frameIndex + frameSize <= totalFrames; frameIndex += frameSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new AudioFrame(
                    format,
                    interleaved.AsMemory(frameIndex * format.Channels, stride),
                    frameIndex);
            }

            await Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
