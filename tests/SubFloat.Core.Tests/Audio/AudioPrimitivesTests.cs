using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.Core.Tests.Audio;

public sealed class AudioPrimitivesTests
{
    [Fact]
    public void Frame_counts_interleaved_samples_in_sample_frames()
    {
        var format = new AudioFormat(48_000, 2);
        float[] samples = [1, 2, 3, 4];
        var frame = new AudioFrame(format, samples, startSample: 960);

        Assert.Equal(format, frame.Format);
        Assert.Equal(960, frame.StartSample);
        Assert.Equal(2, frame.FrameCount);
        Assert.Equal(samples, frame.Samples.ToArray());
        Assert.Throws<ArgumentException>(() => new AudioFrame(format, samples.AsMemory(1), 0));
    }

    [Fact]
    public void Format_uses_standard_channel_order_and_checks_explicit_masks()
    {
        Assert.Equal(0x3fu, new AudioFormat(48_000, 6).ChannelMask);
        Assert.Equal(0x60fu, new AudioFormat(48_000, 6, 0x60f).ChannelMask);
        Assert.Throws<ArgumentException>(() => new AudioFormat(48_000, 2, 0x4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioFormat(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioFormat(48_000, 9));
    }

    [Theory]
    [InlineData(short.MinValue, -1f)]
    [InlineData(-16384, -0.5f)]
    [InlineData(0, 0f)]
    [InlineData(16384, 0.5f)]
    [InlineData(short.MaxValue, 32767f / 32768f)]
    public void Pcm16_scaling_round_trips(short pcm, float sample)
    {
        Assert.Equal(sample, Pcm16.ToFloat(pcm));
        Assert.Equal(pcm, Pcm16.FromFloat(sample));
    }

    [Fact]
    public void Pcm16_conversion_rounds_and_saturates()
    {
        Assert.Equal((short)1, Pcm16.FromFloat(0.5f / 32768f));
        Assert.Equal((short)-1, Pcm16.FromFloat(-0.5f / 32768f));
        Assert.Equal((short)2, Pcm16.FromFloat(1.5f / 32768f));
        Assert.Equal((short)-2, Pcm16.FromFloat(-1.5f / 32768f));
        Assert.Equal((short)2, Pcm16.FromFloat(1.75f / 32768f));
        Assert.Equal((short)-2, Pcm16.FromFloat(-1.75f / 32768f));
        Assert.Equal(short.MaxValue, Pcm16.FromFloat(1f));
        Assert.Equal(short.MinValue, Pcm16.FromFloat(-2f));
        Assert.Equal(short.MaxValue, Pcm16.FromFloat(float.PositiveInfinity));
        Assert.Equal((short)0, Pcm16.FromFloat(float.NaN));
    }

    [Fact]
    public void Ring_buffer_wraps_and_reads_oldest_remaining_samples_first()
    {
        var buffer = new RingBuffer<float>(4);
        var readback = new float[4];

        Assert.Equal(0, buffer.Write([1, 2, 3]));
        Assert.Equal(2, buffer.Read(readback.AsSpan(0, 2)));
        Assert.Equal(new float[] { 1, 2 }, readback[..2]);

        Assert.Equal(0, buffer.Write([4, 5, 6]));
        Assert.Equal(1, buffer.Write([7]));
        Assert.Equal(4, buffer.Count);
        Assert.Equal(4, buffer.Read(readback));
        Assert.Equal(new float[] { 4, 5, 6, 7 }, readback);
        Assert.Equal(0, buffer.Read(readback));
    }

    [Fact]
    public void Ring_buffer_keeps_the_newest_samples_of_an_oversized_write()
    {
        var buffer = new RingBuffer<float>(3);
        var readback = new float[4];

        Assert.Equal(0, buffer.Write([1, 2]));
        Assert.Equal(4, buffer.Write([3, 4, 5, 6, 7]));
        Assert.Equal(3, buffer.Read(readback));
        Assert.Equal(new float[] { 5, 6, 7, 0 }, readback);
    }
}
