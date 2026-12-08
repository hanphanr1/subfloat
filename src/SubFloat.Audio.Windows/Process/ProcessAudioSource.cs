using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SubFloat.Core.Audio;

namespace SubFloat.Audio.Windows.Process;

/// <summary>
/// Captures audio from a specific Windows application process tree (including its child processes) via
/// WASAPI process loopback (<c>WasapiRecorder.CreateProcessLoopbackAsync</c>) and outputs 16 kHz mono
/// float32 20 ms <see cref="AudioFrame"/>s.
/// </summary>
/// <remarks>
/// <para>
/// Requires Windows 10 version 2004 (build 19041) or later. Use <see cref="ProcessLoopbackCapabilities.Current"/> or
/// <see cref="TryCreate(int, string?, TimeProvider?, WindowsAudioSourceOptions?)"/> to obtain a typed
/// unsupported result without throwing on older OS builds.
/// </para>
/// <para>
/// Bounds: reuses LC-24's fixed <see cref="PacketPool"/> (<see cref="WindowsAudioSourceOptions.PacketQueueCapacity"/> + 2
/// buffers of ≤ 32 KiB) and pre-allocated drop-oldest <see cref="BoundedPacketQueue"/>. The WASAPI callback
/// never blocks and performs zero per-packet allocations. Target process exit is detected via an OS kernel
/// wait handle (0% idle CPU, no polling timers); remaining buffered audio is drained and flushed before
/// transitioning to <see cref="ProcessAudioSourceState.SourceEnded"/> and completing <see cref="ReadFramesAsync"/>
/// cleanly so the caption pipeline also enters <c>SourceEnded</c>.
/// </para>
/// </remarks>
public sealed class ProcessAudioSource : IAudioSource
{
    private const int MinDiscontinuityGapSamples = AudioFormat.CaptionSampleRate / 200; // 5 ms

    private static readonly float[] SilenceFrame = new float[AudioFormat.CaptionFrameSize];

    private readonly IProcessLoopbackBackend backend;
    private readonly TimeProvider timeProvider;
    private readonly Lock stateGate = new();
    private readonly Lock controlGate = new();
    private readonly CancellationTokenSource disposalCts = new();
    private readonly long silenceThresholdSamples;
    private readonly long maxGapSamples;

    private ProcessAudioSourceState state = ProcessAudioSourceState.Idle;
    private CaptureWaveFormat? rawFormat;
    private int reading;
    private int disposed;
    private Task? disposalTask;
    private long droppedPackets;
    private long synthesizedSilenceFrames;
    private long discontinuityPackets;
    private long discontinuityGapSamples;
    private long maxDiscontinuityGapSamples;

    // Active run resources tracked for immediate cleanup on cancellation, target exit, or concurrent DisposeAsync.
    private CaptureSession? activeSession;
    private IProcessExitMonitor? activeExitMonitor;
    private ITimer? activeSilenceTimer;
    private Channel<byte>? activeWakeSignal;

    // Coalesced control signals written by exit-monitor / capture-stop callbacks under controlGate.
    private bool processExited;
    private bool captureStopped;
    private Exception? stopException;
    private int tickPending;

    public ProcessAudioSource(
        int targetProcessId,
        string? targetProcessName = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null)
        : this(NaudioProcessLoopbackBackend.Instance, targetProcessId, targetProcessName, timeProvider, options)
    {
    }

    internal ProcessAudioSource(
        IProcessLoopbackBackend backend,
        int targetProcessId,
        string? targetProcessName = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetProcessId, 0);

        Options = options ?? new WindowsAudioSourceOptions();
        Options.Validate();

        this.backend = backend;
        TargetProcessId = targetProcessId;
        TargetProcessName = string.IsNullOrWhiteSpace(targetProcessName) ? null : targetProcessName.Trim();
        this.timeProvider = timeProvider ?? TimeProvider.System;

