using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
/// at 48 kHz stereo float32, ≤ 1.66 MiB worst case) feeding a pre-allocated drop-oldest
/// <see cref="BoundedPacketQueue"/>. The wake signal uses <c>AllowSynchronousContinuations = false</c>.
/// The WASAPI <c>DataAvailable</c> callback never blocks and performs zero per-packet allocations. One
/// reusable 320-float emit buffer and one shared read-only 320-float silence frame back all yielded
/// <see cref="AudioFrame"/>s. When idle or disposed, all capture clients, COM notification subscriptions,
/// silence timers and packet pools are released (~0 idle RAM/CPU), with client teardown bounded by
/// <see cref="WindowsAudioSourceOptions.DisposeTimeout"/>.
/// </para>
/// </remarks>
public abstract class WindowsAudioSourceBase : IAudioSource
{
    private const int PollingFallbackDiscontinuityThreshold = 4;
    private const long PollingFallbackMinIntervalTicks = TimeSpan.TicksPerMillisecond * 250;
    private const long PollingFallbackMaxIntervalTicks = TimeSpan.TicksPerSecond;
    private const int MinDiscontinuityGapSamples = AudioFormat.CaptionSampleRate / 200; // 5 ms

    private static readonly float[] SilenceFrame = new float[AudioFormat.CaptionFrameSize];

    private readonly Lock stateGate = new();
    private readonly Lock controlGate = new();
    private readonly CancellationTokenSource disposalCts = new();
    private readonly long silenceThresholdSamples;
    private readonly long maxGapSamples;

    private WindowsAudioSourceState state = WindowsAudioSourceState.Idle;
    private string? activeDeviceId;
    private CaptureWaveFormat? rawFormat;
    private int reading;
    private int disposed;
    private Task? disposalTask;
    private long droppedPackets;
    private long synthesizedSilenceFrames;
    private long discontinuityPackets;
    private long discontinuityGapSamples;
    private long maxDiscontinuityGapSamples;
    private int deviceSwitchCount;
    private int usingPollingFallback;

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
    private bool pollingFallbackRequested;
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

    /// <summary>Raw WASAPI capture format of the active session, or <see langword="null"/> when idle/stopped.</summary>
    public CaptureWaveFormat? RawFormat => Volatile.Read(ref rawFormat);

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

    public long DiscontinuityPackets => Interlocked.Read(ref discontinuityPackets);

    /// <summary>Total gap duration (ms) synthesized after discontinuity packets.</summary>
    public long DiscontinuityGapMs => Interlocked.Read(ref discontinuityGapSamples) * 1_000 / AudioFormat.CaptionSampleRate;

    /// <summary>Maximum single gap duration (ms) synthesized after a discontinuity packet.</summary>
    public long MaxDiscontinuityGapMs => Interlocked.Read(ref maxDiscontinuityGapSamples) * 1_000 / AudioFormat.CaptionSampleRate;

    public int DeviceSwitchCount => Volatile.Read(ref deviceSwitchCount);

    public bool UsingPollingFallback => Volatile.Read(ref usingPollingFallback) != 0;

    /// <summary>Raised outside internal locks whenever <see cref="State"/> transitions.</summary>
    public event Action<WindowsAudioSourceState>? StateChanged;

