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

    public int FrameDurationMs => FrameSize * 1000 / SampleRate;
    public int PreRollSamples => PreRollMs * SampleRate / 1000;
    public int SpeechStartFrames => Math.Max(1, (int)Math.Ceiling((double)SpeechStartMs / FrameDurationMs));
    public int EndSilenceFrames => Math.Max(1, (int)Math.Ceiling((double)EndSilenceMs / FrameDurationMs));
    public int MaxSegmentSamples => MaxSegmentMs * SampleRate / 1000;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(FrameSize);
        ArgumentOutOfRangeException.ThrowIfNegative(PreRollMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SpeechStartMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(EndSilenceMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSegmentMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(InitialNoiseFloorRms);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MinNoiseFloorRms);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(NoiseFloorAttackRate, 0f);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(NoiseFloorAttackRate, 1f);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(NoiseFloorReleaseRate, 0f);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(NoiseFloorReleaseRate, 1f);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(StartThresholdMultiplier, 1f);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(EndThresholdMultiplier, 1f);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EndThresholdMultiplier, StartThresholdMultiplier);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MinStartThresholdRms);
    }
}
