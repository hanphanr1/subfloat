using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;

namespace SubFloat.App.Tests.Audio.Process;

/// <summary>Fake audio session and process metadata provider for deterministic picker tests.</summary>
internal sealed class FakeProcessAudioSessionProvider : IProcessAudioSessionProvider
{
    private readonly List<RawAudioSession> rawSessions = [];
    private readonly Dictionary<int, ProcessMetadata> metadataByPid = [];
    private readonly Dictionary<int, int> queryCounts = [];

    public void AddRawSession(
        int processId,
        AudioSessionActivityState state = AudioSessionActivityState.Active,
        string? sessionDisplayName = null,
        bool isSystemSounds = false)
    {
        rawSessions.Add(new RawAudioSession(processId, sessionDisplayName, state, isSystemSounds));
    }

    public void SetProcessMetadata(
        int processId,
        string? processName,
        string? windowTitle = "",
        bool exists = true,
        bool isElevated = false,
        bool accessDenied = false)
    {
        metadataByPid[processId] = new ProcessMetadata(
            processId,
            exists,
            processName,
            windowTitle,
            isElevated,
            accessDenied);
    }

    public int GetMetadataQueryCount(int processId) =>
        queryCounts.TryGetValue(processId, out int count) ? count : 0;

    public IReadOnlyList<RawAudioSession> EnumerateRawSessions() => [.. rawSessions];

    public ProcessMetadata QueryProcessMetadata(int processId)
    {
        queryCounts[processId] = GetMetadataQueryCount(processId) + 1;
        if (metadataByPid.TryGetValue(processId, out ProcessMetadata? metadata))
        {
            return metadata;
        }

        return new ProcessMetadata(
            processId,
            Exists: false,
            ProcessName: null,
            WindowTitle: null,
            IsElevated: false,
            AccessDenied: false);
    }
}

/// <summary>Fake event-driven process exit monitor tracking exit notifications and disposal.</summary>
internal sealed class FakeProcessExitMonitor(int processId, bool initiallyExited = false) : IProcessExitMonitor
{
    private int hasExited = initiallyExited ? 1 : 0;
    private int disposeCalls;

    public int ProcessId { get; } = processId;

    public Func<bool>? ExitProbeOverride { get; set; }

    public bool HasExited => Volatile.Read(ref hasExited) != 0 || (ExitProbeOverride?.Invoke() ?? false);

    public int DisposeCalls => Volatile.Read(ref disposeCalls);

    public bool IsDisposed => Volatile.Read(ref disposeCalls) > 0;

    public event Action? ProcessExited;

    /// <summary>
    /// Simulates the kernel process handle transitioning to signaled before the asynchronous
    /// ThreadPool wait callback has been scheduled.
    /// </summary>
    public void MarkExitedWithoutCallback()
    {
        Volatile.Write(ref hasExited, 1);
    }

    public void RaiseExited()
    {
        if (Interlocked.Exchange(ref hasExited, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref disposeCalls) != 0)
        {
            return;
        }

        ProcessExited?.Invoke();
    }

    public void Dispose()
    {
        Interlocked.Increment(ref disposeCalls);
    }
}

/// <summary>Controllable fake backend for <see cref="ProcessAudioSource"/> tests.</summary>
internal sealed class FakeProcessLoopbackBackend : IProcessLoopbackBackend
{
    private readonly Lock gate = new();
    private readonly List<FakeCaptureClient> createdClients = [];
    private readonly List<FakeProcessExitMonitor> createdMonitors = [];
    private readonly List<SynchronizationContext?> observedOpenContexts = [];

    public ProcessLoopbackCapability Capability { get; set; } =
        ProcessLoopbackCapabilities.Check(new Version(10, 0, 22621, 0), isWindows: true);

    public CaptureWaveFormat CaptureFormat { get; set; } =
        new(44_100, 2, CaptureSampleEncoding.IeeeFloat32);

    public ProcessWatchAttachStatus WatchAttachStatus { get; set; } = ProcessWatchAttachStatus.Attached;

    public bool MonitorStartsExited { get; set; }

    public Exception? OpenException { get; set; }

    public Exception? StartException { get; set; }

    public TaskCompletionSource<bool>? OpenGate { get; set; }

    public Action<int>? OnOpening { get; set; }

    public int WatchAttachCalls { get; private set; }

    public int OpenCalls { get; private set; }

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

    public IReadOnlyList<FakeProcessExitMonitor> CreatedMonitors
    {
        get
        {
            lock (gate)
            {
                return [.. createdMonitors];
            }
        }
    }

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

    public FakeProcessExitMonitor? LatestMonitor
    {
        get
        {
            lock (gate)
            {
                return createdMonitors.Count > 0 ? createdMonitors[^1] : null;
            }
        }
    }

    public ProcessLoopbackCapability GetCapability() => Capability;

    public ProcessWatchAttachResult TryWatchProcessExit(int processId)
    {
        lock (gate)
        {
            WatchAttachCalls++;
            switch (WatchAttachStatus)
            {
                case ProcessWatchAttachStatus.AlreadyExited:
                    return ProcessWatchAttachResult.AlreadyExited();

                case ProcessWatchAttachStatus.AccessDenied:
                    return ProcessWatchAttachResult.AccessDenied();

                case ProcessWatchAttachStatus.Attached:
                    var monitor = new FakeProcessExitMonitor(processId, MonitorStartsExited);
                    createdMonitors.Add(monitor);
                    return ProcessWatchAttachResult.Attached(monitor);

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
    }

    public async Task<IAudioCaptureClient> OpenProcessLoopbackAsync(int processId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            OpenCalls++;
            observedOpenContexts.Add(SynchronizationContext.Current);
        }

        OnOpening?.Invoke(processId);

        if (OpenGate is { } openGate)
        {
            await openGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (OpenException is { } failure)
        {
            throw failure;
        }

        var client = new FakeCaptureClient($"process:{processId}", CaptureFormat)
        {
            StartException = StartException,
        };
        lock (gate)
        {
            createdClients.Add(client);
        }

        return client;
    }
}
