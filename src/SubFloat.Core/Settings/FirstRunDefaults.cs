using SubFloat.Core.Catalog;

namespace SubFloat.Core.Settings;

/// <summary>
/// What a first run starts with: English speech captioned by the streaming English model, which decodes each 320 ms
/// chunk exactly once (a fixed cost per second of audio), translated into the target language. Auto-detect stays
/// available, but it needs the windowed Whisper model and is never the silent default.
/// </summary>
public static class FirstRunDefaults
{
    /// <summary>The spoken language Setup preselects.</summary>
    public const string SourceLanguage = "en";

    /// <summary>The speech model the realtime default path runs on.</summary>
    public const string SpeechModelId = AsrModelAdvisor.StreamingEnglish;

    /// <summary>
    /// The source language Setup preselects for <paramref name="languages"/>: the saved one when the user chose it,
    /// otherwise <see cref="SourceLanguage"/> instead of an auto-detect nobody chose (unless the target is English).
    /// </summary>
    public static string SetupSource(LanguageSettings languages)
    {
        ArgumentNullException.ThrowIfNull(languages);
        if (!IsAutoDetect(languages.Source))
        {
            return languages.Source.Trim();
        }

        return languages.SourceExplicit || AsrModelAdvisor.IsEnglishSource(languages.Target)
            ? LanguageSettings.AutoDetect
            : SourceLanguage;
    }

    /// <summary>
    /// Moves an auto-detect source nobody chose (older Setup versions preselected it) to English on the streaming model,
    /// once, when that model is installed. A source the user chose is never changed. Returns whether
    /// <paramref name="settings"/> changed.
    /// </summary>
    public static bool PreferStreaming(AppSettings settings, bool streamingInstalled)
        => PreferStreaming(settings, streamingInstalled ? SpeechModelId : null);

    /// <summary>
    /// Moves an auto-detect source nobody chose (older Setup versions preselected it) to English on
    /// <paramref name="installedStreamingModelId"/>, once, when a streaming English model is installed.
    /// </summary>
    public static bool PreferStreaming(AppSettings settings, string? installedStreamingModelId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        LanguageSettings languages = settings.Languages;
        if (string.IsNullOrWhiteSpace(installedStreamingModelId) || languages.SourceExplicit ||
            !IsAutoDetect(languages.Source) || AsrModelAdvisor.IsEnglishSource(languages.Target))
        {
            return false;
        }

        languages.Source = SourceLanguage;
        settings.Asr.ModelId = installedStreamingModelId;
        return true;
    }

    /// <summary>True for an empty source or <see cref="LanguageSettings.AutoDetect"/>.</summary>
    public static bool IsAutoDetect(string? source) =>
        string.IsNullOrWhiteSpace(source) ||
        string.Equals(source.Trim(), LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase);
}
