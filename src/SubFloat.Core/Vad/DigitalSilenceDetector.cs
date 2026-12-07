using SubFloat.Core.Audio;

namespace SubFloat.Core.Vad;

/// <summary>What one frame changed in a <see cref="DigitalSilenceDetector"/>.</summary>
public enum DigitalSilenceTransition
{
    /// <summary>The state did not change.</summary>
    None,

    /// <summary>The input has stayed below the threshold for the hold time: stop decoding.</summary>
    Entered,

    /// <summary>The first frame above the threshold after silence: read the pre-roll, then decode this frame.</summary>
    Resumed,
}

/// <summary>
/// A CPU guard for continuous recognition, not a voice detector: it reports silence only when the input stays below a
/// very low level (digital silence, a paused player) for a hold time, and resumes on the first frame above that level.
/// Music, noise and speech never count as silence, so it never withholds audio a recognizer could caption.
/// </summary>
/// <remarks>
/// The detector starts silent, so a run that never hears anything decodes nothing. While silent it keeps the last
/// <see cref="PreRollSamples"/> samples in a ring; on resume the caller drains them (<see cref="DrainPreRoll"/>) before
/// the loud frame so an onset just under the threshold is not lost. Single owner, not thread-safe. Memory is the
/// pre-roll ring, allocated once; <see cref="Process"/> never allocates.
/// </remarks>
public sealed class DigitalSilenceDetector
{
    /// <summary>About -70 dBFS: far below any music bed or room noise a capture produces.</summary>
    public const float DefaultThresholdRms = 3e-4f;

    /// <summary>Two seconds of 16 kHz audio below the threshold count as silence.</summary>
    public const int DefaultHoldSamples = 2 * AudioFormat.CaptionSampleRate;

    /// <summary>320 ms of 16 kHz audio kept while silent.</summary>
    public const int DefaultPreRollSamples = AudioFormat.CaptionSampleRate * 320 / 1_000;

    private readonly float threshold;
    private readonly long holdSamples;
    private readonly RingBuffer<float> preRoll;
    private long quietSamples;

    public DigitalSilenceDetector(
        float thresholdRms = DefaultThresholdRms, int holdSamples = DefaultHoldSamples, int preRollSamples = DefaultPreRollSamples)
    {
        if (!float.IsFinite(thresholdRms) || thresholdRms <= 0f || thresholdRms >= 1f)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholdRms), thresholdRms, "The threshold must be in (0, 1).");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(holdSamples);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(preRollSamples);
        threshold = thresholdRms;
        this.holdSamples = holdSamples;
        preRoll = new RingBuffer<float>(preRollSamples);
    }

    /// <summary>Whether the input is currently treated as silence (true before the first audible frame).</summary>
    public bool IsSilent { get; private set; } = true;

    /// <summary>Capacity of the pre-roll ring, in samples.</summary>
    public int PreRollSamples => preRoll.Capacity;

    /// <summary>Samples waiting in the pre-roll ring.</summary>
    public int PreRollCount => preRoll.Count;

    /// <summary>Classifies one frame and updates the state.</summary>
    public DigitalSilenceTransition Process(ReadOnlySpan<float> frame)
    {
        if (frame.IsEmpty)
        {
            return DigitalSilenceTransition.None;
        }

        if (EnergyVad.ComputeRms(frame) < threshold)
        {
            quietSamples += frame.Length;
            if (IsSilent)
            {
                preRoll.Write(frame);
                return DigitalSilenceTransition.None;
            }

            if (quietSamples < holdSamples)
            {
                return DigitalSilenceTransition.None;
            }

            IsSilent = true;
            preRoll.Write(frame);
            return DigitalSilenceTransition.Entered;
        }

        quietSamples = 0;
        if (!IsSilent)
        {
            return DigitalSilenceTransition.None;
        }

        IsSilent = false;
        return DigitalSilenceTransition.Resumed;
    }

    /// <summary>Moves the pre-roll into <paramref name="destination"/>, oldest first; returns the samples written.</summary>
    public int DrainPreRoll(Span<float> destination) => preRoll.Read(destination);

    /// <summary>Forgets the pre-roll and the quiet streak; the next audible frame resumes from silence.</summary>
    public void Reset()
    {
        Span<float> discard = stackalloc float[256];
        while (preRoll.Count > 0)
        {
            preRoll.Read(discard);
        }

        quietSamples = 0;
        IsSilent = true;
    }
}
