using System.Numerics;

namespace SubFloat.Core.Audio;

/// <summary>Downmixes a continuous interleaved stream to 16 kHz mono float samples.</summary>
/// <remarks>Use one instance per continuous input. All working storage is allocated at construction.</remarks>
public sealed class AudioResampler
{
    private const int OutputRate = AudioFormat.CaptionSampleRate;
    private const int PhaseCount = 160;
    private const int MaxInputRate = 384_000;
    private const int FilterHalfWidth = 48;
    private const double CutoffRatio = 0.93;

    private readonly float[] weights;
    private readonly bool requiresSoftLimit;
    private readonly float[] kernels;
    private readonly float[] history;
    private readonly int radius;
    private readonly int taps;
    private int historyHead;
    private long inputFrames;
    private long outputFrames;
    private long nextCenter;
    private int phase;
    private bool finished;

    public AudioResampler(AudioFormat inputFormat)
    {
        ArgumentNullException.ThrowIfNull(inputFormat);
        if (inputFormat.SampleRate > MaxInputRate)
        {
            throw new ArgumentOutOfRangeException(nameof(inputFormat), $"The input rate cannot exceed {MaxInputRate} Hz.");
        }

        InputFormat = inputFormat;
        double rateRatio = (double)inputFormat.SampleRate / OutputRate;
        radius = inputFormat.SampleRate == OutputRate ? 0 : (int)Math.Ceiling(FilterHalfWidth * Math.Max(1, rateRatio));
        taps = 2 * radius + 1;
        // Keep the Blackman transition band below the lower Nyquist frequency.
        kernels = radius == 0 ? [1] : BuildFilter(CutoffRatio * Math.Min(1, 1 / rateRatio));
        // Mirror the delay line so each convolution reads one contiguous history window.
        history = new float[2 * taps];
        weights = BuildMixWeights(inputFormat, out requiresSoftLimit);
    }

    public AudioFormat InputFormat { get; }

    /// <summary>Number of samples that <see cref="Flush"/> would emit at the current end of input.</summary>
    public int PendingOutputCount => finished ? 0 : CountOutputs(inputFrames);

