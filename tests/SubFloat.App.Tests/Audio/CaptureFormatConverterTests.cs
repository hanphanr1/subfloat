using NAudio.Wave;
using SubFloat.Audio.Windows;
using Xunit;

namespace SubFloat.App.Tests.Audio;

public sealed class CaptureFormatConverterTests
{
    [Theory]
    [InlineData(48_000, 2, CaptureSampleEncoding.IeeeFloat32)]
    [InlineData(44_100, 2, CaptureSampleEncoding.Pcm16)]
    [InlineData(48_000, 1, CaptureSampleEncoding.Pcm24)]
    [InlineData(48_000, 2, CaptureSampleEncoding.Pcm32)]
    public void Converts_and_resamples_1khz_tone_within_half_db(int sampleRate, int channels, CaptureSampleEncoding encoding)
    {
        var format = new CaptureWaveFormat(sampleRate, channels, encoding);
        var converter = new CaptureFormatConverter(format);
        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 300, frequencyHz: 1_000, amplitude: 0.5f);

        List<float> output = [];
        output.AddRange(converter.Convert(packet).ToArray());
        output.AddRange(converter.Flush().ToArray());

        // Steady-state interior avoids the 3 ms Blackman-sinc filter edge transient.
        var interior = output.ToArray().AsSpan(320, output.Count - 640);
        float expectedRms = 0.5f / MathF.Sqrt(2f);
        float actualRms = SyntheticAudioPackets.Rms(interior);
        double dbError = 20.0 * Math.Log10(actualRms / expectedRms);

        Assert.InRange(dbError, -0.5, 0.5);
        Assert.InRange(output.Count, 4_790, 4_810);
    }

    [Fact]
    public void Pcm8_unsigned_samples_convert_accurately_at_16khz_mono()
    {
        var format = new CaptureWaveFormat(16_000, 1, CaptureSampleEncoding.Pcm8);
        var converter = new CaptureFormatConverter(format);

        byte[] raw = [0, 128, 255];
        float[] output = converter.Convert(raw).ToArray();

        Assert.Equal(3, output.Length);
        Assert.Equal(-1f, output[0], precision: 4);
        Assert.Equal(0f, output[1], precision: 4);
        Assert.Equal(127f / 128f, output[2], precision: 4);
    }

    [Fact]
    public void Surround_5_1_centre_only_speech_stays_within_6_db_of_mono()
    {
        // Standard 5.1 mask: FL(0x1) FR(0x2) FC(0x4) LFE(0x8) BL(0x10) BR(0x20) = 0x3F.
        var format = new CaptureWaveFormat(48_000, 6, CaptureSampleEncoding.IeeeFloat32, channelMask: 0x3F);
        var converter = new CaptureFormatConverter(format);
        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 250, frequencyHz: 1_000, amplitude: 0.5f, onlyChannel: 2);

        List<float> output = [];
        output.AddRange(converter.Convert(packet).ToArray());
        output.AddRange(converter.Flush().ToArray());

        var interior = output.ToArray().AsSpan(320, output.Count - 640);
        float monoRms = 0.5f / MathF.Sqrt(2f);
        double dbRelativeToMono = 20.0 * Math.Log10(SyntheticAudioPackets.Rms(interior) / monoRms);

        Assert.InRange(dbRelativeToMono, -6.0, 0.5);
    }

    [Fact]
    public void Trailing_unaligned_bytes_are_ignored_safely()
    {
        var format = new CaptureWaveFormat(16_000, 2, CaptureSampleEncoding.Pcm16); // BlockAlign = 4
        var converter = new CaptureFormatConverter(format);
        byte[] packet = SyntheticAudioPackets.Constant(format, frameCount: 4, value: 0.25f);
        byte[] withTrailing = [.. packet, 0xAB, 0xCD];

        float[] output = converter.Convert(withTrailing).ToArray();

        Assert.Equal(4, output.Length);
        Assert.All(output, sample => Assert.InRange(sample, 0.24f, 0.26f));
    }

    [Fact]
    public void DrainTail_flushes_pending_samples_and_reports_queued_zero_delay()
    {
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        var converter = new CaptureFormatConverter(format);
        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 100, frequencyHz: 1_000, amplitude: 0.5f);

        int firstCount = converter.Convert(packet).Length;
        Assert.True(converter.PendingOutputCount > 0);

        int tailCount = converter.DrainTail(out int queuedZeroOutputs).Length;

        Assert.Equal(1_600, firstCount + tailCount);
        Assert.Equal(converter.PendingOutputCount, queuedZeroOutputs);
        Assert.True(queuedZeroOutputs > 0);

        // Converter remains usable after DrainTail (unlike Flush).
        int nextCount = converter.Convert(packet).Length;
        Assert.Equal(1_600, nextCount);
    }

    [Fact]
    public void WaveFormatMapper_maps_standard_and_extensible_formats_and_sanitises_masks()
    {
        var floatFormat = WaveFormatMapper.FromNaudio(WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2));
        Assert.Equal(48_000, floatFormat.SampleRate);
        Assert.Equal(2, floatFormat.Channels);
        Assert.Equal(CaptureSampleEncoding.IeeeFloat32, floatFormat.Encoding);

        var pcm16 = WaveFormatMapper.FromNaudio(new WaveFormat(44_100, 16, 1));
        Assert.Equal(44_100, pcm16.SampleRate);
        Assert.Equal(1, pcm16.Channels);
        Assert.Equal(CaptureSampleEncoding.Pcm16, pcm16.Encoding);

        var extensible51 = WaveFormatMapper.FromNaudio(
            new WaveFormatExtensible(48_000, 32, 6, AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT, 32, Speakers.Surround51));
        Assert.Equal(CaptureSampleEncoding.IeeeFloat32, extensible51.Encoding);
        Assert.Equal(6, extensible51.Channels);
        Assert.Equal((uint)Speakers.Surround51, extensible51.ChannelMask);

        // Vendor mask with mismatched channel popcount falls back safely to default mask (0).
        var weirdMask = WaveFormatMapper.FromNaudio(
            new WaveFormatExtensible(48_000, 24, 2, AudioMediaSubtypes.MEDIASUBTYPE_PCM, 24, Speakers.Surround51));
        Assert.Equal(CaptureSampleEncoding.Pcm24, weirdMask.Encoding);
        Assert.Equal(0u, weirdMask.ChannelMask);
    }

    [Fact]
    public void WaveFormatMapper_rejects_unsupported_encodings_and_ranges()
    {
        Assert.Throws<AudioFormatNotSupportedException>(() => WaveFormatMapper.FromNaudio(WaveFormat.CreateMuLawFormat(8_000, 1)));
        Assert.Throws<AudioFormatNotSupportedException>(() => WaveFormatMapper.FromNaudio(new WaveFormat(48_000, 16, 10)));
        Assert.Throws<AudioFormatNotSupportedException>(() => WaveFormatMapper.FromNaudio(new WaveFormat(500_000, 16, 2)));
        Assert.Throws<AudioFormatNotSupportedException>(() => WaveFormatMapper.FromNaudio(
            WaveFormat.CreateCustomFormat(WaveFormatEncoding.Pcm, 48_000, 2, 48_000 * 8, blockAlign: 8, bitsPerSample: 16)));
    }
}
