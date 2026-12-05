using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class FileAudioSourceTests
{
    [Theory]
    [InlineData(1.0, 100)]
    [InlineData(2.0, 50)]
    [InlineData(4.0, 25)]
    public async Task Paced_playback_delivers_100_ms_chunks_on_the_injected_clock(double speed, int periodMs)
    {
        using var folder = new TempDirectory();
        float[] samples = Speech.Tone(1_000);
        string path = Write(folder, AudioFormat.Caption, samples);
        var clock = new PipelineClock();
        await using var source = new FileAudioSource(path, clock, speed);
        var token = TestContext.Current.CancellationToken;

        await using var frames = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(AudioFormat.Caption, frames.Current.Format);
        Assert.Equal(1_600, frames.Current.FrameCount);
        Assert.Equal(0, frames.Current.StartSample);
        Assert.Equal(samples.AsSpan(0, 1_600).ToArray(), frames.Current.Samples.ToArray());

        var next = frames.MoveNextAsync();
        Assert.False(next.IsCompleted);
        clock.AdvanceMs(periodMs - 1);
        Assert.False(next.IsCompleted);
        clock.AdvanceMs(1);
        Assert.True(await next.AsTask().WaitAsync(PipelineProbe.Timeout, token));
        Assert.Equal(1_600, frames.Current.StartSample);
        Assert.Equal(1, clock.ActiveTimers);
    }

    [Fact]
    public async Task Accelerated_playback_reads_the_whole_file_without_timers()
    {
        using var folder = new TempDirectory();
        var format = new AudioFormat(48_000, 2);
        string path = Write(folder, format, Speech.Tone(1_050, Speech.Quiet, 48_000, 2));
        var clock = new PipelineClock();
        await using var source = new FileAudioSource(path, clock, double.PositiveInfinity);

        long frames = 0;
        long expectedStart = 0;
        await foreach (var frame in source.ReadFramesAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal(format, frame.Format);
            Assert.Equal(expectedStart, frame.StartSample);
            Assert.InRange(frame.FrameCount, 1, 4_800);
            Assert.Equal(0, clock.ActiveTimers);
            expectedStart += frame.FrameCount;
            frames += frame.FrameCount;
        }

        Assert.Equal(50_400, frames);
    }

    [Fact]
    public async Task A_new_enumeration_continues_where_the_previous_one_stopped()
    {
        using var folder = new TempDirectory();
        string path = Write(folder, AudioFormat.Caption, Speech.Tone(1_000));
        var clock = new PipelineClock();
        await using var source = new FileAudioSource(path, clock, double.PositiveInfinity);
        var token = TestContext.Current.CancellationToken;

        await using (var first = source.ReadFramesAsync(token).GetAsyncEnumerator(token))
        {
            Assert.True(await first.MoveNextAsync());
            Assert.True(await first.MoveNextAsync());
        }

        await using var second = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        Assert.True(await second.MoveNextAsync());
        Assert.Equal(3_200, second.Current.StartSample);
    }

    [Fact]
    public async Task Concurrent_enumerations_are_rejected()
    {
        using var folder = new TempDirectory();
        string path = Write(folder, AudioFormat.Caption, Speech.Tone(1_000));
        var clock = new PipelineClock();
        await using var source = new FileAudioSource(path, clock);
        var token = TestContext.Current.CancellationToken;

        await using var first = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        Assert.True(await first.MoveNextAsync());
        await using var second = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await second.MoveNextAsync());
    }

    [Fact]
    public async Task Unreadable_files_fail_with_typed_exceptions_on_first_read()
    {
        using var folder = new TempDirectory();
        string garbage = folder.Combine("garbage.wav");
        await File.WriteAllBytesAsync(garbage, new byte[64], TestContext.Current.CancellationToken);
        var clock = new PipelineClock();
        var token = TestContext.Current.CancellationToken;

        await using (var malformed = new FileAudioSource(garbage, clock))
        {
            await Assert.ThrowsAsync<WavFormatException>(async () =>
            {
                await foreach (var _ in malformed.ReadFramesAsync(token))
                {
                }
            });
        }

        await using var missing = new FileAudioSource(folder.Combine("missing.wav"), clock);
        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
        {
            await foreach (var _ in missing.ReadFramesAsync(token))
            {
            }
        });
    }

    [Fact]
    public async Task Cancellation_ends_a_paced_wait_promptly_and_disposal_is_final()
    {
        using var folder = new TempDirectory();
        string path = Write(folder, AudioFormat.Caption, Speech.Tone(1_000));
        var clock = new PipelineClock();
        var source = new FileAudioSource(path, clock);
        using var cancellation = new CancellationTokenSource();

        var frames = source.ReadFramesAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        Assert.True(await frames.MoveNextAsync());
        var next = frames.MoveNextAsync().AsTask();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken));
        await frames.DisposeAsync();
        Assert.Equal(0, clock.ActiveTimers);

        await source.DisposeAsync();
        await source.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Fact]
    public void Invalid_arguments_are_rejected()
    {
        var clock = new PipelineClock();
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileAudioSource("a.wav", clock, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileAudioSource("a.wav", clock, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileAudioSource("a.wav", clock, double.NaN));
        Assert.Throws<ArgumentException>(() => new FileAudioSource(" ", clock));
        Assert.Throws<ArgumentNullException>(() => new FileAudioSource("a.wav", null!));
    }

    [Theory]
    [InlineData(1e-20)]
    [InlineData(1e-9)]
    [InlineData(3e-8)]
    public void A_speed_too_slow_for_the_pacing_timer_is_rejected_by_the_constructor(double speed)
    {
        var clock = new PipelineClock();
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new FileAudioSource("a.wav", clock, speed));
        Assert.Equal("speed", error.ParamName);
    }

    [Fact]
    public async Task A_one_hertz_file_rejects_a_speed_that_overflows_the_pacing_timer_without_leaking_the_file()
    {
        using var folder = new TempDirectory();
        string path = folder.Combine("one-hz.wav");
        await File.WriteAllBytesAsync(path, WavBytes.Pcm16(1, 1, 4), TestContext.Current.CancellationToken);
        var clock = new PipelineClock();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new FileAudioSource(path, clock, 3e-8));
        Assert.Equal("speed", error.ParamName);
        AssertReleased(path);

        // Just above the 1 Hz pacing limit opens, delivers a frame, and releases cleanly.
        await using (var valid = new FileAudioSource(path, clock, 3e-7))
        {
            var token = TestContext.Current.CancellationToken;
            await using var frames = valid.ReadFramesAsync(token).GetAsyncEnumerator(token);
            Assert.True(await frames.MoveNextAsync());
            Assert.Equal(1, frames.Current.FrameCount);
        }

        AssertReleased(path);
    }

    [Theory]
    [InlineData(30_000_000, 1)]
    [InlineData(21_474_836, 8)]
    [InlineData(500_000, 1)]
    public async Task A_rate_the_resampler_cannot_take_fails_as_malformed_and_releases_the_file(int sampleRate, int channels)
    {
        using var folder = new TempDirectory();
        string path = folder.Combine("hostile.wav");
        await File.WriteAllBytesAsync(path, WavBytes.Pcm16(sampleRate, channels), TestContext.Current.CancellationToken);
        await using var source = new FileAudioSource(path, new PipelineClock(), double.PositiveInfinity);
        var token = TestContext.Current.CancellationToken;

        long before = GC.GetAllocatedBytesForCurrentThread();
        var frames = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var first = frames.MoveNextAsync();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.ThrowsAsync<WavFormatException>(async () => await first);
        await frames.DisposeAsync();
        Assert.True(allocated < MaxOpenBytes, $"Opening a 44-byte file allocated {allocated} bytes.");
        AssertReleased(path);
    }

    [Fact]
    public async Task The_largest_supported_format_opens_within_a_small_memory_bound()
    {
        using var folder = new TempDirectory();
        string path = folder.Combine("wide.wav");
        await File.WriteAllBytesAsync(path, WavBytes.Pcm16(384_000, 8, 384_000 * 8 * 2 / 5), TestContext.Current.CancellationToken);
        var clock = new PipelineClock();
        await using var source = new FileAudioSource(path, clock);
        var token = TestContext.Current.CancellationToken;

        long before = GC.GetAllocatedBytesForCurrentThread();
        await using var frames = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var first = frames.MoveNextAsync();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(await first);
        Assert.True(allocated < MaxOpenBytes, $"Opening a 384 kHz 8-channel file allocated {allocated} bytes.");
        Assert.InRange(frames.Current.Samples.Length, 8, MaxOpenBytes / sizeof(float));

        // A shorter block is paced by its own duration, so playback stays real time.
        int blockFrames = frames.Current.FrameCount;
        Assert.True(blockFrames < 38_400, "The block is capped below 100 ms of this format.");
        var period = TimeSpan.FromTicks(blockFrames * TimeSpan.TicksPerSecond / 384_000);
        var next = frames.MoveNextAsync();
        clock.Advance(period - TimeSpan.FromTicks(1));
        Assert.False(next.IsCompleted);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(await next.AsTask().WaitAsync(PipelineProbe.Timeout, token));
        Assert.Equal(blockFrames, frames.Current.StartSample);
    }

    [Fact]
    public async Task A_very_low_rate_file_still_yields_all_of_its_frames()
    {
        using var folder = new TempDirectory();
        var format = new AudioFormat(8, 1);
        float[] samples = [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.75f];
        string path = Write(folder, format, samples);
        await using var source = new FileAudioSource(path, new PipelineClock(), double.PositiveInfinity);

        var read = new List<float>();
        await foreach (var frame in source.ReadFramesAsync(TestContext.Current.CancellationToken))
        {
            Assert.InRange(frame.FrameCount, 1, 8);
            read.AddRange(frame.Samples.ToArray());
        }

        Assert.Equal(samples, read);
    }

    [Fact]
    public async Task A_read_failure_closes_the_file_and_later_reads_fail_the_same_way()
    {
        using var folder = new TempDirectory();
        string path = folder.Combine("truncated.wav");
        // Valid PCM16 header declaring 1,000 ms (32,000 bytes) while the physical file is truncated after 8,000 bytes.
        byte[] full = WavBytes.Pcm16(AudioFormat.CaptionSampleRate, 1, AudioFormat.CaptionSampleRate * 2);
        await File.WriteAllBytesAsync(path, full.AsMemory(0, 44 + 8_000), TestContext.Current.CancellationToken);
        await using var source = new FileAudioSource(path, new PipelineClock(), double.PositiveInfinity)
        {
            // Non-seekable wrapper lets WavReader accept the header and hit physical EOF mid-chunk while FileAudioSource
            // still holds a real FileShare.Read FileStream on disk (compatible with Windows mandatory file sharing).
            StreamWrapper = static inner => new NonSeekableStream(inner),
        };
        var token = TestContext.Current.CancellationToken;

        await using (var frames = source.ReadFramesAsync(token).GetAsyncEnumerator(token))
        {
            Assert.True(await frames.MoveNextAsync());
            Assert.Equal(1_600, frames.Current.FrameCount);

            await Assert.ThrowsAsync<WavFormatException>(async () =>
            {
                while (await frames.MoveNextAsync())
                {
                }
            });
        }

        AssertReleased(path);
        var later = await Assert.ThrowsAsync<WavFormatException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });
        Assert.IsType<WavFormatException>(later.InnerException);
    }

    /// <summary>One capped block buffer plus the 16 KiB file buffer and small objects.</summary>
    private const int MaxOpenBytes = 256 * 1024;

    private static void AssertReleased(string path)
    {
        // The source opens with FileShare.Read; exclusive access proves its handle is closed.
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static string Write(TempDirectory folder, AudioFormat format, float[] samples)
    {
        string path = folder.Combine("input.wav");
        using var stream = File.Create(path);
        WavWriter.Write(stream, format, WavEncoding.Float32, samples);
        return path;
    }

    /// <summary>Forwards reads and disposal to an underlying file stream while reporting <see cref="CanSeek"/> as false.</summary>
    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
