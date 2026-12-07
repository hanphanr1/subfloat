using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SubFloat.Audio.Windows;
using SubFloat.Core.Audio;

namespace SubFloat.App.Tests.Audio;

/// <summary>
/// Deterministic manual <see cref="TimeProvider"/> for Windows audio tests; timers fire synchronously
/// inside <see cref="Advance"/> and timestamps advance on the exact same clock.
/// </summary>
internal sealed class ManualAudioClock : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<ManualTimer> timers = [];
    private DateTimeOffset now = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
    private readonly long origin;

    public ManualAudioClock() => origin = now.Ticks;

    public int ActiveTimers
    {
        get
        {
            lock (gate)
            {
                return timers.Count(static timer => timer.DueAt is not null);
            }
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate)
        {
            return now;
        }
    }

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return now.Ticks - origin;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (gate)
        {
            timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Duration cannot be negative.");
        }
        DateTimeOffset target;
        lock (gate)
        {
            target = now + duration;
        }

        while (true)
        {
            ManualTimer? next;
            lock (gate)
            {
                next = timers.Where(timer => timer.DueAt <= target).MinBy(timer => timer.DueAt);
                if (next is null)
                {
                    now = target;
                    return;
                }

                now = next.DueAt!.Value;
                next.DueAt = next.Period == Timeout.InfiniteTimeSpan ? null : now + next.Period;
            }

            next.Fire();
        }
    }

    public void AdvanceMs(int milliseconds) => Advance(TimeSpan.FromMilliseconds(milliseconds));

    /// <summary>
    /// Simulates a monotonic clock jump (such as OS sleep/wake): jumps <see cref="GetUtcNow"/> forward
    /// in one step and fires each due timer once.
    /// </summary>
    public void Jump(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Duration cannot be negative.");
        }

        List<ManualTimer> due = [];
        lock (gate)
        {
            now += duration;
            foreach (ManualTimer timer in timers)
            {
                if (timer.DueAt <= now)
                {
                    due.Add(timer);
                    timer.DueAt = timer.Period == Timeout.InfiniteTimeSpan ? null : now + timer.Period;
                }
            }
        }

        foreach (ManualTimer timer in due)
        {
            timer.Fire();
        }
    }

    private sealed class ManualTimer(ManualAudioClock owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; set; }

        public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime;
                Period = period;
            }

            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner.gate)
            {
                DueAt = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Fake capture client allowing synchronous packet pushes, error injection, and disposal checks.</summary>
internal sealed class FakeCaptureClient(
    string deviceId,
    CaptureWaveFormat format,
    bool usePollingSync = false,
    bool usesConvertedFormat = false) : IAudioCaptureClient, IFormatConversionAwareCaptureClient
{
    private readonly TaskCompletionSource startedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int startCalls;
    private int stopCalls;
    private int disposeCalls;

    public string DeviceId { get; } = deviceId;

    public CaptureWaveFormat Format { get; } = format;

    public bool UsePollingSync { get; } = usePollingSync;

    public bool UsesConvertedFormat { get; } = usesConvertedFormat;

    public event AudioPacketHandler? DataAvailable;

    public event Action<Exception?>? CaptureStopped;

    public bool IsStarted => Volatile.Read(ref startCalls) > 0 && Volatile.Read(ref stopCalls) == 0 && !IsDisposed;

    public int StartCalls => Volatile.Read(ref startCalls);

    public int StopCalls => Volatile.Read(ref stopCalls);

    public int DisposeCalls => Volatile.Read(ref disposeCalls);

    public bool IsDisposed => Volatile.Read(ref disposeCalls) > 0;

    public Exception? StartException { get; set; }

    public ManualResetEventSlim? DisposeBlocker { get; set; }

    public Task Started => startedSignal.Task;

    public void StartCapture()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        Interlocked.Increment(ref startCalls);
        if (StartException is { } failure)
        {
            throw failure;
        }

        startedSignal.TrySetResult();
    }

    public void StopCapture()
    {
        Interlocked.Increment(ref stopCalls);
    }

    public void Push(ReadOnlySpan<byte> data, bool isSilent = false)
    {
        DataAvailable?.Invoke(data, isSilent ? AudioPacketFlags.Silent : AudioPacketFlags.None, 0);
    }

    public void Push(ReadOnlySpan<byte> data, AudioPacketFlags flags, long captureTimestampTicks = 0)
    {
        DataAvailable?.Invoke(data, flags, captureTimestampTicks);
    }

    public void RaiseStopped(Exception? exception = null)
    {
        CaptureStopped?.Invoke(exception);
    }

    public void Dispose()
    {
        DisposeBlocker?.Wait();
        Interlocked.Increment(ref disposeCalls);
    }
}

