using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace SubFloat.App.Features.Controller;

/// <summary>
/// Controls Windows process execution-speed power throttling (EcoQoS) so live ASR/translation stays responsive
/// on battery while idle and paused states remain power-efficient.
/// </summary>
public interface IProcessPowerThrottling
{
    /// <summary>Opts the current process out of Windows execution-speed power throttling while captions run.</summary>
    void DisableThrottling();

    /// <summary>Restores the default Windows power-throttling policy while captions are paused or stopped.</summary>
    void RestoreDefault();
}

/// <summary>
/// Best-effort P/Invoke wrapper around <c>SetProcessInformation(ProcessPowerThrottling)</c>.
/// Failures are logged at most once and never thrown.
/// </summary>
internal sealed class WindowsProcessPowerThrottling : IProcessPowerThrottling
{
    public const int ProcessPowerThrottlingClass = 4;
    public const uint StateVersion = 1;
    public const uint ExecutionSpeedFlag = 0x1;

    private readonly ILogger? logger;
    private readonly Func<uint, uint, bool> applyState;
    private readonly bool enforceWindowsPlatform;
    private readonly Lock gate = new();

    private bool disabled;
    private int failureLogged;

    public WindowsProcessPowerThrottling(ILogger? logger = null)
        : this(logger, ApplyNative, enforceWindowsPlatform: true)
    {
    }

    internal WindowsProcessPowerThrottling(ILogger? logger, Func<uint, uint, bool> applyState, bool enforceWindowsPlatform = false)
    {
        this.logger = logger;
        this.applyState = applyState ?? throw new ArgumentNullException(nameof(applyState));
        this.enforceWindowsPlatform = enforceWindowsPlatform;
    }

    public void DisableThrottling() => Apply(controlMask: ExecutionSpeedFlag, stateMask: 0, nextDisabled: true);

    public void RestoreDefault() => Apply(controlMask: 0, stateMask: 0, nextDisabled: false);

    private void Apply(uint controlMask, uint stateMask, bool nextDisabled)
    {
        if (enforceWindowsPlatform && !OperatingSystem.IsWindows())
        {
            return;
        }

        lock (gate)
        {
            if (disabled == nextDisabled)
            {
                return;
            }

            try
            {
                if (!applyState(controlMask, stateMask))
                {
                    LogFailureOnce(Marshal.GetLastPInvokeError(), exceptionName: null);
                    return;
                }

                disabled = nextDisabled;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogFailureOnce(0, ex.GetType().Name);
            }
        }
    }

    private void LogFailureOnce(int win32Error, string? exceptionName)
    {
        if (Interlocked.Exchange(ref failureLogged, 1) != 0)
        {
            return;
        }

        if (exceptionName is not null)
        {
            logger?.LogWarning("Windows power-throttling opt-out unavailable ({Error}); continuing with default scheduler policy.", exceptionName);
        }
        else
        {
            logger?.LogWarning("Windows power-throttling opt-out failed (Win32 error {ErrorCode}); continuing with default scheduler policy.", win32Error);
        }
    }

    private static bool ApplyNative(uint controlMask, uint stateMask)
    {
        var state = new ProcessPowerThrottlingState
        {
            Version = StateVersion,
            ControlMask = controlMask,
            StateMask = stateMask,
        };
        return SetProcessInformation(
            GetCurrentProcess(),
            ProcessPowerThrottlingClass,
            ref state,
            (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);
}
