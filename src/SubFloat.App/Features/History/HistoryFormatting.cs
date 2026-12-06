using System.Globalization;
using SubFloat.Core.History;
using SubFloat.Core.Languages;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.History;

/// <summary>
/// Pure, culture-safe formatting and matching helpers for the History page.
/// Produces fixed-width invariant timestamps suitable for tabular numeral alignment.
/// </summary>
public static class HistoryFormatting
{
    private static readonly CompareInfo SearchCompare = CultureInfo.InvariantCulture.CompareInfo;
    private const CompareOptions SearchOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    /// <summary>Formats a cue offset as fixed-width <c>HH:MM:SS</c> (negative values clamped to zero).</summary>
    public static string FormatOffsetTimestamp(TimeSpan offset)
    {
        TimeSpan clamped = offset < TimeSpan.Zero ? TimeSpan.Zero : offset;
        int totalHours = (int)clamped.TotalHours;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{totalHours:00}:{clamped.Minutes:00}:{clamped.Seconds:00}");
    }

    /// <summary>Compact fixed-width local date/time (<c>MM-dd HH:mm</c>) for 40 px session list rows.</summary>
    public static string FormatSessionShortDate(DateTimeOffset startedAt, TimeZoneInfo? timeZone = null)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(startedAt, timeZone ?? TimeZoneInfo.Local);
        return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Full fixed-width local date/time (<c>yyyy-MM-dd HH:mm</c>) for detail headers and tooltips.</summary>
    public static string FormatSessionFullDate(DateTimeOffset startedAt, TimeZoneInfo? timeZone = null)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(startedAt, timeZone ?? TimeZoneInfo.Local);
        return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Returns the trimmed session title or the localized untitled fallback.</summary>
    public static string ResolveSessionTitle(HistorySession session, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(localizer);

        string? title = session.Title?.Trim();
        return string.IsNullOrEmpty(title)
            ? localizer[HistoryPageCopy.Area, "Session_Untitled"]
            : title;
    }

    /// <summary>Formats the session's source/target language pair using the Core language catalog.</summary>
    public static string FormatLanguagePair(string? sourceLanguage, string? targetLanguage, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);

        string source = ResolveLanguageName(sourceLanguage, localizer);
        string target = ResolveLanguageName(targetLanguage, localizer);

        if (source.Length == 0 && target.Length == 0)
        {
            return string.Empty;
        }

        if (source.Length == 0)
        {
            return target;
        }

        if (target.Length == 0 || string.Equals(sourceLanguage, targetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return source;
        }

        return localizer.Format(HistoryPageCopy.Area, "LanguagePair_Format", source, target);
    }

    /// <summary>
    /// Case- and diacritic-insensitive substring match against source and translated transcript text.
    /// Allows Vietnamese users to search with or without tone marks without extra per-row allocations.
    /// </summary>
    public static bool MatchesSearch(HistoryEntry entry, string trimmedQuery)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrEmpty(trimmedQuery))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(entry.SourceText)
            && SearchCompare.IndexOf(entry.SourceText, trimmedQuery, SearchOptions) >= 0)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(entry.TranslationText)
            && SearchCompare.IndexOf(entry.TranslationText, trimmedQuery, SearchOptions) >= 0)
        {
            return true;
        }

        return false;
    }

    /// <summary>Formats a retention-days label using the active UI culture.</summary>
    public static string FormatRetentionDays(int days, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return days == 1
            ? localizer[HistoryPageCopy.Area, "Retention_OneDay"]
            : localizer.Format(HistoryPageCopy.Area, "Retention_Days", days);
    }

    private static string ResolveLanguageName(string? code, Localizer localizer)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        string trimmed = code.Trim();
        LanguageInfo? info = LanguageCatalog.FindByCode(trimmed);
        return info is not null
            ? info.GetDisplayName(localizer)
            : trimmed.ToUpperInvariant();
    }
}
