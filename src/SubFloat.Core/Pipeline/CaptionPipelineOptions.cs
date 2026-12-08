using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Pipeline;

/// <summary>Component options a <see cref="CaptionPipeline"/> derives from settings.</summary>
public sealed record CaptionPipelineOptions
{
    public CaptionMode Mode { get; init; } = CaptionMode.Dual;

    /// <summary>Overlay width in display cells per line, supplied by the App. At least 2.</summary>
    public int CellsPerLine { get; init; } = 42;

    /// <summary>Spoken language code; <see langword="null"/> lets the decoder detect it.</summary>
    public string? SourceLanguage { get; init; }

    public string TargetLanguage { get; init; } = "vi";

    /// <summary>Silence that ends a speech segment, 300–800 ms.</summary>
    public int VadEndSilenceMs { get; init; } = 500;

    /// <summary>Which injected translator to use; <see langword="null"/> shows source captions only.</summary>
    public TranslatorKind? Translator { get; init; } = TranslatorKind.Local;

    /// <summary>Drops standalone English fillers (<c>um</c>, <c>uh</c>, <c>er</c>, <c>ah</c>, <c>hmm</c>, <c>mm</c>) from committed captions and finals.</summary>
    public bool HideFillers { get; init; } = true;

    public Glossary? Glossary { get; init; }

    /// <summary>
    /// Maps settings to options. The OpenAI-compatible translator is chosen only with an endpoint and the user's
    /// consent; otherwise that choice, or an unknown provider value, yields no translator, so the default
    /// configuration never sends text anywhere.
    /// </summary>
    /// <remarks>
    /// Consent is required for every endpoint, loopback included (<c>http://127.0.0.1</c>, a local Ollama or LM Studio).
    /// This follows SPEC §4.9 ("only when the user … gives consent") and is stricter than SPEC §4.4, which asks for
    /// consent only for non-loopback endpoints; the Settings UI must present the same rule.
    /// </remarks>
    public static CaptionPipelineOptions FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var translation = settings.Translation;
        string source = settings.Languages.Source;
        TranslatorKind? translator = translation.Provider switch
        {
            TranslationProvider.Local => TranslatorKind.Local,
            TranslationProvider.OpenAiCompatible when translation.ConsentGiven &&
                !string.IsNullOrWhiteSpace(translation.Endpoint.BaseUrl) => TranslatorKind.Remote,
            _ => null,
        };

        return new CaptionPipelineOptions
        {
            Mode = settings.Captions.Mode,
            SourceLanguage = string.IsNullOrWhiteSpace(source) ||
                string.Equals(source.Trim(), LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase)
                ? null
                : source.Trim(),
            TargetLanguage = settings.Languages.Target.Trim(),
            VadEndSilenceMs = settings.Asr.VadEndMs,
            HideFillers = settings.Asr.HideFillers,
            Translator = translator,
            Glossary = translation.Glossary.Count == 0 ? null : Glossary.Create(translation.Glossary),
        };
    }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(CellsPerLine, 2, nameof(CellsPerLine));
        ArgumentOutOfRangeException.ThrowIfLessThan(VadEndSilenceMs, VadOptions.MinEndSilenceMs, nameof(VadEndSilenceMs));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(VadEndSilenceMs, VadOptions.MaxEndSilenceMs, nameof(VadEndSilenceMs));
        if (string.IsNullOrWhiteSpace(TargetLanguage) ||
            string.Equals(TargetLanguage.Trim(), LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The target language must be a language code.", nameof(TargetLanguage));
        }

        if (SourceLanguage is not null && string.IsNullOrWhiteSpace(SourceLanguage))
        {
            throw new ArgumentException("The source language must be null or a language code.", nameof(SourceLanguage));
        }
    }

    /// <summary>True when the change needs a new segmenter, decoder or translation scheduler.</summary>
    internal bool RecognitionDiffers(CaptionPipelineOptions other) =>
        !string.Equals(SourceLanguage, other.SourceLanguage, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(TargetLanguage, other.TargetLanguage, StringComparison.OrdinalIgnoreCase) ||
        VadEndSilenceMs != other.VadEndSilenceMs ||
        HideFillers != other.HideFillers ||
        Translator != other.Translator ||
        !string.Equals(Glossary?.Hash, other.Glossary?.Hash, StringComparison.Ordinal);
}
