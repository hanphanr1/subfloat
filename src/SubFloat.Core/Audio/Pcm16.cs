namespace SubFloat.Core.Audio;

public static class Pcm16
{
    public static float ToFloat(short sample) => sample / 32768f;

    /// <summary>Rounds to the nearest PCM16 value, saturating out-of-range values and mapping NaN to zero.</summary>
    public static short FromFloat(float sample)
    {
        if (float.IsNaN(sample))
        {
            return 0;
        }

        return (short)Math.Clamp(MathF.Round(sample * 32768f), short.MinValue, short.MaxValue);
    }
}