    /// <summary>
    /// Raised outside internal locks on session open, device switch, polling fallback, and session stop
    /// with privacy-safe format and health counters.
    /// </summary>
    public event Action<CaptureDiagnosticsEvent>? DiagnosticsUpdated;

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref reading, 1) == 1)
        {
            throw new InvalidOperationException("This audio source is already being read.");
        }

        CancellationTokenSource? linkedCts = null;
        CaptureWaveFormat? lastSessionFormat = null;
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
            Volatile.Write(ref usingPollingFallback, 0);

            IAudioDeviceNotificationSource notifications;
            try
            {
                notifications = RunWithoutSynchronizationContext(Backend.CreateNotificationSource);
            }
            catch (Exception ex)
            {
                throw HandleFatalFailure(ex, "Subscribe to Windows audio device notifications");
            }

            Volatile.Write(ref activeNotifications, notifications);
            notifications.DefaultDeviceChanged += OnDefaultDeviceChanged;
            notifications.DeviceRemoved += OnDeviceRemoved;
            notifications.DeviceAvailabilityChanged += OnDeviceAvailabilityChanged;

            long clockOrigin = TimeProvider.GetTimestamp();
            CaptureSession session = OpenAndStartSession(
                RequestedDeviceId, wakeSignal, clockOrigin, isSwitch: false, usePollingSync: false, linkedToken);
            Volatile.Write(ref activeSession, session);
            Volatile.Write(ref activeDeviceId, session.DeviceId);
            lastSessionFormat = session.Format;
            Volatile.Write(ref rawFormat, session.Format);
            SetState(WindowsAudioSourceState.Running);
            RaiseDiagnostics(CaptureDiagnosticsKind.SessionOpened, session.Format);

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
            long clockBiasSamples = 0;
            int queuedZeroSamples = 0;
            int zerosToSkip = 0;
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
                    long elapsedAtPacketSamples;
                    try
                    {
                        elapsedAtPacketSamples = TicksToSamples(packet.RelativeEndTicks);
                        long expectedAtPacket = elapsedAtPacketSamples + clockBiasSamples;
                        int usableBytes = packet.ByteCount - (packet.ByteCount % session.Format.BlockAlign);
                        int inputFrames = usableBytes / session.Format.BlockAlign;
                        long packetDurationSamples = (long)Math.Round(
                            (double)inputFrames * AudioFormat.CaptionSampleRate / session.Format.SampleRate);
                        long gapEndSample = expectedAtPacket - packetDurationSamples;

                        long receivedBeforeGap = emittedSamples + pendingCount
                            + (hasUndrainedAudio ? session.Converter.PendingOutputCount : 0)
                            - zerosToSkip;
                        long gapSamples = gapEndSample - receivedBeforeGap;
                        bool shouldSynthesizeGap = Options.SynthesizeSilence
                            && (inSilenceGap
                                || gapSamples >= silenceThresholdSamples
                                || (packet.IsDiscontinuity && gapSamples >= MinDiscontinuityGapSamples));

                        if (shouldSynthesizeGap)
                        {
                            if (hasUndrainedAudio)
                            {
                                ReadOnlyMemory<float> tail = session.Converter.DrainTailToMemory(out queuedZeroSamples);
                                hasUndrainedAudio = false;

                                if (zerosToSkip > 0 && tail.Length > 0)
                                {
                                    int skip = Math.Min(zerosToSkip, tail.Length);
                                    tail = tail.Slice(skip);
                                    zerosToSkip -= skip;
                                }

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
                                if (packet.IsDiscontinuity)
                                {
                                    RecordDiscontinuityGap(silenceNeeded);
                                }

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
                            else if (silenceNeeded < 0 && queuedZeroSamples > 0)
                            {
                                // A delayed packet arrived after a brief jitter tick drained the FIR tail without an
                                // actual QPC gap: trim the injected drain zeros from the next resampler output so
                                // neither a digital-zero hole nor a spurious clockBiasSamples jump is spliced in.
                                zerosToSkip += (int)Math.Min(queuedZeroSamples, -silenceNeeded);
                            }
                        }
                        else if (packet.IsDiscontinuity && hasUndrainedAudio)
                        {
                            // Discontinuity without a gap above synthesis threshold: still drain the FIR tail
                            // cleanly so pre-drop and post-drop audio are not convolved together, then trim the
                            // drain zeros so the timeline stays continuous.
                            ReadOnlyMemory<float> tail = session.Converter.DrainTailToMemory(out queuedZeroSamples);
                            hasUndrainedAudio = false;

                            if (zerosToSkip > 0 && tail.Length > 0)
                            {
                                int skip = Math.Min(zerosToSkip, tail.Length);
                                tail = tail.Slice(skip);
                                zerosToSkip -= skip;
                            }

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

                            zerosToSkip += queuedZeroSamples;
                        }

                        inSilenceGap = false;
                        queuedZeroSamples = 0;
                        converted = session.Converter.ConvertToMemory(packet.Buffer.AsSpan(0, packet.ByteCount));
                        if (zerosToSkip > 0 && converted.Length > 0)
                        {
                            int skip = Math.Min(zerosToSkip, converted.Length);
                            converted = converted.Slice(skip);
                            zerosToSkip -= skip;
                        }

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

                    // Re-anchor in both directions so device/QPC clock drift (±100..±1000 ppm) and
                    // callback jitter never accumulate into spurious silence dropouts.
                    long receivedAfterPacket = emittedSamples + pendingCount
                        + (hasUndrainedAudio ? session.Converter.PendingOutputCount : 0)
                        - zerosToSkip;
                    clockBiasSamples = receivedAfterPacket - elapsedAtPacketSamples;
                }

                // 2. Process coalesced device-change, polling-fallback, removal and unexpected-stop events.
                if (TryConsumeControlEvent(
                        out bool defaultChanged,
                        out string? nextDefaultId,
                        out bool removed,
                        out bool stopped,
                        out bool pollingFallback,
                        out Exception? stoppedError))
                {
                    if (Volatile.Read(ref disposed) != 0)
                    {
                        linkedToken.ThrowIfCancellationRequested();
                    }

                    if (defaultChanged && RequestedDeviceId is null)
                    {
                        if (string.IsNullOrWhiteSpace(nextDefaultId))
                        {
                            await DisposeActiveSessionAsync(session).ConfigureAwait(false);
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
                            await DisposeActiveSessionAsync(session).ConfigureAwait(false);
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

                            session = await OpenSwitchSessionWithRetryAsync(
                                nextDefaultId, wakeSignal, clockOrigin, linkedToken, usePollingSync: false).ConfigureAwait(false);
                            Volatile.Write(ref usingPollingFallback, 0);
                            Volatile.Write(ref activeSession, session);
                            Volatile.Write(ref activeDeviceId, session.DeviceId);
                            lastSessionFormat = session.Format;
                            Volatile.Write(ref rawFormat, session.Format);
                            Interlocked.Increment(ref deviceSwitchCount);
                            hasUndrainedAudio = false;
                            queuedZeroSamples = 0;
                            zerosToSkip = 0;
                            SetState(WindowsAudioSourceState.Running);
                            RaiseDiagnostics(CaptureDiagnosticsKind.DeviceSwitched, session.Format);
                            continue;
                        }
                    }

                    if (pollingFallback
                        && !removed
                        && !stopped
                        && Flow == AudioDeviceFlow.Render
                        && !session.IsPollingFallback
                        && Backend is IPollingFallbackCaptureBackend)
                    {
                        string currentDeviceId = session.DeviceId;
                        session.DeactivateAndStop();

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
                        await DisposeActiveSessionAsync(session).ConfigureAwait(false);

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

                        CaptureSession? pollingSession = null;
                        try
                        {
                            pollingSession = OpenAndStartSession(
                                currentDeviceId,
                                wakeSignal,
                                clockOrigin,
                                isSwitch: true,
                                usePollingSync: true,
                                linkedToken);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (AudioAccessDeniedException)
                        {
                            SetState(WindowsAudioSourceState.AccessDenied);
                            throw;
                        }
                        catch
                        {
                            // Reopening in polling sync failed; fall back cleanly to event sync once on this
                            // endpoint instead of hard-failing capture.
                        }

                        if (pollingSession is not null)
                        {
                            session = pollingSession;
                            Volatile.Write(ref usingPollingFallback, 1);
                            Volatile.Write(ref activeSession, session);
                            Volatile.Write(ref activeDeviceId, session.DeviceId);
                            lastSessionFormat = session.Format;
                            Volatile.Write(ref rawFormat, session.Format);
                            hasUndrainedAudio = false;
                            queuedZeroSamples = 0;
                            zerosToSkip = 0;
                            SetState(WindowsAudioSourceState.Running);
                            RaiseDiagnostics(CaptureDiagnosticsKind.PollingFallbackActivated, session.Format);
                            continue;
                        }

                        session = OpenAndStartSession(
                            currentDeviceId,
                            wakeSignal,
                            clockOrigin,
                            isSwitch: false,
                            usePollingSync: false,
                            linkedToken,
                            disablePollingFallbackDetection: true);
                        Volatile.Write(ref usingPollingFallback, 0);
                        Volatile.Write(ref activeSession, session);
                        Volatile.Write(ref activeDeviceId, session.DeviceId);
                        lastSessionFormat = session.Format;
                        Volatile.Write(ref rawFormat, session.Format);
                        hasUndrainedAudio = false;
                        queuedZeroSamples = 0;
                        zerosToSkip = 0;
                        SetState(WindowsAudioSourceState.Running);
                        RaiseDiagnostics(CaptureDiagnosticsKind.PollingFallbackFailed, session.Format);
                        continue;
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

                                // Drain any queued packets before flushing so tail audio is not dropped on fallback.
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
                                await DisposeActiveSessionAsync(session).ConfigureAwait(false);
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

                                session = await OpenSwitchSessionWithRetryAsync(
                                    fallback.Id, wakeSignal, clockOrigin, linkedToken, usePollingSync: false).ConfigureAwait(false);
                                Volatile.Write(ref usingPollingFallback, 0);
                                Volatile.Write(ref activeSession, session);
                                Volatile.Write(ref activeDeviceId, session.DeviceId);
                                lastSessionFormat = session.Format;
                                Volatile.Write(ref rawFormat, session.Format);
                                Interlocked.Increment(ref deviceSwitchCount);
                                hasUndrainedAudio = false;
                                queuedZeroSamples = 0;
                                zerosToSkip = 0;
                                SetState(WindowsAudioSourceState.Running);
                                RaiseDiagnostics(CaptureDiagnosticsKind.DeviceSwitched, session.Format);
                                continue;
                            }
                        }

                        await DisposeActiveSessionAsync(session).ConfigureAwait(false);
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
                    long received = emittedSamples + pendingCount
                        + (hasUndrainedAudio ? session.Converter.PendingOutputCount : 0)
                        - zerosToSkip;

                    if (!inSilenceGap)
                    {
                        if (expectedNow - received < silenceThresholdSamples)
                        {
                            continue;
                        }

                        inSilenceGap = true;
                        if (hasUndrainedAudio)
                        {
                            ReadOnlyMemory<float> tail = session.Converter.DrainTailToMemory(out queuedZeroSamples);
                            hasUndrainedAudio = false;

                            if (zerosToSkip > 0 && tail.Length > 0)
                            {
                                int skip = Math.Min(zerosToSkip, tail.Length);
                                tail = tail.Slice(skip);
                                zerosToSkip -= skip;
                            }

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
            CleanupNonBlockingResources();
            CaptureSession? remaining = Interlocked.Exchange(ref activeSession, null);
            if (remaining is not null)
            {
                await DisposeSessionBoundedAsync(remaining).ConfigureAwait(false);
            }

            linkedCts?.Dispose();
            Volatile.Write(ref activeDeviceId, null);
            Volatile.Write(ref rawFormat, null);

            if (Volatile.Read(ref disposed) != 0)
            {
                SetState(WindowsAudioSourceState.Disposed);
            }
            else if (State is WindowsAudioSourceState.Running or WindowsAudioSourceState.SwitchingDevice)
            {
                SetState(WindowsAudioSourceState.Idle);
            }

            if (lastSessionFormat is not null)
            {
                RaiseDiagnostics(CaptureDiagnosticsKind.SessionStopped, lastSessionFormat);
            }

            Volatile.Write(ref reading, 0);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            Task? existing = Volatile.Read(ref disposalTask);
            return existing is null ? ValueTask.CompletedTask : new ValueTask(existing);
        }

        SetState(WindowsAudioSourceState.Disposed);
        try
        {
            disposalCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        CleanupNonBlockingResources();
        CaptureSession? sessionToDispose = Interlocked.Exchange(ref activeSession, null);
        if (sessionToDispose is null)
        {
            Volatile.Write(ref disposalTask, Task.CompletedTask);
            return ValueTask.CompletedTask;
        }

        Task task = DisposeSessionBoundedAsync(sessionToDispose);
        Volatile.Write(ref disposalTask, task);
        return new ValueTask(task);
    }

    internal void IncrementDroppedPackets() => Interlocked.Increment(ref droppedPackets);

    internal void IncrementDiscontinuityPackets() => Interlocked.Increment(ref discontinuityPackets);

    private async ValueTask<CaptureSession> OpenSwitchSessionWithRetryAsync(
        string? preferredDeviceId,
        Channel<byte> wakeSignal,
        long clockOrigin,
        CancellationToken linkedToken,
        bool usePollingSync)
    {
        int totalAttempts = 1 + Options.MaxConsecutiveSwitchRetries;
        string? targetId = preferredDeviceId;
        Exception? lastFailure = null;

        for (int attempt = 0; attempt < totalAttempts; attempt++)
        {
            if (Volatile.Read(ref disposed) != 0 || linkedToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(linkedToken);
            }

            try
            {
                return OpenAndStartSession(targetId, wakeSignal, clockOrigin, isSwitch: true, usePollingSync, linkedToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (AudioAccessDeniedException)
            {
                SetState(WindowsAudioSourceState.AccessDenied);
                throw;
            }
            catch (AudioFormatNotSupportedException)
            {
                SetState(WindowsAudioSourceState.Error);
                throw;
            }
            catch (Exception ex)
            {
                lastFailure = ex;
                if (attempt + 1 >= totalAttempts)
                {
                    break;
                }

                if (Options.SwitchRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(Options.SwitchRetryDelay, TimeProvider, linkedToken).ConfigureAwait(false);
                }

                if (Volatile.Read(ref disposed) != 0 || linkedToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(linkedToken);
                }

                // Pick up a newer default notification or re-resolve the default endpoint if the profile changed.
                lock (controlGate)
                {
                    if (hasDefaultChange)
                    {
                        targetId = pendingDefaultDeviceId;
                        hasDefaultChange = false;
                        pendingDefaultDeviceId = null;
                    }
                }

                if (string.IsNullOrWhiteSpace(targetId) || WindowsAudioErrorMapper.IsNotFound(ex))
                {
                    AudioDeviceInfo? currentDefault = TryGetDefaultFallback(deadDeviceId: string.Empty);
                    if (currentDefault is not null)
                    {
                        targetId = currentDefault.Id;
                    }
                }
            }
        }

        SetState(WindowsAudioSourceState.NoDevice);
        throw new AudioDeviceRemovedException(
            $"Failed to switch to the new default Windows {Flow} audio device after {totalAttempts} attempts.",
            lastFailure);
    }

    private CaptureSession OpenAndStartSession(
        string? deviceId,
        Channel<byte> wakeSignal,
        long clockOrigin,
        bool isSwitch,
        bool usePollingSync,
        CancellationToken linkedToken,
        bool disablePollingFallbackDetection = false)
    {
        if (Volatile.Read(ref disposed) != 0 || linkedToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(linkedToken);
        }

        try
        {
            return OpenAndStartClientOnce(
                deviceId,
                wakeSignal,
                clockOrigin,
                usePollingSync,
                forceNativeFormat: false,
                disablePollingFallbackDetection,
                linkedToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ConvertedFormatRejectedException)
        {
            // NAudio's WasapiRecorder defers IAudioClient::Initialize until StartRecording() (StartCapture()).
            // When a driver/APO rejects our converted stereo float32 request at start time, retry at most once
            // using the endpoint's native MixFormat (with BS.775 downmix in AudioResampler).
            try
            {
                return OpenAndStartClientOnce(
                    deviceId,
                    wakeSignal,
                    clockOrigin,
                    usePollingSync,
                    forceNativeFormat: true,
                    disablePollingFallbackDetection,
                    linkedToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception nativeEx)
            {
                if (isSwitch)
                {
                    throw WindowsAudioErrorMapper.Map(nativeEx, $"Switch Windows {Flow} audio device");
                }

                throw HandleFatalFailure(nativeEx, $"Open Windows {Flow} audio device");
            }
        }
        catch (Exception ex)
        {
            if (isSwitch)
            {
                throw WindowsAudioErrorMapper.Map(ex, $"Switch Windows {Flow} audio device");
            }

            throw HandleFatalFailure(ex, $"Open Windows {Flow} audio device");
        }
    }

    private CaptureSession OpenAndStartClientOnce(
        string? deviceId,
        Channel<byte> wakeSignal,
        long clockOrigin,
        bool usePollingSync,
        bool forceNativeFormat,
        bool disablePollingFallbackDetection,
        CancellationToken linkedToken)
    {
        if (Volatile.Read(ref disposed) != 0 || linkedToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(linkedToken);
        }

        IAudioCaptureClient? client = null;
        CaptureSession? session = null;
        bool usedConvertedFormat = false;
        try
        {
            client = RunWithoutSynchronizationContext(() =>
                forceNativeFormat && Backend is INativeFormatFallbackCaptureBackend nativeBackend
                    ? (Flow == AudioDeviceFlow.Render
                        ? nativeBackend.OpenLoopbackNativeFormat(deviceId, usePollingSync)
                        : nativeBackend.OpenMicrophoneNativeFormat(deviceId))
                    : (Flow == AudioDeviceFlow.Render
                        ? (usePollingSync && Backend is IPollingFallbackCaptureBackend pollingBackend
                            ? pollingBackend.OpenLoopbackPolling(deviceId)
                            : Backend.OpenLoopback(deviceId))
                        : Backend.OpenMicrophone(deviceId)));

            usedConvertedFormat = !forceNativeFormat
                && Backend is INativeFormatFallbackCaptureBackend
                && client is IFormatConversionAwareCaptureClient aware
                && aware.UsesConvertedFormat;

            if (Volatile.Read(ref disposed) != 0 || linkedToken.IsCancellationRequested)
            {
                client.Dispose();
                client = null;
                throw new OperationCanceledException(linkedToken);
            }

            session = new CaptureSession(
                this,
                client,
                wakeSignal,
                TimeProvider,
                clockOrigin,
                Options.PacketQueueCapacity,
                usePollingSync,
                disablePollingFallbackDetection);
            client = null; // Ownership transferred to session.

            session.Start();

            if (Volatile.Read(ref disposed) != 0 || linkedToken.IsCancellationRequested)
            {
                session.Dispose();
                session = null;
                throw new OperationCanceledException(linkedToken);
            }

            return session;
        }
        catch (Exception ex) when (usedConvertedFormat && IsFormatNotSupportedFailure(ex))
        {
            session?.Dispose();
            client?.Dispose();
            throw new ConvertedFormatRejectedException(ex);
        }
        catch
        {
            session?.Dispose();
            client?.Dispose();
            throw;
        }
    }

    private static bool IsFormatNotSupportedFailure(Exception ex) =>
        ex is AudioFormatNotSupportedException
        || (ex is COMException com && com.HResult == WindowsAudioErrorMapper.AudclntEUnsupportedFormat)
        || (ex.InnerException is COMException innerCom && innerCom.HResult == WindowsAudioErrorMapper.AudclntEUnsupportedFormat);

    private sealed class ConvertedFormatRejectedException(Exception inner)
        : Exception(inner.Message, inner);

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

    private Task DisposeActiveSessionAsync(CaptureSession session)
    {
        Interlocked.CompareExchange(ref activeSession, null, session);
        return DisposeSessionBoundedAsync(session);
    }

    private async Task DisposeSessionBoundedAsync(CaptureSession session)
    {
        Task disposeWork = Task.Run(session.Dispose);
        using var timeoutCts = new CancellationTokenSource();
        Task timeoutTask = Task.Delay(Options.DisposeTimeout, TimeProvider, timeoutCts.Token);
        Task finished = await Task.WhenAny(disposeWork, timeoutTask).ConfigureAwait(false);
        if (ReferenceEquals(finished, disposeWork))
        {
            timeoutCts.Cancel();
            try
            {
                await disposeWork.ConfigureAwait(false);
            }
            catch
            {
                // Teardown errors during disposal must not escape.
            }

            return;
        }

        // Observe any eventual exception from a wedged driver teardown thread.
        _ = disposeWork.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CleanupNonBlockingResources()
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
            pollingFallbackRequested = false;
            stopException = null;
        }

        Volatile.Write(ref tickPending, 0);
    }

    private bool TryConsumeControlEvent(
        out bool defaultChanged,
        out string? nextDefaultId,
        out bool removed,
        out bool stopped,
        out bool pollingFallback,
        out Exception? stoppedError)
    {
        lock (controlGate)
        {
            defaultChanged = hasDefaultChange;
            nextDefaultId = pendingDefaultDeviceId;
            removed = deviceRemoved;
            stopped = captureStopped;
            pollingFallback = pollingFallbackRequested;
            stoppedError = stopException;

            hasDefaultChange = false;
            pendingDefaultDeviceId = null;
            deviceRemoved = false;
            captureStopped = false;
            pollingFallbackRequested = false;
            stopException = null;
        }

        return defaultChanged || removed || stopped || pollingFallback;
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

    private void OnPollingFallbackRequested(CaptureSession session)
    {
        if (!ReferenceEquals(Volatile.Read(ref activeSession), session))
        {
            return;
        }

        lock (controlGate)
        {
            pollingFallbackRequested = true;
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
            if (state == WindowsAudioSourceState.Disposed || state == next)
            {
                return;
            }

            state = next;
        }

        RaiseStateChanged(next);
    }

    private void RaiseStateChanged(WindowsAudioSourceState next)
    {
        Action<WindowsAudioSourceState>? handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<WindowsAudioSourceState>)handler)(next);
            }
            catch
            {
                // Subscriber exceptions must never break capture teardown, DisposeAsync, or finally.
            }
        }
    }

    private void RecordDiscontinuityGap(long gapSamples)
    {
        Interlocked.Add(ref discontinuityGapSamples, gapSamples);
        long current = Volatile.Read(ref maxDiscontinuityGapSamples);
        while (gapSamples > current)
        {
            long observed = Interlocked.CompareExchange(ref maxDiscontinuityGapSamples, gapSamples, current);
            if (observed == current)
            {
                break;
            }

            current = observed;
        }
    }

    private void RaiseDiagnostics(CaptureDiagnosticsKind kind, CaptureWaveFormat? format)
    {
        Action<CaptureDiagnosticsEvent>? handlers = DiagnosticsUpdated;
        if (handlers is null)
        {
            return;
        }

        var snapshot = new CaptureDiagnosticsEvent(
            kind,
            format,
            DroppedPackets,
            SynthesizedSilenceFrames,
            DiscontinuityPackets,
            DeviceSwitchCount,
            UsingPollingFallback,
            DiscontinuityGapMs,
            MaxDiscontinuityGapMs);

        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<CaptureDiagnosticsEvent>)handler)(snapshot);
            }
            catch
            {
                // Subscriber exceptions must never break capture or teardown.
            }
        }
    }

    private static T RunWithoutSynchronizationContext<T>(Func<T> action)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        if (previous is null)
        {
            return action();
        }

        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return action();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private long ElapsedSamples(long startTimestamp, long endTimestamp)
    {
        TimeSpan elapsed = TimeProvider.GetElapsedTime(startTimestamp, endTimestamp);
        return elapsed <= TimeSpan.Zero ? 0 : DurationToSamples(elapsed);
    }

    private static long DurationToSamples(TimeSpan duration) =>
        duration <= TimeSpan.Zero ? 0 : TicksToSamples(duration.Ticks);

    private static long TicksToSamples(long ticks) =>
        ticks <= 0 ? 0 : (long)(ticks * (double)AudioFormat.CaptionSampleRate / TimeSpan.TicksPerSecond);

    private sealed class CaptureSession : IDisposable
    {
        private const long MaxQpcLeadTicks = TimeSpan.TicksPerMillisecond * 500;
        private const long MaxQpcLagTicks = TimeSpan.TicksPerSecond * 10;

        private readonly WindowsAudioSourceBase owner;
        private readonly IAudioCaptureClient client;
        private readonly Channel<byte> wakeSignal;
        private readonly TimeProvider timeProvider;
        private readonly long clockOrigin;
        private readonly PacketPool pool;
        private readonly BoundedPacketQueue packetQueue;
        private readonly Lock queueGate = new();
        private readonly int blockAlign;
        private readonly double ticksPerInputFrame100Ns;
        private readonly AudioPacketHandler onDataAvailable;
        private readonly Action<Exception?> onCaptureStopped;
        private int active = 1;
        private int disposed;
        private bool droppedSinceLastRead;
        private bool droppedRentBeforeNextWrite;

        // Event-sync discontinuity timeout detector (single WASAPI callback thread).
        private int consecutiveTimedDiscontinuities;
        private long lastDiscontinuityArrivalTicks;
        private bool pollingFallbackSignaled;

        // WASAPI QPC capture-timestamp anchoring (touched only on the single WASAPI capture callback thread).
        private bool hasQpcAnchor;
        private long qpcOffsetTicks;
        private long lastQpcTicks;

        public CaptureSession(
            WindowsAudioSourceBase owner,
            IAudioCaptureClient client,
            Channel<byte> wakeSignal,
            TimeProvider timeProvider,
            long clockOrigin,
            int queueCapacity,
            bool isPollingFallback,
            bool disablePollingFallbackDetection = false)
        {
            this.owner = owner;
            this.client = client;
            this.wakeSignal = wakeSignal;
            this.timeProvider = timeProvider;
            this.clockOrigin = clockOrigin;
            IsPollingFallback = isPollingFallback;
            pollingFallbackSignaled = disablePollingFallbackDetection;
            Format = client.Format;
            blockAlign = Format.BlockAlign;
            ticksPerInputFrame100Ns = (double)TimeSpan.TicksPerSecond / Format.SampleRate;
            Converter = new CaptureFormatConverter(Format);

            // Queue holds at most queueCapacity chunks + 1 read by consumer + 1 rented by callback.
            pool = new PacketPool(Format, queueCapacity + 2);
            packetQueue = new BoundedPacketQueue(queueCapacity);

            onDataAvailable = HandleDataAvailable;
            onCaptureStopped = HandleCaptureStopped;
        }

        public string DeviceId => client.DeviceId;

        public bool IsPollingFallback { get; }

        public CaptureWaveFormat Format { get; }

        public CaptureFormatConverter Converter { get; }

        public void Start()
        {
            client.DataAvailable += onDataAvailable;
            client.CaptureStopped += onCaptureStopped;
            client.StartCapture();
        }

        public bool TryReadPacket(out CapturedPacket packet)
        {
            bool hasPacket;
            bool hadDrop = false;
            lock (queueGate)
            {
                hasPacket = packetQueue.TryRead(out packet);
                if (hasPacket && droppedSinceLastRead)
                {
                    hadDrop = true;
                    droppedSinceLastRead = false;
                }
            }

            if (hasPacket && hadDrop && !packet.IsDiscontinuity)
            {
                packet = packet with { IsDiscontinuity = true };
            }

            return hasPacket;
        }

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
            if (Volatile.Read(ref active) == 0 || data.IsEmpty)
            {
                return;
            }

            int usableBytes = data.Length - (data.Length % blockAlign);
            if (usableBytes == 0)
            {
                return;
            }

            bool isSilent = (flags & AudioPacketFlags.Silent) != 0;
            bool isDiscontinuity = (flags & AudioPacketFlags.DataDiscontinuity) != 0;
            bool hasTimestampError = (flags & AudioPacketFlags.TimestampError) != 0;

            long nowRelativeTicks = timeProvider.GetElapsedTime(clockOrigin, timeProvider.GetTimestamp()).Ticks;

            if (isDiscontinuity)
            {
                owner.IncrementDiscontinuityPackets();
                if (owner.Flow == AudioDeviceFlow.Render && !IsPollingFallback && !pollingFallbackSignaled)
                {
                    if (consecutiveTimedDiscontinuities == 0)
                    {
                        consecutiveTimedDiscontinuities = 1;
                        lastDiscontinuityArrivalTicks = nowRelativeTicks;
                    }
                    else
                    {
                        long intervalTicks = nowRelativeTicks - lastDiscontinuityArrivalTicks;
                        if (intervalTicks >= PollingFallbackMinIntervalTicks
                            && intervalTicks <= PollingFallbackMaxIntervalTicks)
                        {
                            consecutiveTimedDiscontinuities++;
                            lastDiscontinuityArrivalTicks = nowRelativeTicks;
                        }
                        else
                        {
                            consecutiveTimedDiscontinuities = 1;
                            lastDiscontinuityArrivalTicks = nowRelativeTicks;
                        }
                    }

                    if (consecutiveTimedDiscontinuities >= PollingFallbackDiscontinuityThreshold)
                    {
                        pollingFallbackSignaled = true;
                        owner.OnPollingFallbackRequested(this);
                    }
                }
            }
            else
            {
                consecutiveTimedDiscontinuities = 0;
                lastDiscontinuityArrivalTicks = 0;
            }

            int totalInputFrames = usableBytes / blockAlign;
            long packetDurationTicks = (long)Math.Round(totalInputFrames * ticksPerInputFrame100Ns);
            long packetStartTicks = ResolvePacketStartTicks(
                nowRelativeTicks,
                packetDurationTicks,
                captureTimestampTicks,
                hasTimestampError);

            int offset = 0;
            bool enqueuedAny = false;

            while (offset < usableBytes)
            {
                int chunkLength = Math.Min(usableBytes - offset, pool.ChunkSize);
                if (!pool.TryRent(out byte[]? buffer))
                {
                    owner.IncrementDroppedPackets();
                    droppedRentBeforeNextWrite = true;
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
                long chunkEndTicks = packetStartTicks + (long)Math.Round(chunkEndFrame * ticksPerInputFrame100Ns);
                bool chunkDiscontinuity = (offset == 0 && isDiscontinuity) || droppedRentBeforeNextWrite;
                droppedRentBeforeNextWrite = false;

                var packet = new CapturedPacket(buffer, chunkLength, chunkEndTicks, chunkDiscontinuity);
                bool written;
                bool droppedOldest;
                CapturedPacket dropped;
                lock (queueGate)
                {
                    written = packetQueue.TryWrite(in packet, out droppedOldest, out dropped);
                    if (droppedOldest)
                    {
                        droppedSinceLastRead = true;
                    }
                }

                if (!written)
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

        private long ResolvePacketStartTicks(
            long nowRelativeTicks,
            long packetDurationTicks,
            long captureTimestampTicks,
            bool hasTimestampError)
        {
            long fallbackStart = nowRelativeTicks - packetDurationTicks;
            if (captureTimestampTicks <= 0 || hasTimestampError)
            {
                return fallbackStart;
            }

            if (!hasQpcAnchor)
            {
                hasQpcAnchor = true;
                qpcOffsetTicks = fallbackStart - captureTimestampTicks;
                lastQpcTicks = captureTimestampTicks;
                return fallbackStart;
            }

            if (captureTimestampTicks < lastQpcTicks)
            {
                // Driver reported a non-monotonic QPC value; fall back cleanly and re-anchor.
                qpcOffsetTicks = fallbackStart - captureTimestampTicks;
                lastQpcTicks = captureTimestampTicks;
                return fallbackStart;
            }

            long mappedStart = captureTimestampTicks + qpcOffsetTicks;
            long mappedEnd = mappedStart + packetDurationTicks;
            if (mappedEnd > nowRelativeTicks + MaxQpcLeadTicks || mappedEnd < nowRelativeTicks - MaxQpcLagTicks)
            {
                // Out-of-bounds QPC discontinuity (e.g. driver reset or sleep jump); re-anchor safely.
                qpcOffsetTicks = fallbackStart - captureTimestampTicks;
                lastQpcTicks = captureTimestampTicks;
                return fallbackStart;
            }

            lastQpcTicks = captureTimestampTicks;
            return mappedStart;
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
