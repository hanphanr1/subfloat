using System.Runtime;
using System.Runtime.InteropServices;

namespace SubFloat.Engines.Memory;

/// <summary>
/// Keeps native model memory from lingering after it is freed. Whisper allocates its decode state (KV caches and
/// compute buffers sized for 30 s of audio, tens to hundreds of MiB) on every decode and frees it afterwards.
/// </summary>
/// <remarks>
/// On Linux, glibc raises its mmap threshold after the first large free, so later state buffers come from per-thread
/// arenas, and decodes on different pool threads each keep one freed copy resident. <see cref="ConfigureForModels"/>
/// pins the threshold so those buffers are mapped and unmapped per decode instead. Windows returns blocks of this size
/// to the system on free, so it needs no configuration. Every call is best-effort: missing entry points (another libc)
/// and failures are ignored, nothing throws, nothing allocates on the managed heap.
/// </remarks>
public static class NativeHeap
{
    /// <summary>Native allocations at least this large (128 KiB) are mapped on their own and released on free.</summary>
    public const int MapThresholdBytes = 128 * 1024;

    private const int MallocMmapThreshold = -3;
    private static int configured;

    /// <summary>Call before a model loads. Idempotent and process-wide (Linux glibc only).</summary>
    public static void ConfigureForModels()
    {
        if (!OperatingSystem.IsLinux() || Interlocked.Exchange(ref configured, 1) != 0)
        {
            return;
        }

        try
        {
            _ = Mallopt(MallocMmapThreshold, MapThresholdBytes);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not glibc: its allocator has its own policy.
        }
    }

    /// <summary>Returns free native heap pages to the system. Call after a model is released, never per frame.</summary>
    public static void Trim()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                _ = MallocTrim(0);
            }
            else if (OperatingSystem.IsWindows())
            {
                nint heap = GetProcessHeap();
                if (heap != 0)
                {
                    _ = HeapCompact(heap, 0);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Best effort.
        }
    }

    /// <summary>
    /// After every model is released (captions off): collects and compacts the managed heap once, decommitting what it
    /// frees, trims the native heap and, on Windows, drops the process working set so an idle app holds little
    /// resident memory. Pages come back on demand. Blocking and comparatively expensive: once per stop, off the UI thread.
    /// </summary>
    public static void ReleaseAfterUnload()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Trim();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                _ = SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // Best effort.
            }
        }
    }

    [DllImport("libc.so.6", EntryPoint = "mallopt")]
    private static extern int Mallopt(int param, int value);

    [DllImport("libc.so.6", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetProcessHeap();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nuint HeapCompact(nint heap, uint flags);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(nint process, nint minimum, nint maximum);
}
