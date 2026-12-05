using System.Runtime.CompilerServices;
using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// Applies process-wide Whisper native runtime library search order before the first native load.
/// <para>
/// A module initializer eagerly sets <see cref="RuntimeOptions.RuntimeLibraryOrder"/> to CPU-first
/// (<c>[Cpu, CpuNoAvx]</c>) when <c>SubFloat.Engines</c> loads so incidental static Whisper.net calls
/// (such as diagnostics) cannot accidentally load Vulkan or CUDA natives in-process before the child-process
/// GPU probe completes (SPEC §4.6).
/// </para>
/// <para>
/// Note for LC-23 (GPU compute selection): to activate Vulkan, call
/// <see cref="ConfigureBeforeFirstLoad"/> with a Vulkan-first order BEFORE any <see cref="Whisper.net.WhisperFactory"/>
/// or static Whisper.net native call executes, and check the returned <see langword="bool"/>. If it returns
/// <see langword="false"/>, a native library is already loaded and cannot be switched within this process.
/// </para>
/// </summary>
public static class WhisperRuntimeConfigurator
{
    private static readonly Lock Gate = new();

    private static readonly RuntimeLibrary[] CpuFirstOrder =
    [
        RuntimeLibrary.Cpu,
        RuntimeLibrary.CpuNoAvx,
    ];

    public static IReadOnlyList<RuntimeLibrary> DefaultCpuFirstOrder => CpuFirstOrder;

    /// <summary>Returns the Whisper native library already loaded by this process, or <see langword="null"/> if none is loaded yet.</summary>
    public static RuntimeLibrary? LoadedLibrary => RuntimeOptions.LoadedLibrary;

    // Ensure CPU-first native library search order is registered as soon as SubFloat.Engines loads,
    // before any incidental Whisper.net static call can trigger Vulkan loading in-process (SPEC §4.6).
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void InitializeCpuFirstOrder()
    {
        ConfigureBeforeFirstLoad(CpuFirstOrder);
    }

    public static RuntimeLibrary[] GetEffectiveOrder(IReadOnlyList<RuntimeLibrary>? requestedOrder)
    {
        if (requestedOrder is null || requestedOrder.Count == 0)
        {
            return [.. CpuFirstOrder];
        }

        var result = new List<RuntimeLibrary>(requestedOrder.Count);
        for (int i = 0; i < requestedOrder.Count; i++)
        {
            RuntimeLibrary candidate = requestedOrder[i];
            if (!result.Contains(candidate))
            {
                result.Add(candidate);
            }
        }

        return result.Count > 0 ? [.. result] : [.. CpuFirstOrder];
    }

    /// <summary>
    /// Configures <see cref="RuntimeOptions.RuntimeLibraryOrder"/> when no native library has been loaded yet.
    /// Returns <see langword="true"/> if the order was applied, or <see langword="false"/> if a native library
    /// was already loaded and the order could not be changed.
    /// </summary>
    public static bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary>? requestedOrder = null)
    {
        lock (Gate)
        {
            if (RuntimeOptions.LoadedLibrary is not null)
            {
                return false;
            }

            RuntimeOptions.RuntimeLibraryOrder = [.. GetEffectiveOrder(requestedOrder)];
            return true;
        }
    }
}
