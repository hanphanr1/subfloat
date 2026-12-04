using SubFloat.Core.Audio;

namespace SubFloat.Core.Vad;

/// <summary>Configuration for energy-based voice activity detection and speech segmentation.</summary>
public sealed record VadOptions
{
    public int SampleRate { get; init; } = AudioFormat.CaptionSampleRate;
    public int FrameSize { get; init; } = AudioFormat.CaptionFrameSize;
    public int PreRollMs { get; init; } = 200;
    public int SpeechStartMs { get; init; } = 60;
    public int EndSilenceMs { get; init; } = 500;
    public int MaxSegmentMs { get; init; } = 30_000;
    public float InitialNoiseFloorRms { get; init; } = 0.002f;
    public float MinNoiseFloorRms { get; init; } = 1e-4f;
    public float NoiseFloorAttackRate { get; init; } = 0.02f;
    public float NoiseFloorReleaseRate { get; init; } = 0.05f;
    public float StartThresholdMultiplier { get; init; } = 3.0f;
    public float EndThresholdMultiplier { get; init; } = 1.8f;
    public float MinStartThresholdRms { get; init; } = 0.01f;

    public int PreRollSamples => checked((int)((long)PreRollMs * SampleRate / 1000));
    public int SpeechStartFrames => Math.Max(1, (int)Math.Ceiling((double)SpeechStartMs * SampleRate / (1000.0 * FrameSize)));
    public int EndSilenceFrames => Math.Max(1, (int)Math.Ceiling((double)EndSilenceMs * SampleRate / (1000.0 * FrameSize)));
    public long MaxSegmentSamples => (long)MaxSegmentMs * SampleRate / 1000;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(FrameSize);
        ArgumentOutOfRangeException.ThrowIfNegative(PreRollMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SpeechStartMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(EndSilenceMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSegmentMs);
        ThrowIfNotFinitePositive(InitialNoiseFloorRms, nameof(InitialNoiseFloorRms));
        ThrowIfNotFinitePositive(MinNoiseFloorRms, nameof(MinNoiseFloorRms));
        ThrowIfNotFiniteInRange(NoiseFloorAttackRate, 0f, 1f, nameof(NoiseFloorAttackRate));
        ThrowIfNotFiniteInRange(NoiseFloorReleaseRate, 0f, 1f, nameof(NoiseFloorReleaseRate));
        ThrowIfNotFiniteGreaterThan(StartThresholdMultiplier, 1f, nameof(StartThresholdMultiplier));
        ThrowIfNotFiniteGreaterThan(EndThresholdMultiplier, 1f, nameof(EndThresholdMultiplier));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EndThresholdMultiplier, StartThresholdMultiplier);
        ThrowIfNotFinitePositive(MinStartThresholdRms, nameof(MinStartThresholdRms));
    }

    private static void ThrowIfNotFinitePositive(float value, string paramName)
    {
        if (!float.IsFinite(value) || value <= 0f)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be finite and greater than zero.");
        }
    }

    private static void ThrowIfNotFiniteInRange(float value, float minExclusive, float maxInclusive, string paramName)
    {
        if (!float.IsFinite(value) || value <= minExclusive || value > maxInclusive)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"Value must be finite and in ({minExclusive}, {maxInclusive}].");
        }
    }

    private static void ThrowIfNotFiniteGreaterThan(float value, float minExclusive, string paramName)
    {
        if (!float.IsFinite(value) || value <= minExclusive)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"Value must be finite and greater than {minExclusive}.");
        }
    }
}
