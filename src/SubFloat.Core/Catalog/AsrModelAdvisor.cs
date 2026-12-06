using SubFloat.Core.Settings;

namespace SubFloat.Core.Catalog;

/// <summary>What the speech model has to run on: physical memory and whether a GPU can take the decode.</summary>
/// <param name="TotalMemoryBytes">Physical memory available to the process, or 0 when unknown.</param>
/// <param name="Gpu">The GPU probe result; <see cref="GpuProbeResult.Unknown"/> before the first probe.</param>
/// <param name="CpuOnly">The user forced CPU decoding.</param>
public readonly record struct HardwareProfile(long TotalMemoryBytes, GpuProbeResult Gpu, bool CpuOnly = false)
{
    /// <summary>Reads physical memory (BCL only, no native calls) and the persisted GPU probe.</summary>
    public static HardwareProfile Detect(ComputeSettings? compute)
    {
        long memory;
        try
        {
            memory = Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            memory = 0;
        }

        return new HardwareProfile(
            memory,
            compute?.GpuProbe?.Result ?? GpuProbeResult.Unknown,
            compute?.Mode == ComputeMode.Cpu);
    }
}

/// <summary>
/// Sizes the speech model to the machine and names the next faster model when decoding cannot keep up.
/// Pure policy over the catalog: no I/O, no allocation beyond the returned id.
/// </summary>
public static class AsrModelAdvisor
{
    public const string Tiny = "whisper-tiny";
    public const string Base = "whisper-base";

    /// <summary>At or below this much memory (8 GiB) the lightest model is recommended.</summary>
    public const long LowMemoryBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>From this much memory (16 GiB) a GPU machine gets the accurate default model.</summary>
    public const long HighMemoryBytes = 16L * 1024 * 1024 * 1024;

    // Physical memory reports a little under the installed size (firmware and GPU reservations).
    private const long ReportingSlackBytes = 512L * 1024 * 1024;

    /// <summary>
    /// The speech model to suggest first. A low-memory machine (8 GiB or less) gets <see cref="Tiny"/>; a machine
    /// that decodes on the CPU (failed GPU probe or CPU forced) gets <see cref="Base"/>; a GPU or not-yet-probed
    /// machine with 16 GiB or more gets the catalog default (whisper-small-q5_1). Anything else gets <see cref="Base"/>.
    /// Unknown memory counts as low. Falls back to the catalog default when the choice is not published.
    /// </summary>
    public static string? Recommend(ModelCatalog catalog, HardwareProfile hardware)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        string? fallback = catalog.GetDefault(ModelRole.Asr)?.Id;
        long memory = hardware.TotalMemoryBytes;
        string? choice = memory <= LowMemoryBytes + ReportingSlackBytes ? Tiny
            : hardware.CpuOnly || hardware.Gpu == GpuProbeResult.Failed ? Base
            : memory + ReportingSlackBytes >= HighMemoryBytes ? fallback
            : Base;
        return choice is not null && catalog.FindById(choice) is { IsPublished: true, Role: ModelRole.Asr } ? choice : fallback;
    }

    /// <summary>
    /// The next faster speech model than <paramref name="current"/>: the largest published model that is smaller.
    /// With <paramref name="installedOnly"/>, only models <paramref name="isInstalled"/> reports count; otherwise an
    /// installed one is preferred and the largest smaller one is the fallback. Null at the bottom of the ladder.
    /// </summary>
    public static string? Faster(ModelCatalog catalog, string current, Func<string, bool> isInstalled, bool installedOnly)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(isInstalled);
        long currentBytes = catalog.FindById(current)?.TotalBytes ?? long.MaxValue;
        string? installed = null;
        string? any = null;
        long installedBytes = -1;
        long anyBytes = -1;
        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            long bytes = entry.TotalBytes;
            if (!entry.IsPublished || bytes >= currentBytes)
            {
                continue;
            }

            if (bytes > anyBytes)
            {
                (any, anyBytes) = (entry.Id, bytes);
            }

            if (bytes > installedBytes && isInstalled(entry.Id))
            {
                (installed, installedBytes) = (entry.Id, bytes);
            }
        }

        return installedOnly ? installed : installed ?? any;
    }
}
