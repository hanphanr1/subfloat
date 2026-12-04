namespace SubFloat.Core.Audio;

/// <summary>A contiguous block of interleaved float samples on a source's sample clock.</summary>
public readonly record struct AudioFrame
{
    public AudioFrame(AudioFormat format, ReadOnlyMemory<float> samples, long startSample)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentOutOfRangeException.ThrowIfNegative(startSample);
        if (samples.Length % format.Channels != 0)
        {
            throw new ArgumentException("Samples must contain whole interleaved frames.", nameof(samples));
        }

        Format = format;
        Samples = samples;
        StartSample = startSample;
    }

    public AudioFormat Format { get; }

    public ReadOnlyMemory<float> Samples { get; }

    /// <summary>Zero-based index of the first sample per channel, in units of the format's sample rate.</summary>
    public long StartSample { get; }

    public int FrameCount => Samples.IsEmpty ? 0 : Samples.Length / Format.Channels;
}
