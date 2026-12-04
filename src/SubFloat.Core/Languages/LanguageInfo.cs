using System.Globalization;
using SubFloat.Core.Localization;

namespace SubFloat.Core.Languages;

/// <summary>
/// Describes a language supported by SubFloat for transcription, translation, or UI display.
/// </summary>
public sealed record LanguageInfo(
    string Code,
    string NativeName,
    string VietnameseName,
    string EnglishName,
    string? DecoderCode,
    bool IsSourceOnly = false)
{
    public string GetDisplayName(Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return GetDisplayName(localizer.CurrentCulture);
    }

    public string GetDisplayName(CultureInfo? culture = null)
    {
        var lang = (culture ?? Localizer.DefaultCulture).TwoLetterISOLanguageName;
        return string.Equals(lang, "vi", StringComparison.OrdinalIgnoreCase) ? VietnameseName : EnglishName;
    }
}
