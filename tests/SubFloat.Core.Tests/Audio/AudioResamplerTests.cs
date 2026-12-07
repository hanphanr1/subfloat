using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.Core.Tests.Audio;

public sealed class AudioResamplerTests
{
    [Theory]
    [InlineData(48_000)]
    [InlineData(44_100)]
    public void Passband_keeps_1_khz_amplitude_within_half_a_decibel(int sampleRate)
    {
        const float amplitude = 0.5f;
        float[] input = TestSignals.Sine(sampleRate, sampleRate, 1_000, amplitude);
        float[] output = Resample(input, new AudioFormat(sampleRate, 1));

        Assert.Equal(16_000, output.Length);
        double gainDb = 20 * Math.Log10(Rms(output.AsSpan(512, 14_976)) / (amplitude / Math.Sqrt(2)));
        Assert.InRange(gainDb, -0.5, 0.5);
    }

    [Theory]
    [InlineData(48_000, 8_050)]
    [InlineData(44_100, 8_050)]
    [InlineData(48_000, 9_000)]
    [InlineData(44_100, 9_000)]
    public void Suppresses_aliasing_below_minus_60_decibels(int sampleRate, int frequency)
    {
        float[] input = TestSignals.Sine(sampleRate, sampleRate, frequency);
        float[] output = Resample(input, new AudioFormat(sampleRate, 1));

        // Leave out the beginning and end transients caused by the finite tone.
        double gainDb = 20 * Math.Log10(Rms(output.AsSpan(512, 14_976)) * Math.Sqrt(2));
        Assert.True(gainDb < -60, $"Stopband gain was {gainDb:F2} dB.");
    }

    [Fact]
    public void Stereo_is_averaged_at_the_output_rate()
    {
        float[] output = Resample([1, -1, 1, 0, 0.5f, 0.5f], new AudioFormat(16_000, 2));

        Assert.Equal(new float[] { 0, 0.5f, 0.5f }, output);
    }

    [Theory]
    [InlineData(6, 0x3fu)]
    [InlineData(6, 0x60fu)]
    [InlineData(8, 0x63fu)]
    public void Surround_keeps_dialogue_and_surround_energy_omits_lfe_and_avoids_coherent_clipping(int channels, uint mask)
    {
        var input = new float[5 * channels];
        // Frame 0: centre-only dialogue (channel 2 = FC)
        input[2] = 1f;
        // Frame 1: LFE-only (channel 3 = LFE)
        input[channels + 3] = 1f;
        // Frame 2: last surround channel only
        input[2 * channels + (channels - 1)] = 1f;
        // Frame 3: full-scale coherent positive across all channels
        input.AsSpan(3 * channels, channels).Fill(1f);
        // Frame 4: full-scale coherent negative across all channels
        input.AsSpan(4 * channels, channels).Fill(-1f);

        float[] output = Resample(input, new AudioFormat(16_000, channels, mask));

        // ITU-R BS.775 centre weight (1/sqrt(2) ≈ 0.7071, -3.01 dB), LFE omitted, surround = 0.3536,
        // and smooth soft-limiting prevents coherent clipping outside [-1, 1].
        Assert.InRange(output[0], 0.70f, 0.72f);
        Assert.Equal(0, output[1]);
        Assert.True(output[2] > 0 && output[0] > output[2]);
        Assert.InRange(output[3], 0.99f, 1.0f);
        Assert.InRange(output[4], -1.0f, -0.99f);
    }