/// <summary>Fake Windows Core Audio endpoint notification client for deterministic event testing.</summary>
internal sealed class FakeDeviceNotificationSource : IAudioDeviceNotificationSource
{
    private int disposeCalls;

    public event Action<AudioDeviceFlow, string?>? DefaultDeviceChanged;

    public event Action<string>? DeviceRemoved;

    public event Action<string, bool>? DeviceAvailabilityChanged;

    public int DisposeCalls => Volatile.Read(ref disposeCalls);

    public bool IsDisposed => Volatile.Read(ref disposeCalls) > 0;

    public void RaiseDefaultDeviceChanged(AudioDeviceFlow flow, string? deviceId) =>
        DefaultDeviceChanged?.Invoke(flow, deviceId);

    public void RaiseDeviceRemoved(string deviceId) =>
        DeviceRemoved?.Invoke(deviceId);

    public void RaiseDeviceAvailabilityChanged(string deviceId, bool isActive) =>
        DeviceAvailabilityChanged?.Invoke(deviceId, isActive);

    public void Dispose() => Interlocked.Increment(ref disposeCalls);
}

/// <summary>Controllable in-memory capture backend modeling endpoints, defaults, errors, and COM disposal.</summary>
internal sealed class FakeCaptureBackend : IAudioCaptureBackend, IPollingFallbackCaptureBackend, INativeFormatFallbackCaptureBackend
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, FakeEndpoint> endpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FakeCaptureClient> createdClients = [];
    private readonly List<FakeDeviceNotificationSource> createdNotifications = [];
    private readonly Queue<Exception> transientOpenFailures = new();
    private readonly List<SynchronizationContext?> observedOpenContexts = [];
    private readonly List<SynchronizationContext?> observedNotificationContexts = [];
    private string? defaultRenderId;
    private string? defaultCaptureId;
    private int pollingOpenCalls;
    private int nativeFallbackOpenCalls;

    public int PollingOpenCalls => Volatile.Read(ref pollingOpenCalls);

    public int NativeFallbackOpenCalls => Volatile.Read(ref nativeFallbackOpenCalls);

    public Exception? PollingOpenException { get; set; }

    public Exception? OpenException { get; set; }

    public Action<string?>? OnOpening { get; set; }

    public IReadOnlyList<SynchronizationContext?> ObservedOpenContexts
    {
        get
        {
            lock (gate)
            {
                return [.. observedOpenContexts];
            }
        }
    }

    public IReadOnlyList<SynchronizationContext?> ObservedNotificationContexts
    {
        get
        {
            lock (gate)
            {
                return [.. observedNotificationContexts];
            }
        }
    }

    public void EnqueueOpenFailure(Exception failure)
    {
        lock (gate)
        {
            transientOpenFailures.Enqueue(failure);
        }
    }

    public FakeDeviceNotificationSource? LatestNotificationSource
    {
        get
        {
            lock (gate)
            {
                return createdNotifications.Count > 0 ? createdNotifications[^1] : null;
            }
        }
    }

    public IReadOnlyList<FakeCaptureClient> CreatedClients
    {
        get
        {
            lock (gate)
            {
                return [.. createdClients];
            }
        }
    }

    public IReadOnlyList<FakeDeviceNotificationSource> CreatedNotificationSources
    {
        get
        {
            lock (gate)
            {
                return [.. createdNotifications];
            }
        }
    }

    public FakeCaptureClient? LatestClient
    {
        get
        {
            lock (gate)
            {
                return createdClients.Count > 0 ? createdClients[^1] : null;
            }
        }
    }

    public void AddEndpoint(
        string id,
        string name,
        AudioDeviceFlow flow,
        CaptureWaveFormat format,
        bool isDefault = false,
        Exception? startException = null,
        CaptureWaveFormat? convertedFormat = null,
        Exception? convertedStartException = null)
    {
        lock (gate)
        {
            endpoints[id] = new FakeEndpoint(id, name, flow, format, startException, convertedFormat, convertedStartException);
            if (isDefault || (flow == AudioDeviceFlow.Render && defaultRenderId is null)
                || (flow == AudioDeviceFlow.Capture && defaultCaptureId is null))
            {
                if (flow == AudioDeviceFlow.Render)
                {
                    defaultRenderId = id;
                }
                else
                {
                    defaultCaptureId = id;
                }
            }
        }
    }

    public void SetDefault(AudioDeviceFlow flow, string? deviceId)
    {
        lock (gate)
        {
            if (flow == AudioDeviceFlow.Render)
            {
                defaultRenderId = deviceId;
            }
            else
            {
                defaultCaptureId = deviceId;
            }
        }
    }

    public void RemoveEndpoint(string deviceId)
    {
        lock (gate)
        {
            endpoints.Remove(deviceId);
            if (string.Equals(defaultRenderId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                defaultRenderId = null;
            }

            if (string.Equals(defaultCaptureId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                defaultCaptureId = null;
            }
        }
    }

    public IReadOnlyList<AudioDeviceInfo> EnumerateDevices(AudioDeviceFlow flow)
    {
        lock (gate)
        {
            string? defaultId = flow == AudioDeviceFlow.Render ? defaultRenderId : defaultCaptureId;
            return endpoints.Values
                .Where(e => e.Flow == flow)
                .Select(e => new AudioDeviceInfo(
                    e.Id,
                    e.Name,
                    e.Flow,
                    string.Equals(e.Id, defaultId, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
    }

    public AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow)
    {
        lock (gate)
        {
            string? defaultId = flow == AudioDeviceFlow.Render ? defaultRenderId : defaultCaptureId;
            if (defaultId is null || !endpoints.TryGetValue(defaultId, out var endpoint) || endpoint.Flow != flow)
            {
                return null;
            }

            return new AudioDeviceInfo(endpoint.Id, endpoint.Name, endpoint.Flow, IsDefault: true);
        }
    }

    public AudioDeviceInfo? GetDevice(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (gate)
        {
            if (!endpoints.TryGetValue(deviceId, out var endpoint))
            {
                return null;
            }

            string? defaultId = endpoint.Flow == AudioDeviceFlow.Render ? defaultRenderId : defaultCaptureId;
            return new AudioDeviceInfo(
                endpoint.Id,
                endpoint.Name,
                endpoint.Flow,
                string.Equals(endpoint.Id, defaultId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IAudioCaptureClient OpenLoopback(string? deviceId = null) =>
        Open(AudioDeviceFlow.Render, deviceId, usePollingSync: false, allowFormatConversion: true);

    public IAudioCaptureClient OpenLoopbackPolling(string? deviceId = null)
    {
        Interlocked.Increment(ref pollingOpenCalls);
        if (PollingOpenException is { } failure)
        {
            throw WindowsAudioErrorMapper.Map(failure, "Open polling test endpoint");
        }

        return Open(AudioDeviceFlow.Render, deviceId, usePollingSync: true, allowFormatConversion: true);
    }

    public IAudioCaptureClient OpenLoopbackNativeFormat(string? deviceId = null, bool usePollingSync = false)
    {
        Interlocked.Increment(ref nativeFallbackOpenCalls);
        return Open(AudioDeviceFlow.Render, deviceId, usePollingSync, allowFormatConversion: false);
    }

    public IAudioCaptureClient OpenMicrophone(string? deviceId = null) =>
        Open(AudioDeviceFlow.Capture, deviceId, usePollingSync: false, allowFormatConversion: true);

    public IAudioCaptureClient OpenMicrophoneNativeFormat(string? deviceId = null)
    {
        Interlocked.Increment(ref nativeFallbackOpenCalls);
        return Open(AudioDeviceFlow.Capture, deviceId, usePollingSync: false, allowFormatConversion: false);
    }

    public IAudioDeviceNotificationSource CreateNotificationSource()
    {
        var notifications = new FakeDeviceNotificationSource();
        lock (gate)
        {
            observedNotificationContexts.Add(SynchronizationContext.Current);
            createdNotifications.Add(notifications);
        }

        return notifications;
    }

    private FakeCaptureClient Open(AudioDeviceFlow flow, string? deviceId, bool usePollingSync, bool allowFormatConversion)
    {
        lock (gate)
        {
            observedOpenContexts.Add(SynchronizationContext.Current);
        }

        OnOpening?.Invoke(deviceId);

        if (OpenException is { } failure)
        {
            throw WindowsAudioErrorMapper.Map(failure, "Open test endpoint");
        }

        lock (gate)
        {
            if (transientOpenFailures.Count > 0)
            {
                throw WindowsAudioErrorMapper.Map(transientOpenFailures.Dequeue(), "Open test endpoint");
            }

            string? resolvedId = string.IsNullOrWhiteSpace(deviceId)
                ? (flow == AudioDeviceFlow.Render ? defaultRenderId : defaultCaptureId)
                : deviceId;

            if (resolvedId is null || !endpoints.TryGetValue(resolvedId, out var endpoint) || endpoint.Flow != flow)
            {
                throw new AudioNoDeviceException($"No active {flow} endpoint '{deviceId ?? "<default>"}'.");
            }

            bool useConverted = allowFormatConversion && endpoint.ConvertedFormat is not null;
            CaptureWaveFormat format = useConverted ? endpoint.ConvertedFormat! : endpoint.Format;
            Exception? startFailure = useConverted ? endpoint.ConvertedStartException : endpoint.StartException;

            var client = new FakeCaptureClient(endpoint.Id, format, usePollingSync, useConverted)
            {
                StartException = startFailure,
            };
            createdClients.Add(client);
            return client;
        }
    }

    private sealed record FakeEndpoint(
        string Id,
        string Name,
        AudioDeviceFlow Flow,
        CaptureWaveFormat Format,
        Exception? StartException,
        CaptureWaveFormat? ConvertedFormat,
        Exception? ConvertedStartException);
}

/// <summary>Synthetic signal generators and raw byte encoders for Windows audio format tests.</summary>
internal static class SyntheticAudioPackets
{
    public static byte[] Sine(
        CaptureWaveFormat format,
        int durationMs,
        double frequencyHz = 1_000,
        float amplitude = 0.5f,
        int? onlyChannel = null,
        long startFrame = 0)
    {
        int frameCount = (int)((long)format.SampleRate * durationMs / 1_000);
        return SineFrames(format, frameCount, frequencyHz, amplitude, onlyChannel, startFrame);
    }

    public static byte[] SineFrames(
        CaptureWaveFormat format,
        int frameCount,
        double frequencyHz = 1_000,
        float amplitude = 0.5f,
        int? onlyChannel = null,
        long startFrame = 0)
    {
        float[] interleaved = new float[frameCount * format.Channels];
        double omega = 2.0 * Math.PI * frequencyHz / format.SampleRate;
        for (int frame = 0; frame < frameCount; frame++)
        {
            float value = (float)(Math.Sin(omega * (startFrame + frame)) * amplitude);
            for (int ch = 0; ch < format.Channels; ch++)
            {
                interleaved[frame * format.Channels + ch] = onlyChannel is null || onlyChannel == ch ? value : 0f;
            }
        }

        return Encode(format, interleaved);
    }

    public static byte[] Constant(CaptureWaveFormat format, int frameCount, float value)
    {
        float[] interleaved = new float[frameCount * format.Channels];
        Array.Fill(interleaved, value);
        return Encode(format, interleaved);
    }

    public static byte[] Encode(CaptureWaveFormat format, ReadOnlySpan<float> interleaved)
    {
        byte[] bytes = new byte[interleaved.Length * format.BytesPerSample];
        switch (format.Encoding)
        {
            case CaptureSampleEncoding.IeeeFloat32:
                interleaved.CopyTo(MemoryMarshal.Cast<byte, float>(bytes.AsSpan()));
                break;

            case CaptureSampleEncoding.Pcm16:
                for (int i = 0; i < interleaved.Length; i++)
                {
                    short sample = Pcm16.FromFloat(interleaved[i]);
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), sample);
                }
                break;

            case CaptureSampleEncoding.Pcm24:
                for (int i = 0; i < interleaved.Length; i++)
                {
                    int scaled = (int)Math.Clamp(
                        MathF.Round(interleaved[i] * 8_388_608f, MidpointRounding.AwayFromZero),
                        -8_388_608,
                        8_388_607);
                    int offset = i * 3;
                    bytes[offset] = (byte)(scaled & 0xFF);
                    bytes[offset + 1] = (byte)((scaled >> 8) & 0xFF);
                    bytes[offset + 2] = (byte)((scaled >> 16) & 0xFF);
                }
                break;

            case CaptureSampleEncoding.Pcm32:
                for (int i = 0; i < interleaved.Length; i++)
                {
                    long scaled = (long)Math.Clamp(
                        Math.Round(interleaved[i] * 2_147_483_648.0, MidpointRounding.AwayFromZero),
                        int.MinValue,
                        int.MaxValue);
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 4, 4), (int)scaled);
                }
                break;

            case CaptureSampleEncoding.Pcm8:
                for (int i = 0; i < interleaved.Length; i++)
                {
                    int scaled = (int)Math.Clamp(
                        MathF.Round(interleaved[i] * 128f + 128f, MidpointRounding.AwayFromZero),
                        0,
                        255);
                    bytes[i] = (byte)scaled;
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(format));
        }

        return bytes;
    }

    public static float Rms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0f;
        }

        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            sum += samples[i] * samples[i];
        }

        return (float)Math.Sqrt(sum / samples.Length);
    }

    public static float Peak(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return peak;
    }

    public static async Task<List<float[]>> ReadFramesAsync(
        IAsyncEnumerator<AudioFrame> enumerator,
        int count,
        CancellationToken cancellationToken)
    {
        var result = new List<float[]>(count);
        for (int i = 0; i < count; i++)
        {
            bool moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            if (!moved)
            {
                break;
            }

            result.Add(enumerator.Current.Samples.ToArray());
        }

        return result;
    }
}
