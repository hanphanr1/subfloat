using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// Applies process-wide Whisper native runtime library search order before the first native load.
/// Defaults to CPU-first order so CPU execution is guaranteed unless a caller explicitly opts into a GPU order.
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
    /// </summary>
    public static void ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary>? requestedOrder = null)
    {
        lock (Gate)
        {
            if (RuntimeOptions.LoadedLibrary is not null)
            {
                return;
            }

            RuntimeOptions.RuntimeLibraryOrder = [.. GetEffectiveOrder(requestedOrder)];
        }
    }
}
