using SubFloat.Core.Audio;

namespace SubFloat.Core.Vad;

/// <summary>Configuration for energy-based voice activity detection and speech segmentation.</summary>
public sealed record VadOptions
{
    public const int MinEndSilenceMs = 300;
    public const int MaxEndSilenceMs = 800;
    public const int MinNoiseFloorWindowMs = 200;
    public const int MaxNoiseFloorWindowMs = 10_000;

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

    /// <summary>Sliding window over which the in-speech noise floor tracks the minimum block RMS.</summary>
    public int NoiseFloorWindowMs { get; init; } = 1_200;

    /// <summary>Maximum rise of the in-speech noise floor toward the windowed minimum, in dB per second of audio.</summary>
    public float InSpeechNoiseFloorAttackDbPerSec { get; init; } = 0.8f;

    public float StartThresholdMultiplier { get; init; } = 3.0f;
    public float EndThresholdMultiplier { get; init; } = 1.8f;
    public float MinStartThresholdRms { get; init; } = 0.01f;

    public int PreRollSamples => checked((int)((long)PreRollMs * SampleRate / 1000));
    public int SpeechStartFrames => Math.Max(1, (int)Math.Ceiling((double)SpeechStartMs * SampleRate / (1000.0 * FrameSize)));
    public int EndSilenceFrames => Math.Max(1, (int)Math.Ceiling((double)EndSilenceMs * SampleRate / (1000.0 * FrameSize)));
    public long MaxSegmentSamples => (long)MaxSegmentMs * SampleRate / 1000;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(SampleRate, 8_000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SampleRate, 192_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(FrameSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(FrameSize, SampleRate);
        ArgumentOutOfRangeException.ThrowIfLessThan(PreRollMs, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PreRollMs, 2_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(SpeechStartMs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SpeechStartMs, 5_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(EndSilenceMs, MinEndSilenceMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EndSilenceMs, MaxEndSilenceMs);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSegmentMs, 1_000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxSegmentMs, 300_000);
        ThrowIfNotFiniteInRange(InitialNoiseFloorRms, 0f, 1f, nameof(InitialNoiseFloorRms));
        ThrowIfNotFiniteInRange(MinNoiseFloorRms, 0f, 1f, nameof(MinNoiseFloorRms));
        ThrowIfNotFiniteInRange(NoiseFloorAttackRate, 0f, 1f, nameof(NoiseFloorAttackRate));
        ThrowIfNotFiniteInRange(NoiseFloorReleaseRate, 0f, 1f, nameof(NoiseFloorReleaseRate));
        ArgumentOutOfRangeException.ThrowIfLessThan(NoiseFloorWindowMs, MinNoiseFloorWindowMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(NoiseFloorWindowMs, MaxNoiseFloorWindowMs);
        ThrowIfNotFiniteInInclusiveRange(InSpeechNoiseFloorAttackDbPerSec, 0.1f, 10.0f, nameof(InSpeechNoiseFloorAttackDbPerSec));
        ThrowIfNotFiniteGreaterThan(StartThresholdMultiplier, 1f, nameof(StartThresholdMultiplier));
        ThrowIfNotFiniteGreaterThan(EndThresholdMultiplier, 1f, nameof(EndThresholdMultiplier));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EndThresholdMultiplier, StartThresholdMultiplier);
        ThrowIfNotFiniteInRange(MinStartThresholdRms, 0f, 1f, nameof(MinStartThresholdRms));
    }

    private static void ThrowIfNotFiniteInRange(float value, float minExclusive, float maxInclusive, string paramName)
    {
        if (!float.IsFinite(value) || value <= minExclusive || value > maxInclusive)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"Value must be finite and in ({minExclusive}, {maxInclusive}].");
        }
    }

    private static void ThrowIfNotFiniteInInclusiveRange(float value, float minInclusive, float maxInclusive, string paramName)
    {
        if (!float.IsFinite(value) || value < minInclusive || value > maxInclusive)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"Value must be finite and in [{minInclusive}, {maxInclusive}].");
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
