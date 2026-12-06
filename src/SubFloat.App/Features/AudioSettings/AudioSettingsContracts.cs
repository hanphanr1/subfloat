using SubFloat.Audio.Windows.Process;
using AudioSettingsModel = SubFloat.Core.Settings.AudioSettings;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>Reports OS capability for per-application WASAPI process loopback capture.</summary>
public interface IAudioCapabilityProvider
{
    ProcessLoopbackCapability GetProcessLoopbackCapability();
}

/// <summary>Launches Windows Sound or Microphone Privacy settings for actionable error recovery.</summary>
public interface ISystemSettingsLauncher
{
    bool TryOpenSoundSettings();

    bool TryOpenMicrophonePrivacySettings();
}

/// <summary>Zero-allocation RMS and peak amplitude snapshot in linear scale [0, 1].</summary>
public readonly record struct AudioLevelSample(float Rms, float Peak);

/// <summary>Typed reason why live audio level monitoring could not start or stopped unexpectedly.</summary>
public enum AudioLevelMonitorFailure
{
    None = 0,
    NoDevice,
    AccessDenied,
    NoProcessSelected,
    ElevatedProcess,
    Unsupported,
    SourceEnded,
    Generic,
}

/// <summary>
/// Event-driven, on-demand audio level monitor used while the user tests input on the Audio page.
/// Opens an audio source only while running and releases it immediately on stop or dispose.
/// </summary>
public interface IAudioLevelMonitor : IAsyncDisposable
{
    bool IsRunning { get; }

    event Action<AudioLevelSample>? SampleReceived;

    event Action<AudioLevelMonitorFailure>? MonitorFailed;

    Task<AudioLevelMonitorFailure> StartAsync(AudioSettingsModel settings, CancellationToken cancellationToken = default);

    Task StopAsync();
}

/// <summary>Pure zero-allocation DSP helpers for computing RMS, peak, and perceptual dBFS meter scale.</summary>
public static class AudioMeterMath
{
    public const double DefaultFloorDb = -60.0;
    public const float ClippingThreshold = 0.98f;

    /// <summary>Computes linear RMS and absolute peak over <paramref name="samples"/> without heap allocations.</summary>
    public static AudioLevelSample ComputeRmsAndPeak(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return default;
        }

        double sumSquares = 0.0;
        float peak = 0f;
        int validCount = 0;

        for (int i = 0; i < samples.Length; i++)
        {
            float sample = samples[i];
            if (!float.IsFinite(sample))
            {
                continue;
            }

            float abs = MathF.Abs(sample);
            if (abs > peak)
            {
                peak = abs;
            }

            sumSquares += (double)sample * sample;
            validCount++;
        }

        if (validCount == 0)
        {
            return default;
        }

        float rms = Math.Clamp((float)Math.Sqrt(sumSquares / validCount), 0f, 1f);
        float clampedPeak = Math.Clamp(peak, 0f, 1f);
        return new AudioLevelSample(rms, clampedPeak);
    }

    /// <summary>Converts linear amplitude [0, 1] to decibels full-scale, clamped to [<paramref name="floorDb"/>, 0].</summary>
    public static double LinearToDecibels(float linear, double floorDb = DefaultFloorDb)
    {
        if (!float.IsFinite(linear) || linear <= 0f)
        {
            return floorDb;
        }

        double db = 20.0 * Math.Log10(Math.Min(linear, 1.0));
        return Math.Clamp(db, floorDb, 0.0);
    }

    /// <summary>Maps linear amplitude [0, 1] onto a perceptual meter fraction [0, 1] over [<paramref name="floorDb"/>, 0 dB].</summary>
    public static double LinearToNormalized(float linear, double floorDb = DefaultFloorDb)
    {
        double db = LinearToDecibels(linear, floorDb);
        if (db <= floorDb || floorDb >= 0.0)
        {
            return 0.0;
        }

        return Math.Clamp((db - floorDb) / -floorDb, 0.0, 1.0);
    }
}
