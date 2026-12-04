namespace SubFloat.Core.Tests.Audio;

internal static class TestSignals
{
    public static float[] Sine(int sampleRate, int length, double frequency, float amplitude = 1)
    {
        float[] signal = Silence(length);
        for (int i = 0; i < signal.Length; i++)
        {
            signal[i] = amplitude * (float)Math.Sin(Math.Tau * frequency * i / sampleRate);
        }

        return signal;
    }

    public static float[] Noise(int length, int seed = 42)
    {
        var random = new Random(seed);
        float[] signal = Silence(length);
        for (int i = 0; i < signal.Length; i++)
        {
            signal[i] = 2 * random.NextSingle() - 1;
        }

        return signal;
    }

    public static float[] Silence(int length) => new float[length];

    public static float[] Sweep(int sampleRate, int length, double startHz, double endHz)
    {
        float[] signal = Silence(length);
        for (int i = 0; i < signal.Length; i++)
        {
            double frequency = startHz + (endHz - startHz) * i / (2.0 * length);
            signal[i] = (float)Math.Sin(Math.Tau * frequency * i / sampleRate);
        }

        return signal;
    }
}
