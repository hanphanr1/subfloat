namespace SubFloat.Audio.Windows;

/// <summary>Lifecycle and device state of a Windows WASAPI audio source.</summary>
public enum WindowsAudioSourceState
{
    /// <summary>Created or stopped; no capture client or timer is active.</summary>
    Idle,

    /// <summary>Actively capturing from a Windows audio endpoint.</summary>
    Running,

    /// <summary>Draining the previous endpoint and opening the new default endpoint.</summary>
    SwitchingDevice,

    /// <summary>No active endpoint is available, or the active endpoint was removed.</summary>
    NoDevice,

    /// <summary>Endpoint access was denied by Windows privacy or device permissions.</summary>
    AccessDenied,

    /// <summary>An unexpected device or format error stopped capture.</summary>
    Error,

    /// <summary>Disposed; cannot be started again.</summary>
    Disposed,
}

/// <summary>Event kind for <see cref="CaptureDiagnosticsEvent"/>.</summary>
public enum CaptureDiagnosticsKind
{
    /// <summary>Initial WASAPI capture session opened.</summary>
    SessionOpened,

    /// <summary>Capture switched to a different default endpoint.</summary>
    DeviceSwitched,

    /// <summary>Event-sync loopback switched to polling sync after sustained discontinuities.</summary>
    PollingFallbackActivated,

    /// <summary>Reopening in polling sync failed; capture recovered cleanly on event-sync mode.</summary>
    PollingFallbackFailed,

    /// <summary>Capture session ended (stopped, cancelled, or failed).</summary>
    SessionStopped,
}

/// <summary>
/// Privacy-safe capture format and health snapshot emitted on session lifecycle transitions
/// (never carries device names or endpoint IDs).
/// </summary>
public readonly record struct CaptureDiagnosticsEvent(
    CaptureDiagnosticsKind Kind,
    CaptureWaveFormat? RawFormat,
    long DroppedPackets,
    long SynthesizedSilenceFrames,
    long DiscontinuityPackets,
    int DeviceSwitchCount,
    bool UsingPollingFallback,
    long DiscontinuityGapMs = 0,
    long MaxDiscontinuityGapMs = 0)
{
    /// <summary>Formats the raw capture format as numbers/enum only (e.g. <c>48000 Hz, 2 ch, mask 0x3, IeeeFloat32</c>).</summary>
    public string FormatRawSummary() => RawFormat is null
        ? "unknown"
        : $"{RawFormat.SampleRate} Hz, {RawFormat.Channels} ch, mask 0x{RawFormat.AudioFormat.ChannelMask:x}, {RawFormat.Encoding}";
}

/// <summary>
/// Configuration and memory/timing bounds for <see cref="LoopbackAudioSource"/> and
/// <see cref="MicrophoneAudioSource"/>.
/// </summary>
public sealed record WindowsAudioSourceOptions
{
    /// <summary>
    /// Maximum number of raw capture chunks buffered in the drop-oldest handoff channel between the
    /// WASAPI capture callback and the resampling loop. Each chunk is bounded to at most 32 KiB
    /// (~40 ms at 48 kHz stereo float32 = 15 KiB; default 50 chunks ≈ 2 s, ≤ 1.66 MiB worst case).
    /// </summary>
    public int PacketQueueCapacity { get; init; } = 50;

    /// <summary>
    /// When <see langword="true"/>, synthesises 16 kHz mono silence frames from the injected clock whenever
    /// capture packets pause past <see cref="SilenceThreshold"/> (required for WASAPI loopback, which emits
    /// no packets during silence).
    /// </summary>
    public bool SynthesizeSilence { get; init; } = true;

    /// <summary>
    /// Minimum quiet gap before clock-driven silence frames are emitted. Default 250 ms sits comfortably above
    /// NAudio's 100 ms loopback buffer plus scheduler/Bluetooth delivery jitter so continuous playback never
    /// triggers spurious silence, while still injecting silence well within speech endpointing latency.
    /// </summary>
    public TimeSpan SilenceThreshold { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Period of the silence synthesis timer while capturing. Default 20 ms matches one caption frame.</summary>
    public TimeSpan SilenceTickInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Upper bound on silence synthesised for a single clock jump (for example after system sleep/wake),
    /// preventing CPU spin on large monotonic jumps.
    /// </summary>
    public TimeSpan MaxGapSynthesis { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum consecutive device-switch retries without receiving audio (or transient switch-open retries)
    /// before reporting device removal, bounding recovery work on flapping or initialising endpoints.
    /// </summary>
    public int MaxConsecutiveSwitchRetries { get; init; } = 3;

    /// <summary>
    /// Backoff delay between transient endpoint-open retries during a default-device switch or fallback
    /// (for example while a Bluetooth profile transition completes). Default 250 ms.
    /// </summary>
    public TimeSpan SwitchRetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Maximum time <see cref="WindowsAudioSourceBase.DisposeAsync"/> waits for an active capture client's
    /// teardown thread to exit before returning cleanly, preventing a wedged driver from freezing shutdown.
    /// Default 2 seconds.
    /// </summary>
    public TimeSpan DisposeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(PacketQueueCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PacketQueueCapacity, 500);
        if (SilenceThreshold < TimeSpan.Zero || SilenceThreshold > TimeSpan.FromSeconds(10))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SilenceThreshold),
                SilenceThreshold,
                "SilenceThreshold must be between 0 and 10 seconds.");
        }

        if (SilenceTickInterval <= TimeSpan.Zero || SilenceTickInterval > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SilenceTickInterval),
                SilenceTickInterval,
                "SilenceTickInterval must be positive and at most 1 second.");
        }

        if (MaxGapSynthesis <= TimeSpan.Zero || MaxGapSynthesis > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxGapSynthesis),
                MaxGapSynthesis,
                "MaxGapSynthesis must be positive and at most 1 minute.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConsecutiveSwitchRetries, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxConsecutiveSwitchRetries, 16);

        if (SwitchRetryDelay < TimeSpan.Zero || SwitchRetryDelay > TimeSpan.FromSeconds(5))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SwitchRetryDelay),
                SwitchRetryDelay,
                "SwitchRetryDelay must be between 0 and 5 seconds.");
        }

        if (DisposeTimeout <= TimeSpan.Zero || DisposeTimeout > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(
                nameof(DisposeTimeout),
                DisposeTimeout,
                "DisposeTimeout must be positive and at most 30 seconds.");
        }
    }
}
