using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SubFloat.Audio.Windows.Process;

/// <summary>
/// Production NAudio + Win32 backend for Windows audio-session enumeration and per-application process
/// loopback capture. Every COM wrapper (<see cref="MMDeviceEnumerator"/>, <see cref="MMDeviceCollection"/>,
/// <see cref="MMDevice"/>, <see cref="SessionCollection"/>, <see cref="AudioSessionControl"/>,
/// <see cref="WasapiRecorder"/>) and Win32 handle (<see cref="SafeWaitHandle"/>,
/// <see cref="SafeAccessTokenHandle"/>, <see cref="System.Diagnostics.Process"/>) is deterministically
/// disposed on every normal, error, and cancellation path.
/// </summary>
internal sealed class NaudioProcessLoopbackBackend : IProcessLoopbackBackend, IProcessAudioSessionProvider
{
    private const int ProcessLoopbackBufferMilliseconds = 100;
    private const string MmcssAudioTask = "Audio";

    public static NaudioProcessLoopbackBackend Instance { get; } = new();

    private NaudioProcessLoopbackBackend()
    {
    }

    public ProcessLoopbackCapability GetCapability() => ProcessLoopbackCapabilities.Current;

    public IReadOnlyList<RawAudioSession> EnumerateRawSessions()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var results = new List<RawAudioSession>();

            for (int i = 0; i < devices.Count; i++)
            {
                using MMDevice device = devices[i];
                try
                {
                    AudioSessionManager manager = device.AudioSessionManager;
                    // Dispose SessionCollection eagerly (idempotent with AudioSessionManager.Dispose in NAudio 3.3.0).
                    using SessionCollection sessions = manager.Sessions;
                    int count = sessions.Count;
                    for (int j = 0; j < count; j++)
                    {
                        try
                        {
                            using AudioSessionControl control = sessions[j];
                            uint rawPid = control.GetProcessID;
                            if (rawPid > int.MaxValue)
                            {
                                continue;
                            }

                            bool isSystemSounds = control.IsSystemSoundsSession;
                            AudioSessionActivityState state = MapSessionState(control.State);
                            string? displayName = control.DisplayName;
                            results.Add(new RawAudioSession((int)rawPid, displayName, state, isSystemSounds));
                        }
                        catch (Exception ex) when (ex is COMException or InvalidCastException or ObjectDisposedException)
                        {
                            // A transient or non-standard session vanished or failed QI mid-enumeration; skip and continue.
                        }
                    }
                }
                catch (COMException)
                {
                    // Skip endpoints that do not expose session management or disappeared mid-enumeration.
                }
            }

