namespace SubFloat.Core.Vad;

/// <summary>Per-frame RMS energy detector with adaptive noise floor and start/end hysteresis.</summary>
public sealed class EnergyVad
{
    private readonly VadOptions options;

    public EnergyVad(VadOptions? options = null)
    {
        this.options = options ?? new VadOptions();
        this.options.Validate();
        NoiseFloorRms = Math.Max(this.options.MinNoiseFloorRms, this.options.InitialNoiseFloorRms);
    }

    public float NoiseFloorRms { get; private set; }

    public float StartThresholdRms =>
        Math.Max(options.MinStartThresholdRms, NoiseFloorRms * options.StartThresholdMultiplier);

    public float EndThresholdRms =>
        Math.Max(
            options.MinStartThresholdRms * (options.EndThresholdMultiplier / options.StartThresholdMultiplier),
            NoiseFloorRms * options.EndThresholdMultiplier);

    public static float ComputeRms(ReadOnlySpan<float> frame)
    {
        if (frame.IsEmpty)
        {
            return 0f;
        }

        double sumSquares = 0;
        int finiteCount = 0;
        for (int i = 0; i < frame.Length; i++)
        {
            float sample = frame[i];
            if (float.IsFinite(sample))
            {
                sumSquares += (double)sample * sample;
                finiteCount++;
            }
        }

        return finiteCount == 0 ? 0f : (float)Math.Sqrt(sumSquares / finiteCount);
    }

    /// <summary>Evaluates a frame and adapts the noise floor when appropriate.</summary>
    public bool IsSpeechFrame(ReadOnlySpan<float> frame, bool currentlyInSpeech, double inSpeechElapsedMs = 0)
    {
        float rms = ComputeRms(frame);
        float threshold = currentlyInSpeech ? EndThresholdRms : StartThresholdRms;
        bool isSpeech = rms >= threshold;

        if (!currentlyInSpeech && !isSpeech)
        {
            float rate = rms > NoiseFloorRms ? options.NoiseFloorAttackRate : options.NoiseFloorReleaseRate;
            float updated = NoiseFloorRms + (rms - NoiseFloorRms) * rate;
            NoiseFloorRms = Math.Max(options.MinNoiseFloorRms, updated);
        }
        else if (currentlyInSpeech && inSpeechElapsedMs >= options.InSpeechNoiseFloorHoldMs && rms > NoiseFloorRms)
        {
            double frameDurationSec = (double)frame.Length / options.SampleRate;
            float factor = MathF.Pow(10f, (float)(options.InSpeechNoiseFloorRiseDbPerSec * frameDurationSec / 20.0));
            NoiseFloorRms = Math.Min(rms, NoiseFloorRms * factor);
        }

        return isSpeech;
    }

    public void Reset()
    {
        NoiseFloorRms = Math.Max(options.MinNoiseFloorRms, options.InitialNoiseFloorRms);
    }
}
