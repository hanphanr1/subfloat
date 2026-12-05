using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SubFloat.Core.Audio;

namespace SubFloat.Audio.Windows;

/// <summary>
/// Shared implementation for Windows WASAPI loopback and microphone <see cref="IAudioSource"/> streams.
/// </summary>
/// <remarks>
/// <para>
/// Output format is always 16 kHz mono float32 (<see cref="AudioFormat.Caption"/>) in 20 ms frames
/// (<see cref="AudioFormat.CaptionFrameSize"/> = 320 samples) on a single monotonic sample clock, even across
/// default-device switches that change sample rate, channel count or encoding.
/// </para>
/// <para>
/// Bounds: each active capture session allocates a fixed <see cref="PacketPool"/> of
/// <see cref="WindowsAudioSourceOptions.PacketQueueCapacity"/> + 2 buffers (default 52 × ≤ 32 KiB, ~780 KiB
/// at 48 kHz stereo float32, ≤ 1.66 MiB worst case) feeding a bounded drop-oldest channel with
/// <c>AllowSynchronousContinuations = false</c>. The WASAPI <c>DataAvailable</c> callback never blocks and
/// performs zero per-packet allocations. One reusable 320-float emit buffer and one shared read-only
/// 320-float silence frame back all yielded <see cref="AudioFrame"/>s. When idle or disposed, all capture
/// clients, COM notification subscriptions, silence timers and packet pools are released (~0 idle RAM/CPU).
/// </para>
/// </remarks>
public abstract class WindowsAudioSourceBase : IAudioSource
{
    private static readonly float[] SilenceFrame = new float[AudioFormat.CaptionFrameSize];

    private readonly Lock stateGate = new();
    private readonly Lock controlGate = new();
    private readonly CancellationTokenSource disposalCts = new();
    private readonly long silenceThresholdSamples;
    private readonly long maxGapSamples;

    private WindowsAudioSourceState state = WindowsAudioSourceState.Idle;
    private string? activeDeviceId;
    private int reading;
    private int disposed;
    private long droppedPackets;
    private long synthesizedSilenceFrames;
    private int deviceSwitchCount;

    // Active run resources tracked for immediate cleanup on cancellation or concurrent DisposeAsync.
    private CaptureSession? activeSession;
    private IAudioDeviceNotificationSource? activeNotifications;
    private ITimer? activeSilenceTimer;
    private Channel<byte>? activeWakeSignal;

    // Coalesced control signals written by notification / stop callbacks under controlGate.
    private bool hasDefaultChange;
    private string? pendingDefaultDeviceId;
    private bool deviceRemoved;
    private bool captureStopped;
    private Exception? stopException;
    private int tickPending;

    private protected WindowsAudioSourceBase(
        IAudioCaptureBackend backend,
        AudioDeviceFlow flow,
        string? deviceId,
        TimeProvider? timeProvider,
        WindowsAudioSourceOptions? options)
    {
        ArgumentNullException.ThrowIfNull(backend);
        Options = options ?? new WindowsAudioSourceOptions();
        Options.Validate();

        Backend = backend;
        Flow = flow;
        RequestedDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        TimeProvider = timeProvider ?? TimeProvider.System;

        silenceThresholdSamples = DurationToSamples(Options.SilenceThreshold);
        maxGapSamples = Math.Max(AudioFormat.CaptionFrameSize, DurationToSamples(Options.MaxGapSynthesis));
    }

    private protected IAudioCaptureBackend Backend { get; }

    private protected TimeProvider TimeProvider { get; }

    public AudioDeviceFlow Flow { get; }

    /// <summary>Explicit endpoint ID requested by the caller, or <see langword="null"/> to follow the system default.</summary>
    public string? RequestedDeviceId { get; }

    public WindowsAudioSourceOptions Options { get; }

    public string? ActiveDeviceId => Volatile.Read(ref activeDeviceId);

    public WindowsAudioSourceState State
    {
        get
        {
            lock (stateGate)
            {
                return state;
            }
        }
    }