            return results;
        }
        catch (COMException ex) when (ex.HResult == WindowsAudioErrorMapper.ENotFound)
        {
            return [];
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            throw WindowsAudioErrorMapper.Map(ex, "Enumerate Windows audio sessions");
        }
    }

    public ProcessMetadata QueryProcessMetadata(int processId)
    {
        if (processId <= 0)
        {
            return new ProcessMetadata(processId, Exists: false, null, null, IsElevated: false, AccessDenied: false);
        }

        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(processId);

            bool accessDenied = false;
            bool isElevated = false;
            try
            {
                if (process.HasExited)
                {
                    return new ProcessMetadata(processId, Exists: false, null, null, IsElevated: false, AccessDenied: false);
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == Win32Native.ErrorAccessDenied)
            {
                accessDenied = true;
                isElevated = true;
            }
            catch (UnauthorizedAccessException)
            {
                accessDenied = true;
                isElevated = true;
            }
            catch (InvalidOperationException)
            {
                return new ProcessMetadata(processId, Exists: false, null, null, IsElevated: false, AccessDenied: false);
            }

            string? processName = SafeReadString(() => process.ProcessName);
            string? windowTitle = SafeReadString(() => process.MainWindowTitle);

            if (!isElevated)
            {
                ElevationProbeOutcome probe = ProbeElevation(processId);
                if (probe == ElevationProbeOutcome.NotFound)
                {
                    return new ProcessMetadata(processId, Exists: false, null, null, IsElevated: false, AccessDenied: false);
                }

                if (probe == ElevationProbeOutcome.AccessDenied)
                {
                    accessDenied = true;
                    isElevated = true;
                }
                else if (probe == ElevationProbeOutcome.Elevated)
                {
                    isElevated = true;
                }
            }

            return new ProcessMetadata(
                processId,
                Exists: true,
                processName,
                windowTitle,
                isElevated,
                accessDenied);
        }
        catch (ArgumentException)
        {
            return new ProcessMetadata(processId, Exists: false, null, null, IsElevated: false, AccessDenied: false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Win32Native.ErrorAccessDenied)
        {
            return new ProcessMetadata(processId, Exists: true, null, null, IsElevated: true, AccessDenied: true);
        }
        catch (UnauthorizedAccessException)
        {
            return new ProcessMetadata(processId, Exists: true, null, null, IsElevated: true, AccessDenied: true);
        }
    }

    public ProcessWatchAttachResult TryWatchProcessExit(int processId)
    {
        if (processId <= 0)
        {
            return ProcessWatchAttachResult.AlreadyExited();
        }

        SafeWaitHandle handle = Win32Native.OpenProcess(
            Win32Native.ProcessSynchronize | Win32Native.ProcessQueryLimitedInformation,
            bInheritHandle: false,
            (uint)processId);

        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();

            if (error == Win32Native.ErrorAccessDenied)
            {
                return ProcessWatchAttachResult.AccessDenied();
            }

            if (error == Win32Native.ErrorInvalidParameter)
            {
                return ProcessWatchAttachResult.AlreadyExited();
            }

            throw new WindowsAudioException(
                WindowsAudioErrorKind.DeviceFailure,
                $"Failed to open Windows process {processId} for exit monitoring (Win32 error {error}).",
                new Win32Exception(error));
        }

        try
        {
            if (Win32Native.WaitForSingleObject(handle, 0) == Win32Native.WaitObject0)
            {
                handle.Dispose();
                return ProcessWatchAttachResult.AlreadyExited();
            }

            var monitor = new Win32ProcessExitMonitor(handle);
            handle = null!; // Ownership transferred to monitor.
            return ProcessWatchAttachResult.Attached(monitor);
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    public async Task<IAudioCaptureClient> OpenProcessLoopbackAsync(int processId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, ProcessLoopbackCapabilities.MinimumSupportedBuild))
        {
            throw new ProcessLoopbackUnsupportedException(GetCapability());
        }

        // WasapiRecorderBuilder.BuildAsync() delegates to WasapiRecorder.CreateProcessLoopbackAsync
        // with ProcessLoopbackMode.IncludeTargetProcessTree (capturing the target process and its children).
        WasapiRecorderBuilder builder = new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)processId, ProcessLoopbackMode.IncludeTargetProcessTree)
            .WithMmcssThreadPriority(MmcssAudioTask)
            .WithBufferLength(ProcessLoopbackBufferMilliseconds);

        Task<WasapiRecorder> buildTask = StartWithoutSynchronizationContext(builder.BuildAsync);

        WasapiRecorder recorder;
        try
        {
            recorder = await buildTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // ActivateAudioInterfaceAsync cannot be cancelled mid-flight; ensure any late-arriving
            // recorder is deterministically disposed and any fault is observed.
            DisposeWhenCompleted(buildTask);
            throw;
        }
        catch (Exception ex) when (ProcessLoopbackCapabilities.IsActivationUnsupported(ex))
        {
            throw new ProcessLoopbackUnsupportedException(
                ProcessLoopbackCapabilities.CreateRuntimeUnsupported(Environment.OSVersion.Version, ex.HResult),
                innerException: ex);
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            throw WindowsAudioErrorMapper.Map(ex, $"Open Windows process loopback for PID {processId}");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            recorder.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            CaptureWaveFormat format = WaveFormatMapper.FromNaudio(recorder.WaveFormat);
            return new NaudioProcessCaptureClient(recorder, $"process:{processId}", format);
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            recorder.Dispose();
            throw WindowsAudioErrorMapper.Map(ex, $"Inspect Windows process loopback format for PID {processId}");
        }
        catch
        {
            recorder.Dispose();
            throw;
        }
    }

    private static AudioSessionActivityState MapSessionState(AudioSessionState state) => state switch
    {
        AudioSessionState.AudioSessionStateActive => AudioSessionActivityState.Active,
        AudioSessionState.AudioSessionStateExpired => AudioSessionActivityState.Expired,
        _ => AudioSessionActivityState.Inactive,
    };

    private static string? SafeReadString(Func<string> reader)
    {
        try
        {
            return reader();
        }
        catch
        {
            return null;
        }
    }

    private static ElevationProbeOutcome ProbeElevation(int processId)
    {
        using SafeWaitHandle processHandle = Win32Native.OpenProcess(
            Win32Native.ProcessQueryLimitedInformation,
            bInheritHandle: false,
            (uint)processId);

        if (processHandle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            return error switch
            {
                Win32Native.ErrorInvalidParameter => ElevationProbeOutcome.NotFound,
                Win32Native.ErrorAccessDenied => ElevationProbeOutcome.AccessDenied,
                _ => ElevationProbeOutcome.NotElevated,
            };
        }

        if (!Win32Native.OpenProcessToken(processHandle, Win32Native.TokenQuery, out SafeAccessTokenHandle tokenHandle))
        {
            int error = Marshal.GetLastPInvokeError();
            tokenHandle?.Dispose();
            return error == Win32Native.ErrorAccessDenied
                ? ElevationProbeOutcome.AccessDenied
                : ElevationProbeOutcome.NotElevated;
        }

        using (tokenHandle)
        {
            int elevation = 0;
            if (Win32Native.GetTokenInformation(
                tokenHandle,
                Win32Native.TokenElevationClass,
                ref elevation,
                sizeof(int),
                out _))
            {
                return elevation != 0 ? ElevationProbeOutcome.Elevated : ElevationProbeOutcome.NotElevated;
            }

            int error = Marshal.GetLastPInvokeError();
            return error == Win32Native.ErrorAccessDenied
                ? ElevationProbeOutcome.AccessDenied
                : ElevationProbeOutcome.NotElevated;
        }
    }

    private static Task<WasapiRecorder> StartWithoutSynchronizationContext(Func<Task<WasapiRecorder>> factory)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        if (previous is null)
        {
            return factory();
        }

        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return factory();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void DisposeWhenCompleted(Task<WasapiRecorder> pendingBuild)
    {
        _ = pendingBuild.ContinueWith(
            static task =>
            {
                if (task.IsCompletedSuccessfully)
                {
                    try
                    {
                        task.Result.Dispose();
                    }
                    catch
                    {
                        // Late teardown after cancellation must never throw on a thread-pool continuation.
                    }
                }
                else
                {
                    _ = task.Exception;
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private enum ElevationProbeOutcome
    {
        NotElevated,
        Elevated,
        AccessDenied,
        NotFound,
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeWaitHandle handle)
        {
            SafeWaitHandle = handle;
        }
    }

    /// <summary>Event-driven Win32 kernel wait over a process handle (0% idle CPU, deterministic handle release).</summary>
    private sealed class Win32ProcessExitMonitor : IProcessExitMonitor
    {
        private readonly ProcessWaitHandle waitHandle;
        private RegisteredWaitHandle? registeredWait;
        private int hasExited;
        private int disposed;

        public Win32ProcessExitMonitor(SafeWaitHandle processHandle)
        {
            waitHandle = new ProcessWaitHandle(processHandle);
            try
            {
                registeredWait = ThreadPool.RegisterWaitForSingleObject(
                    waitHandle,
                    static (state, _) => ((Win32ProcessExitMonitor)state!).OnProcessSignaled(),
                    this,
                    Timeout.Infinite,
                    executeOnlyOnce: true);
            }
            catch
            {
                waitHandle.Dispose();
                throw;
            }
        }

        public bool HasExited
        {
            get
            {
                if (Volatile.Read(ref hasExited) != 0)
                {
                    return true;
                }

                if (Volatile.Read(ref disposed) != 0)
                {
                    return false;
                }

                // Synchronously probe the OS kernel process handle with zero timeout so callers
                // handling a concurrent capture-stop event observe target exit immediately even
                // before the ThreadPool wait callback has been scheduled.
                SafeWaitHandle handle = waitHandle.SafeWaitHandle;
                bool addedRef = false;
                try
                {
                    handle.DangerousAddRef(ref addedRef);
                    if (!handle.IsInvalid
                        && !handle.IsClosed
                        && Win32Native.WaitForSingleObject(handle, 0) == Win32Native.WaitObject0)
                    {
                        Volatile.Write(ref hasExited, 1);
                        return true;
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Handle was closed concurrently during disposal.
                }
                finally
                {
                    if (addedRef)
                    {
                        handle.DangerousRelease();
                    }
                }

                return Volatile.Read(ref hasExited) != 0;
            }
        }

        public event Action? ProcessExited;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            RegisteredWaitHandle? reg = Interlocked.Exchange(ref registeredWait, null);
            try
            {
                reg?.Unregister(null);
            }
            catch
            {
                // Ignore unregister errors if wait already fired.
            }

            waitHandle.Dispose();
        }

        private void OnProcessSignaled()
        {
            if (Interlocked.Exchange(ref hasExited, 1) != 0 || Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            Action? handlers = ProcessExited;
            if (handlers is null)
            {
                return;
            }

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action)handler)();
                }
                catch
                {
                    // Subscriber exceptions must never escape onto the ThreadPool wait callback thread.
                }
            }
        }
    }

    private sealed class NaudioProcessCaptureClient : IAudioCaptureClient
    {
        private readonly WasapiRecorder recorder;
        private int disposed;

        public NaudioProcessCaptureClient(WasapiRecorder recorder, string deviceId, CaptureWaveFormat format)
        {
            this.recorder = recorder;
            DeviceId = deviceId;
            Format = format;

            recorder.DataAvailable += OnDataAvailable;
            recorder.RecordingStopped += OnRecordingStopped;
        }

        public string DeviceId { get; }

        public CaptureWaveFormat Format { get; }

        public event AudioPacketHandler? DataAvailable;

        public event Action<Exception?>? CaptureStopped;

        public void StartCapture()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            try
            {
                recorder.StartRecording();
            }
            catch (Exception ex) when (ex is not WindowsAudioException)
            {
                throw WindowsAudioErrorMapper.Map(ex, $"Start WASAPI process loopback capture on '{DeviceId}'");
            }
        }

        public void StopCapture()
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            try
            {
                if (recorder.CaptureState != CaptureState.Stopped)
                {
                    recorder.StopRecording();
                }
            }
            catch
            {
                // Ignore COM errors when stopping after target process exit or invalidation.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            recorder.DataAvailable -= OnDataAvailable;
            recorder.RecordingStopped -= OnRecordingStopped;

            try
            {
                if (recorder.CaptureState != CaptureState.Stopped)
                {
                    recorder.StopRecording();
                }
            }
            catch
            {
                // Always release the underlying COM AudioClient even if StopRecording throws.
            }

            recorder.Dispose();
        }

        private void OnDataAvailable(
            ReadOnlySpan<byte> buffer,
            AudioClientBufferFlags flags,
            long devicePosition,
            long qpcPosition)
        {
            if (buffer.IsEmpty || Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            AudioPacketFlags packetFlags = AudioPacketFlags.None;
            if ((flags & AudioClientBufferFlags.Silent) != 0)
            {
                packetFlags |= AudioPacketFlags.Silent;
            }

            if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
            {
                packetFlags |= AudioPacketFlags.DataDiscontinuity;
            }

            if ((flags & AudioClientBufferFlags.TimestampError) != 0)
            {
                packetFlags |= AudioPacketFlags.TimestampError;
            }

            DataAvailable?.Invoke(buffer, packetFlags, qpcPosition);
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            CaptureStopped?.Invoke(e.Exception);
        }
    }

    private static class Win32Native
    {
        public const uint ProcessSynchronize = 0x0010_0000;
        public const uint ProcessQueryLimitedInformation = 0x0000_1000;
        public const uint TokenQuery = 0x0008;
        public const int TokenElevationClass = 20;
        public const uint WaitObject0 = 0x0000_0000;
        public const int ErrorAccessDenied = 5;
        public const int ErrorInvalidParameter = 87;

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        public static extern SafeWaitHandle OpenProcess(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwProcessId);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeWaitHandle hHandle, uint dwMilliseconds);

        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(
            SafeWaitHandle processHandle,
            uint desiredAccess,
            out SafeAccessTokenHandle tokenHandle);

        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(
            SafeAccessTokenHandle tokenHandle,
            int tokenInformationClass,
            ref int tokenInformation,
            int tokenInformationLength,
            out int returnLength);
    }
}