        silenceThresholdSamples = DurationToSamples(Options.SilenceThreshold);
        maxGapSamples = Math.Max(AudioFormat.CaptionFrameSize, DurationToSamples(Options.MaxGapSynthesis));
    }

    public int TargetProcessId { get; }

    public string? TargetProcessName { get; }

    public WindowsAudioSourceOptions Options { get; }

    public ProcessAudioSourceState State
    {
        get
        {
            lock (stateGate)
            {
                return state;
            }
        }
    }

    public CaptureWaveFormat? RawFormat => Volatile.Read(ref rawFormat);

    public long DroppedPackets => Interlocked.Read(ref droppedPackets);

    public long SynthesizedSilenceFrames => Interlocked.Read(ref synthesizedSilenceFrames);

    public long DiscontinuityPackets => Interlocked.Read(ref discontinuityPackets);

    /// <summary>Total gap duration (ms) synthesized after discontinuity packets.</summary>
    public long DiscontinuityGapMs => Interlocked.Read(ref discontinuityGapSamples) * 1_000 / AudioFormat.CaptionSampleRate;

    /// <summary>Maximum single gap duration (ms) synthesized after a discontinuity packet.</summary>
    public long MaxDiscontinuityGapMs => Interlocked.Read(ref maxDiscontinuityGapSamples) * 1_000 / AudioFormat.CaptionSampleRate;

    /// <summary>
    /// Raised outside internal locks whenever <see cref="State"/> transitions. Because callbacks run
    /// outside the state lock, concurrent transitions may arrive out of order; handlers should read
    /// <see cref="State"/> to observe the authoritative current state.
    /// </summary>
    public event Action<ProcessAudioSourceState>? StateChanged;

    /// <summary>
    /// Raised outside internal locks on session open and stop with privacy-safe format and health counters.
    /// </summary>
    public event Action<CaptureDiagnosticsEvent>? DiagnosticsUpdated;

    /// <summary>
    /// Checks OS build support before creating a <see cref="ProcessAudioSource"/>, returning a typed
    /// <see cref="ProcessAudioSourceCreationStatus.Unsupported"/> result on older Windows builds without
    /// throwing or opening any OS handles.
    /// </summary>
    public static ProcessAudioSourceCreationResult TryCreate(
        int targetProcessId,
        string? targetProcessName = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null) =>
        TryCreate(NaudioProcessLoopbackBackend.Instance, targetProcessId, targetProcessName, timeProvider, options);

    internal static ProcessAudioSourceCreationResult TryCreate(
        IProcessLoopbackBackend backend,
        int targetProcessId,
        string? targetProcessName = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetProcessId, 0);

        WindowsAudioSourceOptions effectiveOptions = options ?? new WindowsAudioSourceOptions();
        effectiveOptions.Validate();

        ProcessLoopbackCapability capability = backend.GetCapability();
        if (!capability.IsSupported)
        {
            return new ProcessAudioSourceCreationResult(
                ProcessAudioSourceCreationStatus.Unsupported,
                Source: null,
                capability);
        }

        var source = new ProcessAudioSource(
            backend,
            targetProcessId,
            targetProcessName,
            timeProvider,
            effectiveOptions);
        return new ProcessAudioSourceCreationResult(
            ProcessAudioSourceCreationStatus.Created,
            source,
            capability);
    }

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

            // 1. OS build capability check before touching any process handle or COM audio interface.
            ProcessLoopbackCapability capability = backend.GetCapability();
            if (!capability.IsSupported)
            {
                SetState(ProcessAudioSourceState.Unsupported);
                throw new ProcessLoopbackUnsupportedException(capability);
            }

            // 2. Attach event-driven OS exit watcher to the target process.
            ProcessWatchAttachResult watchResult;
            try
            {
                watchResult = backend.TryWatchProcessExit(TargetProcessId);
            }
            catch (Exception ex) when (WindowsAudioErrorMapper.IsAccessDenied(ex))
            {
                SetState(ProcessAudioSourceState.ElevatedTarget);
                throw CreateElevatedException(ex);
            }
            catch (Exception ex)
            {
                SetState(ProcessAudioSourceState.Error);
                throw WindowsAudioErrorMapper.Map(ex, $"Monitor target process {TargetProcessId}");
            }

            if (watchResult.Status == ProcessWatchAttachStatus.AlreadyExited)
            {
                SetState(ProcessAudioSourceState.SourceEnded);
                yield break;
            }

            if (watchResult.Status == ProcessWatchAttachStatus.AccessDenied)
            {
                SetState(ProcessAudioSourceState.ElevatedTarget);
                throw CreateElevatedException(innerException: null);
            }

            IProcessExitMonitor exitMonitor = watchResult.Monitor!;
            Volatile.Write(ref activeExitMonitor, exitMonitor);

            var wakeSignal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            Volatile.Write(ref activeWakeSignal, wakeSignal);

            ResetControlFlags();
            exitMonitor.ProcessExited += OnTargetProcessExited;

            // Handle the narrow window where the target exited between OpenProcess and event subscription.
            if (exitMonitor.HasExited)
            {
                SetState(ProcessAudioSourceState.SourceEnded);
                yield break;
            }

            // 3. Open and start WASAPI process loopback capture (with SynchronizationContext cleared).
            long clockOrigin = timeProvider.GetTimestamp();
            CaptureSession? session = await OpenAndStartSessionAsync(
                capability,
                exitMonitor,
                wakeSignal,
                clockOrigin,
                linkedToken).ConfigureAwait(false);
            if (session is null)
            {
                SetState(ProcessAudioSourceState.SourceEnded);
                yield break;
            }

            Volatile.Write(ref activeSession, session);
            lastSessionFormat = session.Format;
            Volatile.Write(ref rawFormat, session.Format);
            SetState(ProcessAudioSourceState.Running);
            RaiseDiagnostics(CaptureDiagnosticsKind.SessionOpened, session.Format);

            // Re-check exit in case the process terminated while activation was finishing.
            if (exitMonitor.HasExited)
            {
                OnTargetProcessExited();
            }

            if (Options.SynthesizeSilence)
            {
                ITimer timer = timeProvider.CreateTimer(
                    static state => ((ProcessAudioSource)state!).SignalSilenceTick(),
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

            while (await wakeSignal.Reader.WaitToReadAsync(linkedToken).ConfigureAwait(false))
            {
                while (wakeSignal.Reader.TryRead(out _))
                {
                }

                // 1. Drain buffered packets first so no audio is dropped ahead of target exit or silence ticks.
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
                                zerosToSkip += (int)Math.Min(queuedZeroSamples, -silenceNeeded);
                            }
                        }
                        else if (packet.IsDiscontinuity && hasUndrainedAudio)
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

                    long receivedAfterPacket = emittedSamples + pendingCount
                        + (hasUndrainedAudio ? session.Converter.PendingOutputCount : 0)
                        - zerosToSkip;
                    clockBiasSamples = receivedAfterPacket - elapsedAtPacketSamples;
                }

                // 2. Handle target process exit or capture stop events.
                if (TryConsumeControlEvent(out bool targetExited, out bool stopped, out Exception? stoppedError))
                {
                    if (Volatile.Read(ref disposed) != 0)
                    {
                        linkedToken.ThrowIfCancellationRequested();
                    }

                    if (targetExited || exitMonitor.HasExited)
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
                        }

                        ReadOnlyMemory<float> flushed = session.Converter.FlushToMemory();
                        int flushOffset = 0;
                        while (flushOffset < flushed.Length)
                        {
                            int copy = Math.Min(flushed.Length - flushOffset, AudioFormat.CaptionFrameSize - pendingCount);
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

                        // Pad any trailing partial frame with silence so the final word is never truncated.
                        if (pendingCount > 0)
                        {
                            pendingFrame.AsSpan(pendingCount).Clear();
                            var finalFrame = new AudioFrame(AudioFormat.Caption, pendingFrame, emittedSamples);
                            emittedSamples += AudioFormat.CaptionFrameSize;
                            pendingCount = 0;
                            yield return finalFrame;
                        }

                        await DisposeActiveSessionAsync(session).ConfigureAwait(false);
                        CleanupNonBlockingResources();
                        SetState(ProcessAudioSourceState.SourceEnded);
                        yield break;
                    }

                    if (stopped)
                    {
                        await DisposeActiveSessionAsync(session).ConfigureAwait(false);

                        // Re-check exit synchronously after stopping in case NAudio's RecordingStopped
                        // arrived slightly ahead of the target process handle signaling exit.
                        if (exitMonitor.HasExited || HasPendingProcessExit())
                        {
                            CleanupNonBlockingResources();
                            SetState(ProcessAudioSourceState.SourceEnded);
                            yield break;
                        }

                        if (stoppedError is not null && WindowsAudioErrorMapper.IsAccessDenied(stoppedError))
                        {
                            SetState(ProcessAudioSourceState.ElevatedTarget);
                            throw CreateElevatedException(stoppedError);
                        }

                        SetState(ProcessAudioSourceState.Error);
                        throw WindowsAudioErrorMapper.Map(
                            stoppedError ?? new InvalidOperationException("Process loopback capture stopped unexpectedly."),
                            $"Capture audio from process {TargetProcessId}");
                    }
                }

                // 3. Clock-driven silence synthesis when capture packets pause past SilenceThreshold.
                if (Options.SynthesizeSilence && Interlocked.Exchange(ref tickPending, 0) != 0)
                {
                    long now = timeProvider.GetTimestamp();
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
            Volatile.Write(ref rawFormat, null);

            if (Volatile.Read(ref disposed) != 0)
            {
                SetState(ProcessAudioSourceState.Disposed);
            }
            else if (State == ProcessAudioSourceState.Running)
            {
                SetState(ProcessAudioSourceState.Idle);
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

        SetState(ProcessAudioSourceState.Disposed);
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

    private async Task<CaptureSession?> OpenAndStartSessionAsync(
        ProcessLoopbackCapability capability,
        IProcessExitMonitor exitMonitor,
        Channel<byte> wakeSignal,
        long clockOrigin,
        CancellationToken linkedToken)
    {
        if (Volatile.Read(ref disposed) != 0 || linkedToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(linkedToken);
        }

        IAudioCaptureClient? client = null;
        CaptureSession? session = null;
        try
        {
            client = await RunWithoutSynchronizationContextAsync(
                () => backend.OpenProcessLoopbackAsync(TargetProcessId, linkedToken)).ConfigureAwait(false);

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
                timeProvider,
                clockOrigin,
                Options.PacketQueueCapacity);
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
        catch (OperationCanceledException)
        {
            session?.Dispose();
            client?.Dispose();
            throw;
        }
        catch (ElevatedProcessCaptureException)
        {
            session?.Dispose();
            client?.Dispose();
            SetState(ProcessAudioSourceState.ElevatedTarget);
            throw;
        }
        catch (Exception ex) when (WindowsAudioErrorMapper.IsAccessDenied(ex))
        {
            session?.Dispose();
            client?.Dispose();
            SetState(ProcessAudioSourceState.ElevatedTarget);
            throw CreateElevatedException(ex);
        }
        catch (ProcessLoopbackUnsupportedException ex)
        {
            session?.Dispose();
            client?.Dispose();

            if (exitMonitor.HasExited && ex.HResult == WindowsAudioErrorMapper.EInvalidArg)
            {
                return null;
            }

            SetState(ProcessAudioSourceState.Unsupported);
            throw;
        }
        catch (Exception ex) when (ProcessLoopbackCapabilities.IsActivationUnsupported(ex))
        {
            session?.Dispose();
            client?.Dispose();

            if (exitMonitor.HasExited && ex.HResult == WindowsAudioErrorMapper.EInvalidArg)
            {
                return null;
            }

            SetState(ProcessAudioSourceState.Unsupported);
            throw new ProcessLoopbackUnsupportedException(
                ProcessLoopbackCapabilities.CreateRuntimeUnsupported(capability.DetectedOsVersion, ex.HResult),
                innerException: ex);
        }
        catch (Exception ex)
        {
            session?.Dispose();
            client?.Dispose();

            if (exitMonitor.HasExited)
            {
                return null;
            }

            SetState(ProcessAudioSourceState.Error);
            throw WindowsAudioErrorMapper.Map(ex, $"Open Windows process loopback for PID {TargetProcessId}");
        }
    }

    private ElevatedProcessCaptureException CreateElevatedException(Exception? innerException) =>
        new(
            TargetProcessId,
            TargetProcessName,
            innerException: innerException,
            hResult: innerException?.HResult);

    private Task DisposeActiveSessionAsync(CaptureSession session)
    {
        Interlocked.CompareExchange(ref activeSession, null, session);
        return DisposeSessionBoundedAsync(session);
    }

    private async Task DisposeSessionBoundedAsync(CaptureSession session)
    {
        Task disposeWork = Task.Run(session.Dispose);
        using var timeoutCts = new CancellationTokenSource();
        Task timeoutTask = Task.Delay(Options.DisposeTimeout, timeProvider, timeoutCts.Token);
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

        _ = disposeWork.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CleanupNonBlockingResources()
    {
        Interlocked.Exchange(ref activeSilenceTimer, null)?.Dispose();

        IProcessExitMonitor? monitor = Interlocked.Exchange(ref activeExitMonitor, null);
        if (monitor is not null)
        {
            monitor.ProcessExited -= OnTargetProcessExited;
            monitor.Dispose();
        }

        Interlocked.Exchange(ref activeWakeSignal, null)?.Writer.TryComplete();
    }

    private void ResetControlFlags()
    {
        lock (controlGate)
        {
            processExited = false;
            captureStopped = false;
            stopException = null;
        }

        Volatile.Write(ref tickPending, 0);
    }

    private bool TryConsumeControlEvent(
        out bool targetExited,
        out bool stopped,
        out Exception? stoppedError)
    {
        lock (controlGate)
        {
            targetExited = processExited;
            stopped = captureStopped;
            stoppedError = stopException;

            processExited = false;
            captureStopped = false;
            stopException = null;
        }

        return targetExited || stopped;
    }

    private bool HasPendingProcessExit()
    {
        lock (controlGate)
        {
            return processExited;
        }
    }

    private void OnTargetProcessExited()
    {
        lock (controlGate)
        {
            processExited = true;
        }

        SignalWake();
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

    private void SetState(ProcessAudioSourceState next)
    {
        lock (stateGate)
        {
            if (state == ProcessAudioSourceState.Disposed || state == next)
            {
                return;
            }

            state = next;
        }

        RaiseStateChanged(next);
    }

    private void RaiseStateChanged(ProcessAudioSourceState next)
    {
        Action<ProcessAudioSourceState>? handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<ProcessAudioSourceState>)handler)(next);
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
            DeviceSwitchCount: 0,
            UsingPollingFallback: false,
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

    private static Task<T> RunWithoutSynchronizationContextAsync<T>(Func<Task<T>> action)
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
        TimeSpan elapsed = timeProvider.GetElapsedTime(startTimestamp, endTimestamp);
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

        private readonly ProcessAudioSource owner;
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

        private bool hasQpcAnchor;
        private long qpcOffsetTicks;
        private long lastQpcTicks;

        public CaptureSession(
            ProcessAudioSource owner,
            IAudioCaptureClient client,
            Channel<byte> wakeSignal,
            TimeProvider timeProvider,
            long clockOrigin,
            int queueCapacity)
        {
            this.owner = owner;
            this.client = client;
            this.wakeSignal = wakeSignal;
            this.timeProvider = timeProvider;
            this.clockOrigin = clockOrigin;
            Format = client.Format;
            blockAlign = Format.BlockAlign;
            ticksPerInputFrame100Ns = (double)TimeSpan.TicksPerSecond / Format.SampleRate;
            Converter = new CaptureFormatConverter(Format);

            pool = new PacketPool(Format, queueCapacity + 2);
            packetQueue = new BoundedPacketQueue(queueCapacity);

            onDataAvailable = HandleDataAvailable;
            onCaptureStopped = HandleCaptureStopped;
        }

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
                // Ignore COM errors when stopping an invalidated or exited-process loopback stream.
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

            if (isDiscontinuity)
            {
                owner.IncrementDiscontinuityPackets();
            }

            long nowRelativeTicks = timeProvider.GetElapsedTime(clockOrigin, timeProvider.GetTimestamp()).Ticks;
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
                qpcOffsetTicks = fallbackStart - captureTimestampTicks;
                lastQpcTicks = captureTimestampTicks;
                return fallbackStart;
            }

            long mappedStart = captureTimestampTicks + qpcOffsetTicks;
            long mappedEnd = mappedStart + packetDurationTicks;
            if (mappedEnd > nowRelativeTicks + MaxQpcLeadTicks || mappedEnd < nowRelativeTicks - MaxQpcLagTicks)
            {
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
