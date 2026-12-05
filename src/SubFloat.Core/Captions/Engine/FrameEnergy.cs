using SubFloat.Core.Audio;

namespace SubFloat.Core.Captions.Engine;

/// <summary>
/// Measures appended samples and retains at most two seconds of completed frame energies
/// (100 entries at 20 ms per frame), plus one in-progress frame. Reused across segments.
/// </summary>
internal sealed class FrameEnergy(int frameSize)
{
    private const int LookbackSamples = 2 * AudioFormat.CaptionSampleRate;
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

    public int FindCut(int priorSnapshotSamples)
    {
        int first = Math.Max(0, completedFrames - frames.Length);
        int cut = 0;
        int nearest = int.MaxValue;
        double minimum = double.PositiveInfinity;
        for (int frame = first; frame < completedFrames; frame++)
        {
            double power = frames[frame % frames.Length];
            int end = (frame + 1) * frameSize;
            // When the troughs have the same energy, prefer the one nearest the prior
            // hypothesis end, which is the only timing clue available for agreement.
            int distance = Math.Abs(end - priorSnapshotSamples);
            if (power < minimum || (power == minimum && distance < nearest))
            {
                minimum = power;
                nearest = distance;
                cut = end;
            }
        }

        return cut;
    }
}
