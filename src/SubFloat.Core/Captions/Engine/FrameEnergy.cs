using SubFloat.Core.Audio;

namespace SubFloat.Core.Captions.Engine;

/// <summary>
/// Measures appended samples and retains at most two seconds of completed frame energies
/// (100 entries at 20 ms per frame), plus one in-progress frame. Reused across segments.
/// </summary>
internal sealed class FrameEnergy(int frameSize)
{
    private const int LookbackSamples = 2 * AudioFormat.CaptionSampleRate;

    /// <summary>
    /// Frames in the sliding window that locates a pause (40 ms at 20 ms frames): as short as the gaps between words in
    /// fluent speech, yet long enough that one quiet frame inside a word (a stop closure, a click) does not win.
    /// </summary>
    private const int PauseFrames = 2;

    private readonly double[] frames = new double[(LookbackSamples + frameSize - 1) / frameSize];
    private double totalPower;
    private double framePower;
    private int frameSamples;
    private int completedFrames;

    public float Rms(int sampleCount) => (float)Math.Sqrt(totalPower / sampleCount);

    public void Reset()
    {
        totalPower = 0;
        framePower = 0;
        frameSamples = 0;
        completedFrames = 0;
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            int count = Math.Min(frameSize - frameSamples, samples.Length);
            double power = 0;
            foreach (float sample in samples[..count])
            {
                if (float.IsFinite(sample))
                {
                    power += (double)sample * sample;
                }
            }

            framePower += power;
            totalPower += power;
            frameSamples += count;
            if (frameSamples == frameSize)
            {
                frames[completedFrames % frames.Length] = framePower;
                completedFrames++;
                framePower = 0;
                frameSamples = 0;
            }

            samples = samples[count..];
        }
    }

    /// <summary>
    /// Returns the frame boundary in the middle of the quietest 40 ms window that ends at or before
    /// <paramref name="endSamples"/>, within the retained two seconds. A word gap is the quietest stretch
    /// of continuous speech, so the cut lands between words rather than inside one. Equally quiet windows
    /// prefer the one closest to <paramref name="endSamples"/>. Without a complete window in range, the
    /// result is <paramref name="endSamples"/>. Allocation-free.
    /// </summary>
    public int FindPause(int endSamples)
    {
        int first = Math.Max(0, completedFrames - frames.Length);
        int last = Math.Min(completedFrames, endSamples / frameSize);
        if (last - first < PauseFrames)
        {
            return endSamples;
        }

        double window = 0;
        for (int frame = last - PauseFrames; frame < last; frame++)
        {
            window += frames[frame % frames.Length];
        }

        double quietest = window;
        int quietestEnd = last;
        for (int end = last - 1; end - PauseFrames >= first; end--)
        {
            window += frames[(end - PauseFrames) % frames.Length] - frames[end % frames.Length];
            if (window < 0)
            {
                // Rounding after loud frames leave the window; a negative sum would invert the tie-break below.
                window = 0;
            }

            if (window < quietest * 0.999_999)
            {
                quietest = window;
                quietestEnd = end;
            }
        }

        return (quietestEnd - (PauseFrames / 2)) * frameSize;
    }
}
