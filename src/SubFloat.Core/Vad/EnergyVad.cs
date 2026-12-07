namespace SubFloat.Core.Vad;

/// <summary>Per-frame RMS energy detector with adaptive noise floor and start/end hysteresis.</summary>
/// <remarks>
/// <para>
/// Frame energy is averaged into short blocks of about <see cref="NoiseFloorBlockMs"/> ms, and both states follow the
/// minimum block RMS over the last <see cref="VadOptions.NoiseFloorWindowMs"/> ms (the background between syllables),
/// not the mean, so speech or a beat over a music bed does not lift the floor above the bed.
/// </para>
/// <para>
/// Idle (not in speech): non-speech frames move the floor toward that minimum (toward the frame RMS until the window
/// has filled) with <see cref="VadOptions.NoiseFloorAttackRate"/> (up) or <see cref="VadOptions.NoiseFloorReleaseRate"/>
/// (down).
/// </para>
/// <para>
/// In speech: a lower minimum releases the floor with <see cref="VadOptions.NoiseFloorReleaseRate"/>; a higher minimum
/// raises it by at most <see cref="VadOptions.InSpeechNoiseFloorAttackDbPerSec"/>, never above the minimum and never
/// above the quietest second of the last <see cref="LongWindowSeconds"/> seconds. Speech has frequent short dips
/// (syllable gaps), so its windowed minimum stays near the background and long continuous speech is not cut, while a
/// stationary noise step lifts the minimum and the segment ends once the floor catches up.
/// </para>
/// <para>Memory is fixed at construction; <see cref="IsSpeechFrame"/> does not allocate.</para>
/// </remarks>
public sealed class EnergyVad
{
    /// <summary>Length of the energy blocks fed into the sliding minimum (local smoothing).</summary>
    public const int NoiseFloorBlockMs = 40;

    /// <summary>The in-speech floor never rises above the quietest second of this many seconds.</summary>
    public const int LongWindowSeconds = 10;

    private readonly VadOptions options;
    private readonly int blockFrames;
    private readonly int blocksPerSecond;
    private readonly float[] blockRmsWindow;
    private readonly float[] secondMinima = new float[LongWindowSeconds];
    private int windowHead;
    private int windowCount;
    private float windowMin;
    private double blockSumSquares;
    private long blockSampleCount;
    private int blockFrameCount;
    private int secondHead;
    private int secondCount;
    private int secondBlocks;
    private float secondMin;

    public EnergyVad(VadOptions? options = null)
    {
        this.options = options ?? new VadOptions();
        this.options.Validate();

        double frameMs = this.options.FrameSize * 1000.0 / this.options.SampleRate;
        blockFrames = Math.Max(1, (int)Math.Round(NoiseFloorBlockMs / frameMs));
        double blockMs = blockFrames * frameMs;
        blocksPerSecond = Math.Max(1, (int)Math.Round(1000.0 / blockMs));
        blockRmsWindow = new float[Math.Max(1, (int)Math.Ceiling(this.options.NoiseFloorWindowMs / blockMs))];
        Reset();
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
        double sumSquares = SumFiniteSquares(frame, out int finiteCount);
        return finiteCount == 0 ? 0f : (float)Math.Sqrt(sumSquares / finiteCount);
    }

    /// <summary>Evaluates a frame and adapts the noise floor when appropriate.</summary>
    public bool IsSpeechFrame(ReadOnlySpan<float> frame, bool currentlyInSpeech)
    {
        double sumSquares = SumFiniteSquares(frame, out int finiteCount);
        float rms = finiteCount == 0 ? 0f : (float)Math.Sqrt(sumSquares / finiteCount);
        AccumulateBlock(sumSquares, finiteCount);

        float threshold = currentlyInSpeech ? EndThresholdRms : StartThresholdRms;
        bool isSpeech = rms >= threshold;

        bool windowFull = windowCount == blockRmsWindow.Length;
        if (!currentlyInSpeech)
        {
            if (!isSpeech)
            {
                float target = windowFull ? windowMin : rms;
                float rate = target > NoiseFloorRms ? options.NoiseFloorAttackRate : options.NoiseFloorReleaseRate;
                SetNoiseFloor(NoiseFloorRms + ((target - NoiseFloorRms) * rate));
            }
        }
        else if (windowFull)
        {
            if (windowMin < NoiseFloorRms)
            {
                SetNoiseFloor(NoiseFloorRms + ((windowMin - NoiseFloorRms) * options.NoiseFloorReleaseRate));
            }
            else if (windowMin > NoiseFloorRms)
            {
                double frameDurationSec = (double)frame.Length / options.SampleRate;
                double factor = Math.Pow(10.0, options.InSpeechNoiseFloorAttackDbPerSec * frameDurationSec / 20.0);
                float raised = Math.Min(windowMin, (float)(NoiseFloorRms * factor));
                SetNoiseFloor(Math.Max(NoiseFloorRms, Math.Min(raised, LongWindowMin())));
            }
        }

        return isSpeech;
    }

    /// <summary>The quietest block of the last <see cref="LongWindowSeconds"/> seconds (the current one included).</summary>
    private float LongWindowMin()
    {
        float min = secondBlocks > 0 ? secondMin : float.MaxValue;
        for (int i = 0; i < secondCount; i++)
        {
            min = Math.Min(min, secondMinima[i]);
        }

        return min;
    }

    public void Reset()
    {
        NoiseFloorRms = Math.Max(options.MinNoiseFloorRms, options.InitialNoiseFloorRms);
        Array.Clear(blockRmsWindow);
        windowHead = 0;
        windowCount = 0;
        windowMin = 0f;
        blockSumSquares = 0;
        blockSampleCount = 0;
        blockFrameCount = 0;
        Array.Clear(secondMinima);
        secondHead = 0;
        secondCount = 0;
        secondBlocks = 0;
        secondMin = float.MaxValue;
    }

    private static double SumFiniteSquares(ReadOnlySpan<float> frame, out int finiteCount)
    {
        double sumSquares = 0;
        finiteCount = 0;
        for (int i = 0; i < frame.Length; i++)
        {
            float sample = frame[i];
            if (float.IsFinite(sample))
            {
                sumSquares += (double)sample * sample;
                finiteCount++;
            }
        }

        return sumSquares;
    }

    private void SetNoiseFloor(float value) => NoiseFloorRms = Math.Max(options.MinNoiseFloorRms, value);

    private void AccumulateBlock(double sumSquares, int sampleCount)
    {
        blockSumSquares += sumSquares;
        blockSampleCount += sampleCount;
        if (++blockFrameCount < blockFrames)
        {
            return;
        }

        float blockRms = blockSampleCount == 0 ? 0f : (float)Math.Sqrt(blockSumSquares / blockSampleCount);
        blockSumSquares = 0;
        blockSampleCount = 0;
        blockFrameCount = 0;

        blockRmsWindow[windowHead] = blockRms;
        windowHead = (windowHead + 1) % blockRmsWindow.Length;
        if (windowCount < blockRmsWindow.Length)
        {
            windowCount++;
        }

        float min = float.MaxValue;
        for (int i = 0; i < windowCount; i++)
        {
            min = Math.Min(min, blockRmsWindow[i]);
        }

        windowMin = min;

        secondMin = Math.Min(secondMin, blockRms);
        if (++secondBlocks == blocksPerSecond)
        {
            secondMinima[secondHead] = secondMin;
            secondHead = (secondHead + 1) % secondMinima.Length;
            secondCount = Math.Min(secondCount + 1, secondMinima.Length);
            secondBlocks = 0;
            secondMin = float.MaxValue;
        }
    }
}