    [Theory]
    [InlineData(4, 0x33u)]
    [InlineData(6, 0x3fu)]
    [InlineData(6, 0x60fu)]
    [InlineData(8, 0x63fu)]
    public void Stereo_in_surround_preserves_speech_level_within_1_decibel_of_stereo(int channels, uint mask)
    {
        const int sampleRate = 48_000;
        const float amplitude = 0.4f;
        float[] monoTone = TestSignals.Sine(sampleRate, sampleRate, 1_000, amplitude);

        var stereoInput = new float[sampleRate * 2];
        var surroundInput = new float[sampleRate * channels];
        for (int frame = 0; frame < sampleRate; frame++)
        {
            stereoInput[frame * 2] = monoTone[frame];
            stereoInput[frame * 2 + 1] = monoTone[frame];
            // Browser stereo playback into a surround endpoint populates FL (0) and FR (1), leaving others 0.
            surroundInput[frame * channels] = monoTone[frame];
            surroundInput[frame * channels + 1] = monoTone[frame];
        }

        float[] stereoOutput = Resample(stereoInput, new AudioFormat(sampleRate, 2));
        float[] surroundOutput = Resample(surroundInput, new AudioFormat(sampleRate, channels, mask));

        double relativeDb = 20 * Math.Log10(
            Rms(surroundOutput.AsSpan(512, 14_976)) / Rms(stereoOutput.AsSpan(512, 14_976)));
        Assert.InRange(relativeDb, -1.0, 1.0);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public void Zero_channel_mask_surround_uses_standard_windows_layout_preserving_stereo_and_centre(int channels)
    {
        const int sampleRate = 48_000;
        const float amplitude = 0.4f;
        float[] monoTone = TestSignals.Sine(sampleRate, sampleRate, 1_000, amplitude);

        var stereoInput = new float[sampleRate * 2];
        var surroundStereoInput = new float[sampleRate * channels];
        var surroundCentreInput = new float[sampleRate * channels];
        for (int frame = 0; frame < sampleRate; frame++)
        {
            stereoInput[frame * 2] = monoTone[frame];
            stereoInput[frame * 2 + 1] = monoTone[frame];
            surroundStereoInput[frame * channels] = monoTone[frame];
            surroundStereoInput[frame * channels + 1] = monoTone[frame];
            surroundCentreInput[frame * channels + 2] = monoTone[frame];
        }

        var masklessFormat = new AudioFormat(sampleRate, channels, channelMask: 0);
        float[] stereoOutput = Resample(stereoInput, new AudioFormat(sampleRate, 2));
        float[] surroundStereoOutput = Resample(surroundStereoInput, masklessFormat);
        float[] surroundCentreOutput = Resample(surroundCentreInput, masklessFormat);

        double stereoRelativeDb = 20 * Math.Log10(
            Rms(surroundStereoOutput.AsSpan(512, 14_976)) / Rms(stereoOutput.AsSpan(512, 14_976)));
        double centreRelativeDb = 20 * Math.Log10(
            Rms(surroundCentreOutput.AsSpan(512, 14_976)) / Rms(stereoOutput.AsSpan(512, 14_976)));

        Assert.InRange(stereoRelativeDb, -1.0, 1.0);
        Assert.InRange(centreRelativeDb, -4.0, -2.0);
    }

    [Theory]
    [InlineData(6, 0x3fu)]
    [InlineData(6, 0x60fu)]
    [InlineData(8, 0x63fu)]
    public void Centre_channel_speech_stays_within_6_decibels_of_mono(int channels, uint mask)
    {
        const int sampleRate = 48_000;
        const float amplitude = 0.5f;
        float[] monoInput = TestSignals.Sine(sampleRate, sampleRate, 1_000, amplitude);
        float[] monoOutput = Resample(monoInput, new AudioFormat(sampleRate, 1));

        var surroundInput = new float[sampleRate * channels];
        for (int frame = 0; frame < sampleRate; frame++)
        {
            // Bit 2 (0x4, Front Centre) is channel index 2 in 5.1 and 7.1 masks (FL=0, FR=1, FC=2).
            surroundInput[frame * channels + 2] = monoInput[frame];
        }

        float[] surroundOutput = Resample(surroundInput, new AudioFormat(sampleRate, channels, mask));
        double relativeDb = 20 * Math.Log10(
            Rms(surroundOutput.AsSpan(512, 14_976)) / Rms(monoOutput.AsSpan(512, 14_976)));
        Assert.InRange(relativeDb, -6.0, 0.5);
    }

    [Fact]
    public void Lfe_only_mono_uses_equal_weight_instead_of_silence()
    {
        float[] output = Resample([0.5f, -0.25f, 0.75f], new AudioFormat(16_000, 1, 0x8));

        Assert.Equal(new float[] { 0.5f, -0.25f, 0.75f }, output);
    }

    [Theory]
    [InlineData(48_000, 1)]
    [InlineData(44_100, 2)]
    [InlineData(44_100, 3)]
    [InlineData(48_000, 4)]
    [InlineData(44_100, 5)]
    [InlineData(48_000, 6)]
    [InlineData(44_100, 7)]
    [InlineData(48_000, 8)]
    [InlineData(8_000, 1)]
    [InlineData(22_050, 1)]
    [InlineData(47_999, 1)]
    public void Odd_chunk_sizes_match_one_shot_for_float_and_pcm16(int sampleRate, int channels)
    {
        const int inputFrames = 4_117;
        var format = new AudioFormat(sampleRate, channels);
        float[] noise = TestSignals.Noise(inputFrames * channels);
        short[] pcm = Array.ConvertAll(noise, Pcm16.FromFloat);
        float[] input = Array.ConvertAll(pcm, Pcm16.ToFloat);
        float[] expected = Resample(input, format);
        var streamedFloat = new AudioResampler(format);
        var streamedPcm = new AudioResampler(format);
        var floatOutput = new float[expected.Length];
        var pcmOutput = new float[expected.Length];

        int[] chunkSizes = [1, 3, 97, 5, 129, 11, 255];
        int written = 0;
        int chunk = 0;
        for (int offset = 0; offset < inputFrames;)
        {
            int count = Math.Min(chunkSizes[chunk++ % chunkSizes.Length], inputFrames - offset);
            int available = streamedFloat.GetOutputCount(count);
            Assert.Equal(available, streamedFloat.Process(input.AsSpan(offset * channels, count * channels), floatOutput.AsSpan(written, available)));
            Assert.Equal(available, streamedPcm.Process(pcm.AsSpan(offset * channels, count * channels), pcmOutput.AsSpan(written, available)));
            written += available;
            offset += count;
        }

        Assert.Equal(expected.Length - written, streamedFloat.Flush(floatOutput.AsSpan(written)));
        Assert.Equal(expected.Length - written, streamedPcm.Flush(pcmOutput.AsSpan(written)));
        Assert.Equal(expected, floatOutput);
        Assert.Equal(expected, pcmOutput);
        Assert.Equal((int)Math.Ceiling(inputFrames * 16_000.0 / sampleRate), expected.Length);
    }

    [Fact]
    public void Rejecting_short_output_does_not_consume_input_or_tail()
    {
        var format = new AudioFormat(48_000, 1);
        float[] input = TestSignals.Sweep(48_000, 1_001, 100, 11_000);
        float[] expected = Resample(input, format);
        var resampler = new AudioResampler(format);
        var output = new float[expected.Length];

        Assert.Throws<ArgumentException>(() => resampler.Process(input, Span<float>.Empty));
        int written = resampler.Process(input, output);
        Assert.Equal(expected.Length - written, resampler.PendingOutputCount);
        Assert.Throws<ArgumentException>(() => resampler.Flush(Span<float>.Empty));
        Assert.Equal(expected.Length - written, resampler.Flush(output.AsSpan(written)));
        Assert.Equal(expected, output);
        Assert.Equal(0, resampler.Flush(Span<float>.Empty));
        Assert.Throws<InvalidOperationException>(() => resampler.Process(input, output));
    }

    [Theory]
    [InlineData(2, 0x3u)]
    [InlineData(8, 0x63fu)]
    public void Live_float_and_pcm16_conversion_allocate_no_managed_memory(int channels, uint mask)
    {
        var format = new AudioFormat(48_000, channels, mask);
        var resampler = new AudioResampler(format);
        float[] samples = TestSignals.Silence(960 * format.Channels);
        var pcmSamples = new short[samples.Length];
        var output = new float[320];
        // Warm up thoroughly so tier-1 JIT and dynamic PGO settle before measuring allocations.
        for (int i = 0; i < 1_000; i++)
        {
            resampler.Process(samples, output);
            resampler.Process(pcmSamples, output);
        }

        long minAllocated = long.MaxValue;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                resampler.Process(samples, output);
                resampler.Process(pcmSamples, output);
            }

            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (bytes < minAllocated)
            {
                minAllocated = bytes;
            }

            if (minAllocated == 0)
            {
                break;
            }
        }

        Assert.Equal(0, minAllocated);
    }

    private static float[] Resample(float[] input, AudioFormat format)
    {
        var resampler = new AudioResampler(format);
        int frames = input.Length / format.Channels;
        var output = new float[(int)Math.Ceiling(frames * 16_000.0 / format.SampleRate)];
        int written = resampler.Process(input, output);
        written += resampler.Flush(output.AsSpan(written));
        Assert.Equal(output.Length, written);
        return output;
    }

    private static double Rms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (float sample in samples)
        {
            sum += (double)sample * sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }
}