    /// <summary>Output capacity needed to process the given number of additional input frames.</summary>
    public int GetOutputCount(int additionalInputFrames)
    {
        if (finished)
        {
            throw new InvalidOperationException("The audio stream has already been flushed.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(additionalInputFrames);
        return CountOutputs(inputFrames + additionalInputFrames - radius);
    }

    /// <summary>Consumes whole interleaved float frames and returns the number of mono samples written.</summary>
    /// <remarks>Non-finite input values are treated as silence.</remarks>
    public int Process(ReadOnlySpan<float> interleaved, Span<float> destination)
    {
        ValidateBuffers(interleaved.Length, destination);
        if (interleaved.Overlaps(destination))
        {
            throw new ArgumentException("Input and output buffers must be disjoint.", nameof(destination));
        }

        int written = 0;
        for (int offset = 0; offset < interleaved.Length; offset += weights.Length)
        {
            float mono = 0;
            for (int channel = 0; channel < weights.Length; channel++)
            {
                float sample = interleaved[offset + channel];
                if (float.IsFinite(sample))
                {
                    mono += sample * weights[channel];
                }
            }

            if (requiresSoftLimit)
            {
                mono = SoftLimit(mono);
            }

            Append(mono, destination, ref written);
        }

        return written;
    }

    /// <summary>Consumes whole interleaved PCM16 frames and returns the number of mono samples written.</summary>
    public int Process(ReadOnlySpan<short> interleaved, Span<float> destination)
    {
        ValidateBuffers(interleaved.Length, destination);
        int written = 0;
        for (int offset = 0; offset < interleaved.Length; offset += weights.Length)
        {
            float mono = 0;
            for (int channel = 0; channel < weights.Length; channel++)
            {
                mono += Pcm16.ToFloat(interleaved[offset + channel]) * weights[channel];
            }

            if (requiresSoftLimit)
            {
                mono = SoftLimit(mono);
            }

            Append(mono, destination, ref written);
        }

        return written;
    }

    /// <summary>Ends input and writes the remaining samples using zero padding at the final boundary.</summary>
    public int Flush(Span<float> destination)
    {
        if (finished)
        {
            return 0;
        }

        EnsureCapacity(destination, PendingOutputCount);
        int written = 0;
        for (int i = 0; i < radius; i++)
        {
            Append(0, destination, ref written);
        }

        finished = true;
        return written;
    }

    private void ValidateBuffers(int sampleCount, Span<float> destination)
    {
        if (sampleCount % weights.Length != 0)
        {
            throw new ArgumentException("Samples must contain whole interleaved frames.", "interleaved");
        }

        EnsureCapacity(destination, GetOutputCount(sampleCount / weights.Length));
    }

    private static void EnsureCapacity(Span<float> destination, int required)
    {
        if (destination.Length < required)
        {
            throw new ArgumentException("The destination is too short for this block of audio.", nameof(destination));
        }
    }

    private int CountOutputs(long availableInputFrames)
    {
        long available = Math.Max(0, availableInputFrames);
        long total = checked((available * OutputRate + InputFormat.SampleRate - 1) / InputFormat.SampleRate);
        return checked((int)(total - outputFrames));
    }

    private void Append(float sample, Span<float> destination, ref int written)
    {
        history[historyHead] = sample;
        history[historyHead + taps] = sample;
        historyHead++;
        if (historyHead == taps)
        {
            historyHead = 0;
        }

        inputFrames++;
        while (nextCenter + radius < inputFrames)
        {
            destination[written++] = Convolve();
            outputFrames++;
            // Keep the rational sample clock exact across arbitrarily sized input blocks.
            phase += InputFormat.SampleRate;
            nextCenter += phase / OutputRate;
            phase %= OutputRate;
        }
    }

    private float Convolve()
    {
        int phasePosition = phase * PhaseCount;
        int kernelStart = phasePosition / OutputRate * taps;
        int fraction = phasePosition % OutputRate;
        ReadOnlySpan<float> samples = history.AsSpan(historyHead, taps);
        double output = Dot(samples, kernels.AsSpan(kernelStart, taps));

        // Common input rates land exactly on a stored phase. Interpolate for other rates.
        if (fraction != 0)
        {
            double next = Dot(samples, kernels.AsSpan(kernelStart + taps, taps));
            output += (next - output) * fraction / OutputRate;
        }

        return (float)output;
    }

    private static double Dot(ReadOnlySpan<float> samples, ReadOnlySpan<float> coefficients)
    {
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            sum += samples[i] * coefficients[i];
        }

        return sum;
    }

    private float[] BuildFilter(double cutoff)
    {
        var bank = new float[(PhaseCount + 1) * taps];
        for (int step = 0; step <= PhaseCount; step++)
        {
            Span<float> kernel = bank.AsSpan(step * taps, taps);
            double fractionalCenter = (double)step / PhaseCount;
            double sum = 0;
            for (int tap = 0; tap < taps; tap++)
            {
                double offset = tap - radius - fractionalCenter;
                if (Math.Abs(offset) >= radius)
                {
                    continue;
                }

                double angle = Math.PI * offset / radius;
                double window = 0.42 + 0.5 * Math.Cos(angle) + 0.08 * Math.Cos(2 * angle);
                double sinc = offset == 0 ? cutoff : Math.Sin(Math.PI * cutoff * offset) / (Math.PI * offset);
                kernel[tap] = (float)(sinc * window);
                sum += kernel[tap];
            }

            for (int tap = 0; tap < taps; tap++)
            {
                kernel[tap] = (float)(kernel[tap] / sum);
            }
        }

        return bank;
    }

    private static float SoftLimit(float sample)
    {
        const float knee = 0.95f;
        const float headroom = 1f - knee;
        float abs = MathF.Abs(sample);
        if (abs <= knee)
        {
            return sample;
        }

        float limited = knee + headroom * MathF.Tanh((abs - knee) / headroom);
        return Math.Clamp(MathF.CopySign(limited, sample), -1f, 1f);
    }

    private static float[] BuildMixWeights(AudioFormat format, out bool requiresSoftLimit)
    {
        // ITU-R BS.775 stereo downmix averaged to mono:
        // L_out = FL + 0.7071*FC + 0.7071*Ls, R_out = FR + 0.7071*FC + 0.7071*Rs
        // => mono = 0.5*FL + 0.5*FR + 0.7071*FC + 0.3536*Ls + 0.3536*Rs (LFE omitted).
        // This keeps stereo-in-surround at 0.0 dB and centre-only dialogue at -3.01 dB, with
        // SoftLimit preventing clipping when all channels peak coherently.
        const float frontStereoWeight = 0.5f;
        const float centreWeight = 0.70710678f; // 1 / sqrt(2)
        const float surroundWeight = 0.35355339f; // 0.5 / sqrt(2)

        var mix = new float[format.Channels];
        if (format.Channels == 1)
        {
            mix[0] = 1f;
            requiresSoftLimit = false;
            return mix;
        }

        uint speakers = format.ChannelMask != 0
            ? format.ChannelMask
            : DefaultSpeakerMask(format.Channels);
        float total = 0;
        if (format.Channels == 2)
        {
            for (int channel = 0; channel < 2; channel++)
            {
                int speaker = speakers != 0 ? BitOperations.TrailingZeroCount(speakers) : channel;
                speakers &= speakers - 1;
                mix[channel] = speaker == 3 ? 0f : 1f;
                total += mix[channel];
            }

            if (total == 0)
            {
                Array.Fill(mix, 0.5f);
            }
            else
            {
                mix[0] /= total;
                mix[1] /= total;
            }

            requiresSoftLimit = false;
            return mix;
        }

        for (int channel = 0; channel < mix.Length; channel++)
        {
            int speaker = speakers != 0 ? BitOperations.TrailingZeroCount(speakers) : channel;
            speakers &= speakers - 1;
            mix[channel] = speaker switch
            {
                0 or 1 => frontStereoWeight, // Front left and right
                2 => centreWeight, // Front centre
                3 => 0f, // Low-frequency effects
                _ => surroundWeight, // Back, side and height channels
            };
            total += mix[channel];
        }

        if (total == 0)
        {
            // Fall back to equal weights when all declared channels are LFE-only.
            Array.Fill(mix, 1f / mix.Length);
            requiresSoftLimit = false;
            return mix;
        }

        requiresSoftLimit = total > 1.0001f;
        return mix;
    }

    private static uint DefaultSpeakerMask(int channels) => channels switch
    {
        1 => 0x4u,
        2 => 0x3u,
        3 => 0x7u,
        4 => 0x33u,
        5 => 0x37u,
        6 => 0x3fu,
        7 => 0x13fu,
        8 => 0x63fu,
        _ => 0u,
    };
}
