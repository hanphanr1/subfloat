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

    private static string Write(TempDirectory folder, AudioFormat format, float[] samples)
    {
        string path = folder.Combine("input.wav");
        using var stream = File.Create(path);
        WavWriter.Write(stream, format, WavEncoding.Float32, samples);
        return path;
    }
}