    public long DroppedPackets => Interlocked.Read(ref droppedPackets);

    public long SynthesizedSilenceFrames => Interlocked.Read(ref synthesizedSilenceFrames);

    public int DeviceSwitchCount => Volatile.Read(ref deviceSwitchCount);

    /// <summary>Raised outside internal locks whenever <see cref="State"/> transitions.</summary>
    public event Action<WindowsAudioSourceState>? StateChanged;

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref reading, 1) == 1)
        {
            throw new InvalidOperationException("This audio source is already being read.");
        }

        CancellationTokenSource? linkedCts = null;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposalCts.Token);
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }
            CancellationToken linkedToken = linkedCts.Token;

            var wakeSignal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            Volatile.Write(ref activeWakeSignal, wakeSignal);

            ResetControlFlags();

            IAudioDeviceNotificationSource notifications;
            try
            {
                notifications = Backend.CreateNotificationSource();
            }
            catch (Exception ex)
            {
                throw HandleFatalFailure(ex, "Subscribe to Windows audio device notifications");
            }

            Volatile.Write(ref activeNotifications, notifications);
            notifications.DefaultDeviceChanged += OnDefaultDeviceChanged;
            notifications.DeviceRemoved += OnDeviceRemoved;
            notifications.DeviceAvailabilityChanged += OnDeviceAvailabilityChanged;

            CaptureSession session = OpenAndStartSession(RequestedDeviceId, wakeSignal, isSwitch: false);
            Volatile.Write(ref activeSession, session);
            Volatile.Write(ref activeDeviceId, session.DeviceId);
            SetState(WindowsAudioSourceState.Running);

            if (Options.SynthesizeSilence)
            {
                ITimer timer = TimeProvider.CreateTimer(
                    static state => ((WindowsAudioSourceBase)state!).SignalSilenceTick(),
                    this,
                    Options.SilenceTickInterval,
                    Options.SilenceTickInterval);
                Volatile.Write(ref activeSilenceTimer, timer);
            }

            float[] pendingFrame = new float[AudioFormat.CaptionFrameSize];
            int pendingCount = 0;
            long emittedSamples = 0;
            long clockOrigin = TimeProvider.GetTimestamp();
            long clockBiasSamples = 0;
            int queuedZeroSamples = 0;
            bool hasUndrainedAudio = false;
            bool inSilenceGap = false;
            int consecutiveSwitchesWithoutAudio = 0;

            while (await wakeSignal.Reader.WaitToReadAsync(linkedToken).ConfigureAwait(false))
            {
                while (wakeSignal.Reader.TryRead(out _))
                {
                }

                // 1. Drain buffered packets from the active capture session first so audio order is preserved.
                while (session.TryReadPacket(out CapturedPacket packet))
                {
                    ReadOnlyMemory<float> converted;
                    long packetDurationSamples;
                    long gapEndSample;
                    long expectedAtPacket;
                    try
                    {
                        expectedAtPacket = ElapsedSamples(clockOrigin, packet.Timestamp) + clockBiasSamples;
                        int usableBytes = packet.ByteCount - (packet.ByteCount % session.Format.BlockAlign);
                        int inputFrames = usableBytes / session.Format.BlockAlign;
                        packetDurationSamples = (long)Math.Round(
                            (double)inputFrames * AudioFormat.CaptionSampleRate / session.Format.SampleRate);
                        gapEndSample = expectedAtPacket - packetDurationSamples;

                        long producedBeforeGap = emittedSamples + pendingCount;
                        bool shouldSynthesizeGap = Options.SynthesizeSilence
                            && (inSilenceGap || gapEndSample - producedBeforeGap >= silenceThresholdSamples);

                        if (shouldSynthesizeGap)
                        {
                            if (hasUndrainedAudio)
                            {
                                ReadOnlyMemory<float> tail = session.Converter.DrainTailToMemory(out queuedZeroSamples);
                                hasUndrainedAudio = false;

                                int tailOffset = 0;
                                while (tailOffset < tail.Length)
                                {
                                    int copy = Math.Min(tail.Length - tailOffset, AudioFormat.CaptionFrameSize - pendingCount);
                                    tail.Span.Slice(tailOffset, copy).CopyTo(pendingFrame.AsSpan(pendingCount));
                                    pendingCount += copy;
                                    tailOffset += copy;
                                    if (pendingCount == AudioFormat.CaptionFrameSize)
                                    {
                                        var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                                        emittedSamples += AudioFormat.CaptionFrameSize;
                                        pendingCount = 0;
                                        yield return frame;
                                    }
                                }
                            }

                            long silenceNeeded = gapEndSample - (emittedSamples + pendingCount) - queuedZeroSamples;
                            if (silenceNeeded > maxGapSamples)
                            {
                                clockBiasSamples -= silenceNeeded - maxGapSamples;
                                silenceNeeded = maxGapSamples;
                            }

                            if (silenceNeeded > 0)
                            {
                                if (pendingCount > 0)
                                {
                                    int fill = (int)Math.Min(silenceNeeded, AudioFormat.CaptionFrameSize - pendingCount);
                                    pendingFrame.AsSpan(pendingCount, fill).Clear();
                                    pendingCount += fill;
                                    silenceNeeded -= fill;
                                    if (pendingCount == AudioFormat.CaptionFrameSize)
                                    {
                                        var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                                        emittedSamples += AudioFormat.CaptionFrameSize;
                                        pendingCount = 0;
                                        yield return frame;
                                    }
                                }

                                while (silenceNeeded >= AudioFormat.CaptionFrameSize)
                                {
                                    var silence = new AudioFrame(AudioFormat.Caption, SilenceFrame, emittedSamples);
                                    emittedSamples += AudioFormat.CaptionFrameSize;
                                    silenceNeeded -= AudioFormat.CaptionFrameSize;
                                    Interlocked.Increment(ref synthesizedSilenceFrames);
                                    yield return silence;
                                }

                                if (silenceNeeded > 0)
                                {
                                    int tailZeros = (int)silenceNeeded;
                                    pendingFrame.AsSpan(pendingCount, tailZeros).Clear();
                                    pendingCount += tailZeros;
                                }
                            }
                        }

                        inSilenceGap = false;
                        queuedZeroSamples = 0;
                        converted = session.Converter.ConvertToMemory(packet.Buffer.AsSpan(0, packet.ByteCount));
                        if (inputFrames > 0)
                        {
                            hasUndrainedAudio = true;
                            consecutiveSwitchesWithoutAudio = 0;
                        }
                    }
                    finally
                    {
                        session.ReturnBuffer(packet.Buffer);
                    }

                    int offset = 0;
                    while (offset < converted.Length)
                    {
                        int copy = Math.Min(converted.Length - offset, AudioFormat.CaptionFrameSize - pendingCount);
                        converted.Span.Slice(offset, copy).CopyTo(pendingFrame.AsSpan(pendingCount));
                        pendingCount += copy;
                        offset += copy;
                        if (pendingCount == AudioFormat.CaptionFrameSize)
                        {
                            var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                            emittedSamples += AudioFormat.CaptionFrameSize;
                            pendingCount = 0;
                            yield return frame;
                        }
                    }

                    long producedAfterPacket = emittedSamples + pendingCount;
                    if (producedAfterPacket > expectedAtPacket)
                    {
                        clockBiasSamples += producedAfterPacket - expectedAtPacket;
                    }
                }

                // 2. Process coalesced device-change, removal and unexpected-stop events.
                if (TryConsumeControlEvent(
                        out bool defaultChanged,
                        out string? nextDefaultId,
                        out bool removed,
                        out bool stopped,
                        out Exception? stoppedError))
                {
                    if (defaultChanged && RequestedDeviceId is null)
                    {
                        if (string.IsNullOrWhiteSpace(nextDefaultId))
                        {
                            DisposeSession(ref session);
                            Volatile.Write(ref activeDeviceId, null);
                            SetState(WindowsAudioSourceState.NoDevice);
                            throw new AudioDeviceRemovedException(
                                $"The default Windows {Flow} audio device is no longer available.");
                        }

                        if (!string.Equals(nextDefaultId, session.DeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            session.DeactivateAndStop();

                            // Drain any last packets written before StopCapture returned.
                            while (session.TryReadPacket(out CapturedPacket finalPacket))
                            {
                                ReadOnlyMemory<float> converted;
                                try
                                {
                                    converted = session.Converter.ConvertToMemory(
                                        finalPacket.Buffer.AsSpan(0, finalPacket.ByteCount));
                                }
                                finally
                                {
                                    session.ReturnBuffer(finalPacket.Buffer);
                                }

                                int offset = 0;
                                while (offset < converted.Length)
                                {
                                    int copy = Math.Min(
                                        converted.Length - offset,
                                        AudioFormat.CaptionFrameSize - pendingCount);
                                    converted.Span.Slice(offset, copy).CopyTo(pendingFrame.AsSpan(pendingCount));
                                    pendingCount += copy;
                                    offset += copy;
                                    if (pendingCount == AudioFormat.CaptionFrameSize)
                                    {
                                        var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                                        emittedSamples += AudioFormat.CaptionFrameSize;
                                        pendingCount = 0;
                                        yield return frame;
                                    }
                                }
                            }

                            ReadOnlyMemory<float> flushed = session.Converter.FlushToMemory();
                            DisposeSession(ref session);
                            Volatile.Write(ref activeDeviceId, null);
                            SetState(WindowsAudioSourceState.SwitchingDevice);

                            int flushOffset = 0;
                            while (flushOffset < flushed.Length)
                            {
                                int copy = Math.Min(
                                    flushed.Length - flushOffset,
                                    AudioFormat.CaptionFrameSize - pendingCount);
                                flushed.Span.Slice(flushOffset, copy).CopyTo(pendingFrame.AsSpan(pendingCount));
                                pendingCount += copy;
                                flushOffset += copy;
                                if (pendingCount == AudioFormat.CaptionFrameSize)
                                {
                                    var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                                    emittedSamples += AudioFormat.CaptionFrameSize;
                                    pendingCount = 0;
                                    yield return frame;
                                }
                            }

                            session = OpenAndStartSession(nextDefaultId, wakeSignal, isSwitch: true);
                            Volatile.Write(ref activeSession, session);
                            Volatile.Write(ref activeDeviceId, session.DeviceId);
                            Interlocked.Increment(ref deviceSwitchCount);
                            hasUndrainedAudio = false;
                            queuedZeroSamples = 0;
                            SetState(WindowsAudioSourceState.Running);
                            continue;
                        }
                    }

                    if (removed || stopped)
                    {
                        bool isRemoval = removed
                            || stoppedError is null
                            || WindowsAudioErrorMapper.IsDeviceInvalidated(stoppedError);

                        if (isRemoval && RequestedDeviceId is null)
                        {
                            AudioDeviceInfo? fallback = TryGetDefaultFallback(session.DeviceId);
                            if (fallback is not null && consecutiveSwitchesWithoutAudio < Options.MaxConsecutiveSwitchRetries)
                            {
                                consecutiveSwitchesWithoutAudio++;
                                session.DeactivateAndStop();
                                ReadOnlyMemory<float> flushed = session.Converter.FlushToMemory();
                                DisposeSession(ref session);
                                Volatile.Write(ref activeDeviceId, null);
                                SetState(WindowsAudioSourceState.SwitchingDevice);

                                int flushOffset = 0;
                                while (flushOffset < flushed.Length)
                                {
                                    int copy = Math.Min(
                                        flushed.Length - flushOffset,
                                        AudioFormat.CaptionFrameSize - pendingCount);
                                    flushed.Span.Slice(flushOffset, copy).CopyTo(pendingFrame.AsSpan(pendingCount));
                                    pendingCount += copy;
                                    flushOffset += copy;
                                    if (pendingCount == AudioFormat.CaptionFrameSize)
                                    {
                                        var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                                        emittedSamples += AudioFormat.CaptionFrameSize;
                                        pendingCount = 0;
                                        yield return frame;
                                    }
                                }

                                session = OpenAndStartSession(fallback.Id, wakeSignal, isSwitch: true);
                                Volatile.Write(ref activeSession, session);
                                Volatile.Write(ref activeDeviceId, session.DeviceId);
                                Interlocked.Increment(ref deviceSwitchCount);
                                hasUndrainedAudio = false;
                                queuedZeroSamples = 0;
                                SetState(WindowsAudioSourceState.Running);
                                continue;
                            }
                        }

                        DisposeSession(ref session);
                        Volatile.Write(ref activeDeviceId, null);

                        if (stoppedError is not null && WindowsAudioErrorMapper.IsAccessDenied(stoppedError))
                        {
                            SetState(WindowsAudioSourceState.AccessDenied);
                            throw WindowsAudioErrorMapper.Map(stoppedError, $"Capture from Windows {Flow} audio device");
                        }

                        if (isRemoval)
                        {
                            SetState(WindowsAudioSourceState.NoDevice);
                            throw stoppedError is AudioDeviceRemovedException existing
                                ? existing
                                : new AudioDeviceRemovedException(
                                    $"The active Windows {Flow} audio device was removed or stopped.",
                                    stoppedError);
                        }

                        SetState(WindowsAudioSourceState.Error);
                        throw WindowsAudioErrorMapper.Map(stoppedError!, $"Capture from Windows {Flow} audio device");
                    }
                }

                // 3. Clock-driven silence synthesis when capture packets pause past SilenceThreshold.
                if (Options.SynthesizeSilence && Interlocked.Exchange(ref tickPending, 0) != 0)
                {
                    long now = TimeProvider.GetTimestamp();
                    long expectedNow = ElapsedSamples(clockOrigin, now) + clockBiasSamples;
                    long produced = emittedSamples + pendingCount;

                    if (!inSilenceGap)
                    {
                        if (expectedNow - produced < silenceThresholdSamples)
                        {
                            continue;
                        }

                        inSilenceGap = true;
                        if (hasUndrainedAudio)
                        {
                            ReadOnlyMemory<float> tail = session.Converter.DrainTailToMemory(out queuedZeroSamples);
                            hasUndrainedAudio = false;

                            int tailOffset = 0;
                            while (tailOffset < tail.Length)
                            {
                                int copy = Math.Min(tail.Length - tailOffset, AudioFormat.CaptionFrameSize - pendingCount);
                                tail.Span.Slice(tailOffset, copy).CopyTo(pendingFrame.AsSpan(pendingCount));
                                pendingCount += copy;
                                tailOffset += copy;
                                if (pendingCount == AudioFormat.CaptionFrameSize)
                                {
                                    var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                                    emittedSamples += AudioFormat.CaptionFrameSize;
                                    pendingCount = 0;
                                    yield return frame;
                                }
                            }
                        }
                    }

                    long target = expectedNow - silenceThresholdSamples - queuedZeroSamples;
                    long needed = target - (emittedSamples + pendingCount);
                    if (needed > maxGapSamples)
                    {
                        clockBiasSamples -= needed - maxGapSamples;
                        needed = maxGapSamples;
                    }

                    if (needed > 0 && pendingCount > 0 && pendingCount + needed >= AudioFormat.CaptionFrameSize)
                    {
                        int fill = AudioFormat.CaptionFrameSize - pendingCount;
                        pendingFrame.AsSpan(pendingCount, fill).Clear();
                        pendingCount = 0;
                        needed -= fill;
                        var frame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                        emittedSamples += AudioFormat.CaptionFrameSize;
                        yield return frame;
                    }

                    while (needed >= AudioFormat.CaptionFrameSize)
                    {
                        var silence = new AudioFrame(AudioFormat.Caption, SilenceFrame, emittedSamples);
                        emittedSamples += AudioFormat.CaptionFrameSize;
                        needed -= AudioFormat.CaptionFrameSize;
                        Interlocked.Increment(ref synthesizedSilenceFrames);
                        yield return silence;
                    }
                }
            }

            linkedToken.ThrowIfCancellationRequested();
        }
        finally
        {
            CleanupRunResources();
            linkedCts?.Dispose();
            Volatile.Write(ref activeDeviceId, null);

            if (Volatile.Read(ref disposed) != 0)
            {
                SetState(WindowsAudioSourceState.Disposed);
            }
            else if (State is WindowsAudioSourceState.Running or WindowsAudioSourceState.SwitchingDevice)
            {
                SetState(WindowsAudioSourceState.Idle);
            }

            Volatile.Write(ref reading, 0);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        SetState(WindowsAudioSourceState.Disposed);
        try
        {
            disposalCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        CleanupRunResources();
        return ValueTask.CompletedTask;
    }

    internal void IncrementDroppedPackets() => Interlocked.Increment(ref droppedPackets);

    private CaptureSession OpenAndStartSession(
        string? deviceId,
        Channel<byte> wakeSignal,
        bool isSwitch)
    {
        IAudioCaptureClient? client = null;
        CaptureSession? session = null;
        try
        {
            client = Flow == AudioDeviceFlow.Render
                ? Backend.OpenLoopback(deviceId)
                : Backend.OpenMicrophone(deviceId);

            session = new CaptureSession(
                this,
                client,
                wakeSignal,
                TimeProvider,
                Options.PacketQueueCapacity);
            client = null; // Ownership transferred to session.

            session.Start();
            return session;
        }
        catch (Exception ex)
        {
            session?.Dispose();
            client?.Dispose();

            if (isSwitch && WindowsAudioErrorMapper.IsNotFound(ex))
            {
                SetState(WindowsAudioSourceState.NoDevice);
                throw new AudioDeviceRemovedException(
                    $"Failed to switch to the new default Windows {Flow} audio device.",
                    ex);
            }

            throw HandleFatalFailure(ex, $"Open Windows {Flow} audio device");
        }
    }

    private WindowsAudioException HandleFatalFailure(Exception ex, string context)
    {
        WindowsAudioException mapped = WindowsAudioErrorMapper.Map(ex, context);
        WindowsAudioSourceState nextState = mapped.ErrorKind switch
        {
            WindowsAudioErrorKind.NoDevice or WindowsAudioErrorKind.DeviceRemoved => WindowsAudioSourceState.NoDevice,
            WindowsAudioErrorKind.AccessDenied => WindowsAudioSourceState.AccessDenied,
            _ => WindowsAudioSourceState.Error,
        };
        SetState(nextState);
        return mapped;
    }

    private AudioDeviceInfo? TryGetDefaultFallback(string deadDeviceId)
    {
        try
        {
            AudioDeviceInfo? candidate = Backend.GetDefaultDevice(Flow);
            if (candidate is null || string.Equals(candidate.Id, deadDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return candidate;
        }
        catch
        {
            return null;
        }
    }

    private void DisposeSession(ref CaptureSession session)
    {
        Interlocked.CompareExchange(ref activeSession, null, session);
        session.Dispose();
    }

    private void CleanupRunResources()
    {
        Interlocked.Exchange(ref activeSilenceTimer, null)?.Dispose();

        IAudioDeviceNotificationSource? notifications = Interlocked.Exchange(ref activeNotifications, null);
        if (notifications is not null)
        {
            notifications.DefaultDeviceChanged -= OnDefaultDeviceChanged;
            notifications.DeviceRemoved -= OnDeviceRemoved;
            notifications.DeviceAvailabilityChanged -= OnDeviceAvailabilityChanged;
            notifications.Dispose();
        }

        Interlocked.Exchange(ref activeSession, null)?.Dispose();
        Interlocked.Exchange(ref activeWakeSignal, null)?.Writer.TryComplete();
    }

    private void ResetControlFlags()
    {
        lock (controlGate)
        {
            hasDefaultChange = false;
            pendingDefaultDeviceId = null;
            deviceRemoved = false;
            captureStopped = false;
            stopException = null;
        }

        Volatile.Write(ref tickPending, 0);
    }

    private bool TryConsumeControlEvent(
        out bool defaultChanged,
        out string? nextDefaultId,
        out bool removed,
        out bool stopped,
        out Exception? stoppedError)
    {
        lock (controlGate)
        {
            defaultChanged = hasDefaultChange;
            nextDefaultId = pendingDefaultDeviceId;
            removed = deviceRemoved;
            stopped = captureStopped;
            stoppedError = stopException;

            hasDefaultChange = false;
            pendingDefaultDeviceId = null;
            deviceRemoved = false;
            captureStopped = false;
            stopException = null;
        }

        return defaultChanged || removed || stopped;
    }

    private void OnDefaultDeviceChanged(AudioDeviceFlow changedFlow, string? newDeviceId)
    {
        if (RequestedDeviceId is not null || changedFlow != Flow)
        {
            return;
        }

        lock (controlGate)
        {
            hasDefaultChange = true;
            pendingDefaultDeviceId = string.IsNullOrWhiteSpace(newDeviceId) ? null : newDeviceId;
        }

        SignalWake();
    }

    private void OnDeviceRemoved(string deviceId)
    {
        string? currentId = Volatile.Read(ref activeDeviceId);
        if (currentId is null || !string.Equals(currentId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (controlGate)
        {
            deviceRemoved = true;
        }

        SignalWake();
    }

    private void OnDeviceAvailabilityChanged(string deviceId, bool isActive)
    {
        if (!isActive)
        {
            OnDeviceRemoved(deviceId);
        }
    }

    private void OnSessionStopped(CaptureSession session, Exception? exception)
    {
        if (!ReferenceEquals(Volatile.Read(ref activeSession), session))
        {
            return;
        }

        lock (controlGate)
        {
            captureStopped = true;
            stopException = exception;
        }

        SignalWake();
    }

    private void SignalSilenceTick()
    {
        Volatile.Write(ref tickPending, 1);
        SignalWake();
    }

    private void SignalWake()
    {
        Volatile.Read(ref activeWakeSignal)?.Writer.TryWrite(0);
    }

    private void SetState(WindowsAudioSourceState next)
    {
        lock (stateGate)
        {
            if (state == next)
            {
                return;
            }

            state = next;
        }

        StateChanged?.Invoke(next);
    }

    private long ElapsedSamples(long startTimestamp, long endTimestamp)
    {
        TimeSpan elapsed = TimeProvider.GetElapsedTime(startTimestamp, endTimestamp);
        return elapsed <= TimeSpan.Zero ? 0 : DurationToSamples(elapsed);
    }

    private static long DurationToSamples(TimeSpan duration) =>
        duration <= TimeSpan.Zero
            ? 0
            : (long)(duration.Ticks * (double)AudioFormat.CaptionSampleRate / TimeSpan.TicksPerSecond);

    private sealed class CaptureSession : IDisposable
    {
        private readonly WindowsAudioSourceBase owner;
        private readonly IAudioCaptureClient client;
        private readonly Channel<byte> wakeSignal;
        private readonly TimeProvider timeProvider;
        private readonly PacketPool pool;
        private readonly BoundedPacketQueue packetQueue;
        private readonly int blockAlign;
        private readonly double ticksPerInputFrame;
        private readonly AudioPacketHandler onDataAvailable;
        private readonly Action<Exception?> onCaptureStopped;
        private int active = 1;
        private int disposed;

        public CaptureSession(
            WindowsAudioSourceBase owner,
            IAudioCaptureClient client,
            Channel<byte> wakeSignal,
            TimeProvider timeProvider,
            int queueCapacity)
        {
            this.owner = owner;
            this.client = client;
            this.wakeSignal = wakeSignal;
            this.timeProvider = timeProvider;
            Format = client.Format;
            blockAlign = Format.BlockAlign;
            ticksPerInputFrame = (double)timeProvider.TimestampFrequency / Format.SampleRate;
            Converter = new CaptureFormatConverter(Format);

            // Queue holds at most queueCapacity chunks + 1 read by consumer + 1 rented by callback.
            pool = new PacketPool(Format, queueCapacity + 2);
            packetQueue = new BoundedPacketQueue(queueCapacity);

            onDataAvailable = HandleDataAvailable;
            onCaptureStopped = HandleCaptureStopped;
        }

        public string DeviceId => client.DeviceId;

        public CaptureWaveFormat Format { get; }

        public CaptureFormatConverter Converter { get; }

        public void Start()
        {
            client.DataAvailable += onDataAvailable;
            client.CaptureStopped += onCaptureStopped;
            client.StartCapture();
        }

        public bool TryReadPacket(out CapturedPacket packet) => packetQueue.TryRead(out packet);

        public void ReturnBuffer(byte[] buffer) => pool.Return(buffer);

        public void DeactivateAndStop()
        {
            if (Interlocked.Exchange(ref active, 0) == 0)
            {
                return;
            }

            client.DataAvailable -= onDataAvailable;
            client.CaptureStopped -= onCaptureStopped;
            try
            {
                client.StopCapture();
            }
            catch
            {
                // Ignore COM errors when stopping an already invalidated or removed endpoint.
            }

            packetQueue.Complete();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            DeactivateAndStop();
            while (packetQueue.TryRead(out CapturedPacket leftover))
            {
                pool.Return(leftover.Buffer);
            }

            client.Dispose();
        }

        private void HandleDataAvailable(
            ReadOnlySpan<byte> data,
            AudioPacketFlags flags,
            long captureTimestampTicks)
        {
            bool isSilent = (flags & AudioPacketFlags.Silent) != 0;
            if (Volatile.Read(ref active) == 0 || data.IsEmpty)
            {
                return;
            }

            int usableBytes = data.Length - (data.Length % blockAlign);
            if (usableBytes == 0)
            {
                return;
            }

            long packetEndTimestamp = timeProvider.GetTimestamp();
            int totalInputFrames = usableBytes / blockAlign;
            int offset = 0;
            bool enqueuedAny = false;

            while (offset < usableBytes)
            {
                int chunkLength = Math.Min(usableBytes - offset, pool.ChunkSize);
                if (!pool.TryRent(out byte[]? buffer))
                {
                    owner.IncrementDroppedPackets();
                    offset += chunkLength;
                    continue;
                }

                if (isSilent)
                {
                    if (Format.Encoding == CaptureSampleEncoding.Pcm8)
                    {
                        buffer.AsSpan(0, chunkLength).Fill(0x80);
                    }
                    else
                    {
                        buffer.AsSpan(0, chunkLength).Clear();
                    }
                }
                else
                {
                    data.Slice(offset, chunkLength).CopyTo(buffer);
                }

                int chunkEndFrame = (offset + chunkLength) / blockAlign;
                int trailingFrames = totalInputFrames - chunkEndFrame;
                long chunkTimestamp = trailingFrames == 0
                    ? packetEndTimestamp
                    : packetEndTimestamp - (long)Math.Round(trailingFrames * ticksPerInputFrame);

                var packet = new CapturedPacket(buffer, chunkLength, chunkTimestamp);
                if (!packetQueue.TryWrite(in packet, out bool droppedOldest, out CapturedPacket dropped))
                {
                    pool.Return(buffer);
                    return;
                }

                if (droppedOldest)
                {
                    pool.Return(dropped.Buffer);
                    owner.IncrementDroppedPackets();
                }

                enqueuedAny = true;
                offset += chunkLength;
            }

            if (enqueuedAny)
            {
                wakeSignal.Writer.TryWrite(0);
            }
        }

        private void HandleCaptureStopped(Exception? exception)
        {
            if (Volatile.Read(ref active) == 0)
            {
                return;
            }

            owner.OnSessionStopped(this, exception);
        }
    }
}
