using SubFloat.Core.Audio;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// Maps 16 kHz audio window lengths to Whisper encoder context steps (<c>audio_ctx</c>).
/// Full Whisper encoder context is 1,500 steps (30 s at 50 steps/s, or 320 samples/step).
/// </summary>
public static class WhisperAudioContext
{
    /// <summary>Full 30-second Whisper encoder context in steps.</summary>
    public const int MaxSteps = 1_500;

    /// <summary>Samples per Whisper encoder step at 16 kHz (20 ms = 320 samples).</summary>
    public const int SamplesPerEncoderStep = AudioFormat.CaptionSampleRate / 50;

    /// <summary>Conservative lower bound on scaled <c>audio_ctx</c> to avoid encoder edge artefacts.</summary>
    public const int DefaultMinSteps = 64;

    /// <summary>Default trailing encoder padding steps added when auto-scaling short windows.</summary>
    public const int DefaultPaddingSteps = 64;

    /// <summary>
    /// Computes an encoder context size for <paramref name="sampleCount"/> 16 kHz samples,
    /// adding <paramref name="paddingSteps"/> and clamping to [<paramref name="minSteps"/>, <see cref="MaxSteps"/>].
    /// </summary>
    public static int Compute(
        int sampleCount,
        int minSteps = DefaultMinSteps,
        int paddingSteps = DefaultPaddingSteps)
    {
        int safeMin = Math.Clamp(minSteps, 1, MaxSteps);
        int safePadding = Math.Clamp(paddingSteps, 0, MaxSteps);

        if (sampleCount <= 0)
        {
            return safeMin;
        }

        long rawSteps = ((long)sampleCount + SamplesPerEncoderStep - 1) / SamplesPerEncoderStep;
        long withPadding = rawSteps + safePadding;
        if (withPadding >= MaxSteps)
        {
            return MaxSteps;
        }

        return (int)Math.Max(safeMin, withPadding);
    }

    /// <summary>
    /// Normalises a caller-supplied <c>audio_ctx</c> override.
    /// Returns <see langword="null"/> when full default context should be used.
    /// </summary>
    public static int? NormalizeOverride(int? requestedSteps, int minSteps = DefaultMinSteps)
    {
        if (requestedSteps is not { } requested || requested <= 0 || requested >= MaxSteps)
        {
            return null;
        }

        int safeMin = Math.Clamp(minSteps, 1, MaxSteps - 1);
        return Math.Clamp(requested, safeMin, MaxSteps - 1);
    }
}
