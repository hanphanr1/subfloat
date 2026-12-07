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
/// <remarks>
/// English-only (<c>.en</c>) models are quantised, need no language detection and are more accurate on English, so an
/// English source gets the English-only model of the chosen size. Any other source, including auto-detect, never gets
/// one: those models cannot transcribe other languages.
/// </remarks>
public static class AsrModelAdvisor
{
    public const string Tiny = "whisper-tiny";
    public const string Base = "whisper-base";
    public const string TinyEnglish = "whisper-tiny.en-q5_1";
    public const string BaseEnglish = "whisper-base.en-q5_1";
    public const string SmallEnglish = "whisper-small.en-q5_1";

    /// <summary>At or below this much memory (8 GiB) the lightest model is recommended.</summary>
    public const long LowMemoryBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>From this much memory (16 GiB) a machine with a verified GPU gets the accurate default model.</summary>
    public const long HighMemoryBytes = 16L * 1024 * 1024 * 1024;

    // Physical memory reports a little under the installed size (firmware and GPU reservations).
    private const long ReportingSlackBytes = 512L * 1024 * 1024;

    /// <summary>True for an English-only Whisper model id (the <c>.en</c> variants).</summary>
    public static bool IsEnglishOnly(string modelId)
        => modelId is not null && modelId.Contains(".en", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="sourceLanguage"/> is English (<c>en</c> or a regional form such as <c>en-US</c>).</summary>
    public static bool IsEnglishSource(string? sourceLanguage)
    {
        if (string.IsNullOrWhiteSpace(sourceLanguage))
        {
            return false;
        }

        ReadOnlySpan<char> code = sourceLanguage.AsSpan().Trim();
        int separator = code.IndexOfAny('-', '_');
        return (separator < 0 ? code : code[..separator]).Equals("en", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The speech model to suggest first. A low-memory machine (8 GiB or less) gets <see cref="Tiny"/>. A machine that
    /// decodes on the CPU gets <see cref="Base"/>: CPU forced, a failed GPU probe, or a GPU probe that has not passed yet
    /// (a GPU is trusted only after a clean probe). A verified GPU with 16 GiB or more gets the catalog default
    /// (whisper-small-q5_1); anything else gets <see cref="Base"/>. Unknown memory counts as low. With an English
    /// <paramref name="sourceLanguage"/> the English-only model of that size is suggested. Falls back to the catalog
    /// default when the choice is not published.
    /// </summary>
    public static string? Recommend(ModelCatalog catalog, HardwareProfile hardware, string? sourceLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        string? fallback = catalog.GetDefault(ModelRole.Asr)?.Id;
        long memory = hardware.TotalMemoryBytes;
        string? choice = memory <= LowMemoryBytes + ReportingSlackBytes ? Tiny
            : hardware.CpuOnly || hardware.Gpu != GpuProbeResult.Passed ? Base
            : memory + ReportingSlackBytes >= HighMemoryBytes ? fallback
            : Base;
        if (IsEnglishSource(sourceLanguage) && EnglishVariant(choice) is { } english && IsPublishedAsr(catalog, english))
        {
            return english;
        }

        return choice is not null && IsPublishedAsr(catalog, choice) ? choice : fallback;
    }

    /// <summary>
    /// The next faster speech model than <paramref name="current"/>: a published model that is smaller. English-only
    /// models rank first for an English <paramref name="sourceLanguage"/> and are excluded for any other source; within
    /// a rank the largest wins. With <paramref name="installedOnly"/>, only models <paramref name="isInstalled"/> reports
    /// count; otherwise an installed one is preferred and the best smaller one is the fallback. Null at the bottom of the ladder.
    /// </summary>
    public static string? Faster(
        ModelCatalog catalog, string current, Func<string, bool> isInstalled, bool installedOnly, string? sourceLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(isInstalled);
        bool english = IsEnglishSource(sourceLanguage);
        long currentBytes = catalog.FindById(current)?.TotalBytes ?? long.MaxValue;
        ModelCatalogEntry? installed = null;
        ModelCatalogEntry? any = null;
        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            if (!entry.IsPublished || entry.TotalBytes >= currentBytes || (!english && IsEnglishOnly(entry.Id)))
            {
                continue;
            }

            if (Better(entry, any, english))
            {
                any = entry;
            }

            if (Better(entry, installed, english) && isInstalled(entry.Id))
            {
                installed = entry;
            }
        }

        return installedOnly ? installed?.Id : (installed ?? any)?.Id;
    }

    private static bool Better(ModelCatalogEntry candidate, ModelCatalogEntry? best, bool preferEnglishOnly)
    {
        if (best is null)
        {
            return true;
        }

        if (preferEnglishOnly)
        {
            bool candidateEnglish = IsEnglishOnly(candidate.Id);
            if (candidateEnglish != IsEnglishOnly(best.Id))
            {
                return candidateEnglish;
            }
        }

        return candidate.TotalBytes > best.TotalBytes;
    }

    private static string? EnglishVariant(string? modelId) => modelId switch
    {
        Tiny => TinyEnglish,
        Base => BaseEnglish,
        "whisper-small-q5_1" => SmallEnglish,
        _ => null,
    };

    private static bool IsPublishedAsr(ModelCatalog catalog, string id)
        => catalog.FindById(id) is { IsPublished: true, Role: ModelRole.Asr };
}
