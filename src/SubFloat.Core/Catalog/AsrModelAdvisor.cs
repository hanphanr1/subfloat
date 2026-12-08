using SubFloat.Core.Settings;

namespace SubFloat.Core.Catalog;

/// <summary>What the speech model has to run on: physical memory and whether a GPU can take the decode.</summary>
/// <param name="TotalMemoryBytes">Physical memory available to the process, or 0 when unknown.</param>
/// <param name="Gpu">The GPU probe result; <see cref="GpuProbeResult.Unknown"/> before the first probe.</param>
/// <param name="CpuOnly">The user forced CPU decoding.</param>
public readonly record struct HardwareProfile(long TotalMemoryBytes, GpuProbeResult Gpu, bool CpuOnly = false)
{
    /// <summary>Reads physical memory (BCL only, no native calls) and the persisted GPU probe.</summary>
    public static HardwareProfile Detect(ComputeSettings? compute, Func<long>? getTotalMemoryBytes = null)
    {
        long memory;
        try
        {
            memory = Math.Max(0, getTotalMemoryBytes is not null
                ? getTotalMemoryBytes()
                : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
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
/// <para>
/// English-only (<c>.en</c>) models are quantised, need no language detection and are more accurate on English, so an
/// English source gets the English-only model of the chosen size. Any other source, including auto-detect, never gets
/// one: those models cannot transcribe other languages.
/// </para>
/// <para>
/// <see cref="StreamingEnglish"/> is a streaming transducer: it decodes each 320 ms chunk once instead of re-decoding a
/// growing window, so on a CPU it captions English at a fraction of Whisper's cost (bench RTF 0.14 against 0.82 for
/// <see cref="BaseEnglish"/>). It is English-only, and it is not a step on the Whisper size ladder.
/// </para>
/// </remarks>
public static class AsrModelAdvisor
{
    public const string Tiny = "whisper-tiny";
    public const string Base = "whisper-base";
    public const string TinyEnglish = "whisper-tiny.en-q5_1";
    public const string BaseEnglish = "whisper-base.en-q5_1";
    public const string SmallEnglish = "whisper-small.en-q5_1";

    /// <summary>The default streaming English recognizer pack (LibriSpeech + GigaSpeech Zipformer transducer).</summary>
    public const string StreamingEnglish = "sherpa-zipformer-en-giga-int8";

    /// <summary>The Light streaming English recognizer pack (LibriSpeech-only Zipformer; lower RAM, lower accuracy).</summary>
    public const string StreamingEnglishLight = "sherpa-zipformer-en-int8";

    /// <summary>The default online English punctuation and true-casing model pack.</summary>
    public const string OnlinePunctuationEnglish = "sherpa-online-punct-en";

    /// <summary>At or below this much memory (8 GiB) the lightest model is recommended.</summary>
    public const long LowMemoryBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>From this much memory (16 GiB) a machine with a verified GPU gets the accurate default model.</summary>
    public const long HighMemoryBytes = 16L * 1024 * 1024 * 1024;

    // Physical memory reports a little under the installed size (firmware and GPU reservations).
    private const long ReportingSlackBytes = 512L * 1024 * 1024;

    // Whisper fallbacks for a source the streaming model cannot take, fastest first.
    private static readonly string[] EnglishWhisperOrder = [BaseEnglish, TinyEnglish, Base, Tiny, SmallEnglish];
    private static readonly string[] OtherWhisperOrder = [Base, Tiny];

    /// <summary>True for an English-only model id: the Whisper <c>.en</c> variants and the streaming English pack.</summary>
    public static bool IsEnglishOnly(string modelId)
        => modelId is not null && (modelId.Contains(".en", StringComparison.OrdinalIgnoreCase) || IsStreaming(modelId));

    /// <summary>True for a streaming recognizer pack (decoded incrementally, not by Whisper).</summary>
    public static bool IsStreaming(string? modelId)
        => string.Equals(modelId, StreamingEnglish, StringComparison.OrdinalIgnoreCase)
            || string.Equals(modelId, StreamingEnglishLight, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the machine has strictly less than 8 GiB of installed RAM (or unknown RAM), accounting for
    /// firmware/GPU reporting slack so an 8 GiB machine reporting ~7.7 GiB is not misclassified as sub-8 GiB.
    /// </summary>
    public static bool IsUnder8GiB(long totalMemoryBytes)
        => totalMemoryBytes <= 0 || totalMemoryBytes + ReportingSlackBytes < LowMemoryBytes;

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
    /// <paramref name="sourceLanguage"/>, every choice short of the GPU default becomes <see cref="StreamingEnglish"/>
    /// (lighter and faster than any Whisper model on a CPU), and the GPU default its English-only variant. Falls back to
    /// the English-only Whisper model of the same size, then the catalog default, when the choice is not published.
    /// </summary>
    public static string? Recommend(
        ModelCatalog catalog,
        HardwareProfile hardware,
        string? sourceLanguage = null,
        bool localTranslationActive = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        string? fallback = catalog.GetDefault(ModelRole.Asr)?.Id;
        long memory = hardware.TotalMemoryBytes;
        string? choice = memory <= LowMemoryBytes + ReportingSlackBytes ? Tiny
            : hardware.CpuOnly || hardware.Gpu != GpuProbeResult.Passed ? Base
            : memory + ReportingSlackBytes >= HighMemoryBytes ? fallback
            : Base;
        if (IsEnglishSource(sourceLanguage))
        {
            if (choice is Tiny or Base)
            {
                bool preferLight = localTranslationActive && IsUnder8GiB(memory);
                string primaryStreaming = preferLight ? StreamingEnglishLight : StreamingEnglish;
                string secondaryStreaming = preferLight ? StreamingEnglish : StreamingEnglishLight;

                if (IsPublishedAsr(catalog, primaryStreaming))
                {
                    return primaryStreaming;
                }

                if (IsPublishedAsr(catalog, secondaryStreaming))
                {
                    return secondaryStreaming;
                }
            }

            if (EnglishVariant(choice) is { } english && IsPublishedAsr(catalog, english))
            {
                return english;
            }
        }

        return choice is not null && IsPublishedAsr(catalog, choice) ? choice : fallback;
    }

    /// <summary>
    /// The model to load for <paramref name="configured"/> and <paramref name="sourceLanguage"/>. A configured Whisper
    /// model is always used as chosen. A configured streaming English model runs for an English source while
    /// <paramref name="streamingUsable"/> (it did not fail to load in this run), and stays the model to download while it
    /// is missing. When <see cref="StreamingEnglish"/> is configured, existing installs that only have
    /// <see cref="StreamingEnglishLight"/> installed fall back to Light seamlessly, and machines with under 8 GiB RAM
    /// running local Opus-MT automatically select Light. A source streaming cannot take (another language, auto-detect,
    /// or a failed load) runs a Whisper model instead.
    /// </summary>
    public static string ForSource(
        ModelCatalog catalog,
        string configured,
        string? sourceLanguage,
        Func<string, bool> isInstalled,
        bool streamingUsable = true,
        HardwareProfile? hardware = null,
        bool localTranslationActive = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(isInstalled);
        if (!IsStreaming(configured))
        {
            return configured;
        }

        if (!IsEnglishSource(sourceLanguage) || !streamingUsable)
        {
            return WhisperFor(catalog, sourceLanguage, isInstalled);
        }

        bool explicitlyLight = string.Equals(configured, StreamingEnglishLight, StringComparison.OrdinalIgnoreCase);
        bool preferLight = explicitlyLight
            || (hardware is { } hw && localTranslationActive && IsUnder8GiB(hw.TotalMemoryBytes));

        if (preferLight && IsPublishedAsr(catalog, StreamingEnglishLight))
        {
            return StreamingEnglishLight;
        }

        if (IsPublishedAsr(catalog, StreamingEnglish))
        {
            // Keep existing installs working without a forced re-download when only the Light pack is on disk.
            if (!isInstalled(StreamingEnglish)
                && IsPublishedAsr(catalog, StreamingEnglishLight)
                && isInstalled(StreamingEnglishLight))
            {
                return StreamingEnglishLight;
            }

            return StreamingEnglish;
        }

        if (IsPublishedAsr(catalog, StreamingEnglishLight))
        {
            return StreamingEnglishLight;
        }

        return WhisperFor(catalog, sourceLanguage, isInstalled);
    }

    /// <summary>
    /// Returns the best installed streaming English model for the current hardware and translation mode, or
    /// <see langword="null"/> when neither streaming pack is installed.
    /// </summary>
    public static string? InstalledStreamingModel(
        ModelCatalog catalog,
        Func<string, bool> isInstalled,
        HardwareProfile? hardware = null,
        bool localTranslationActive = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(isInstalled);

        bool preferLight = hardware is { } hw && localTranslationActive && IsUnder8GiB(hw.TotalMemoryBytes);
        string first = preferLight ? StreamingEnglishLight : StreamingEnglish;
        string second = preferLight ? StreamingEnglish : StreamingEnglishLight;

        if (IsPublishedAsr(catalog, first) && isInstalled(first))
        {
            return first;
        }

        if (IsPublishedAsr(catalog, second) && isInstalled(second))
        {
            return second;
        }

        return null;
    }

    /// <summary>
    /// A Whisper model for <paramref name="sourceLanguage"/>: the installed one that keeps up best on a CPU (English-only
    /// first for English, never English-only otherwise), any other installed one that suits the source, or else the
    /// base model to download.
    /// </summary>
    public static string WhisperFor(ModelCatalog catalog, string? sourceLanguage, Func<string, bool> isInstalled)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(isInstalled);
        bool english = IsEnglishSource(sourceLanguage);
        foreach (string id in english ? EnglishWhisperOrder : OtherWhisperOrder)
        {
            if (IsPublishedAsr(catalog, id) && isInstalled(id))
            {
                return id;
            }
        }

        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            if (entry.IsPublished && !IsStreaming(entry.Id) && (english || !IsEnglishOnly(entry.Id)) && isInstalled(entry.Id))
            {
                return entry.Id;
            }
        }

        return english && IsPublishedAsr(catalog, BaseEnglish) ? BaseEnglish : Base;
    }

    /// <summary>
    /// The next faster speech model than <paramref name="current"/>: a published Whisper model that is smaller.
    /// English-only models rank first for an English <paramref name="sourceLanguage"/> and are excluded for any other
    /// source; within a rank the largest wins. With <paramref name="installedOnly"/>, only models
    /// <paramref name="isInstalled"/> reports count; otherwise an installed one is preferred and the best smaller one
    /// is the fallback. Null at the bottom of the ladder, and for the streaming model, which no Whisper model outpaces.
    /// </summary>
    public static string? Faster(
        ModelCatalog catalog, string current, Func<string, bool> isInstalled, bool installedOnly, string? sourceLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(isInstalled);
        if (IsStreaming(current))
        {
            return null;
        }

        bool english = IsEnglishSource(sourceLanguage);
        long currentBytes = catalog.FindById(current)?.TotalBytes ?? long.MaxValue;
        ModelCatalogEntry? installed = null;
        ModelCatalogEntry? any = null;
        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            if (!entry.IsPublished || IsStreaming(entry.Id) || entry.TotalBytes >= currentBytes ||
                (!english && IsEnglishOnly(entry.Id)))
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
