using System.Globalization;
using System.Text;

namespace SubFloat.Core.History;

/// <summary>
/// Cross-platform filename and session-id sanitisation for history storage and exports.
/// Blocks path traversal, invalid Windows/Unix characters, bidirectional control overrides, trailing dots/spaces,
/// and reserved Windows device names.
/// </summary>
public static class HistoryFileName
{
    /// <summary>Default maximum character length of a sanitised export base name (excluding extension).</summary>
    public const int DefaultMaxBaseNameLength = 80;

    /// <summary>Maximum character length of a history session identifier.</summary>
    public const int MaxSessionIdLength = 100;

    private const string DefaultFallback = "transcript";

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>
    /// Sanitises an arbitrary display name into a safe single file-name component (no directory separators,
    /// no <c>..</c>, no control characters, no trailing dot/space, no Windows reserved device name, bounded length).
    /// </summary>
    public static string Sanitize(string? name, string fallback = DefaultFallback, int maxLength = DefaultMaxBaseNameLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);

        string cleaned = CleanCore(name, maxLength);
        if (cleaned.Length == 0)
        {
            string effectiveFallback = string.IsNullOrWhiteSpace(fallback) ? DefaultFallback : fallback;
            cleaned = CleanCore(effectiveFallback, maxLength);
            if (cleaned.Length == 0)
            {
                cleaned = "_";
            }
        }

        if (IsWindowsReservedName(cleaned))
        {
            cleaned = maxLength == 1 ? "_" : TruncateSafe("_" + cleaned, maxLength);
        }

        return cleaned;
    }

    /// <summary>Returns the canonical lowercase file extension for <paramref name="format"/>.</summary>
    public static string GetExtension(HistoryExportFormat format) => format switch
    {
        HistoryExportFormat.Srt => ".srt",
        HistoryExportFormat.Vtt => ".vtt",
        HistoryExportFormat.Txt => ".txt",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format."),
    };

    /// <summary>Builds a sanitised export file name (with extension) from session metadata and export options.</summary>
    public static string SuggestExportFileName(
        HistorySession session,
        HistoryExportFormat format,
        HistoryExportContent content,
        int maxBaseNameLength = DefaultMaxBaseNameLength)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBaseNameLength, 1);

        string stamp = session.StartedAt.UtcDateTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string variant = content switch
        {
            HistoryExportContent.Source => "source",
            HistoryExportContent.Translation => "translation",
            HistoryExportContent.Bilingual => "bilingual",
            _ => throw new ArgumentOutOfRangeException(nameof(content), content, "Unknown export content."),
        };

        string rawBase;
        int overhead = stamp.Length + variant.Length + 2;
        if (!string.IsNullOrWhiteSpace(session.Title) && maxBaseNameLength > overhead)
        {
            string cleanTitle = CleanCore(session.Title, maxBaseNameLength - overhead);
            rawBase = cleanTitle.Length > 0 ? $"{stamp}_{cleanTitle}_{variant}" : $"{stamp}_{variant}";
        }
        else if (!string.IsNullOrWhiteSpace(session.Title))
        {
            rawBase = $"{stamp}_{session.Title}_{variant}";
        }
        else
        {
            rawBase = $"{stamp}_{variant}";
        }

        string safeBase = Sanitize(rawBase, fallback: DefaultFallback, maxLength: maxBaseNameLength);
        return safeBase + GetExtension(format);
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="sessionId"/> is a strictly valid, filename-safe session identifier
    /// (ASCII letters, digits, <c>-</c>, <c>_</c>, bounded length, not a Windows reserved device name).
    /// </summary>
    public static bool IsValidSessionId(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length > MaxSessionIdLength)
        {
            return false;
        }

        for (int i = 0; i < sessionId.Length; i++)
        {
            char c = sessionId[i];
            bool ok = (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9')
                || c == '-'
                || c == '_';
            if (!ok)
            {
                return false;
            }
        }

        return !IsWindowsReservedName(sessionId);
    }

    internal static void ValidateSessionId(string sessionId)
    {
        if (!IsValidSessionId(sessionId))
        {
            // Never echo untrusted input in the exception message.
            throw new ArgumentException("History session id is invalid.", nameof(sessionId));
        }
    }

    internal static string ResolveSessionPath(string directoryPath, string sessionId)
    {
        ValidateSessionId(sessionId);

        string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        string candidate = Path.GetFullPath(Path.Combine(fullDirectory, sessionId + ".jsonl"));
        string? parent = Path.GetDirectoryName(candidate);

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(parent, fullDirectory, pathComparison))
        {
            throw new ArgumentException("History session id resolves outside the history directory.", nameof(sessionId));
        }

        return candidate;
    }

    private static string CleanCore(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(raw.Length, maxLength));
        bool previousUnderscore = false;

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (IsForbiddenCharacter(c))
            {
                if (!previousUnderscore)
                {
                    builder.Append('_');
                    previousUnderscore = true;
                }

                continue;
            }

            if (c == '.' && builder.Length > 0 && builder[^1] == '.')
            {
                // Replace any ".." run so parent-directory traversal patterns cannot appear.
                builder[^1] = '_';
                previousUnderscore = true;
                continue;
            }

            if (c == '_')
            {
                if (!previousUnderscore)
                {
                    builder.Append('_');
                    previousUnderscore = true;
                }

                continue;
            }

            builder.Append(c);
            previousUnderscore = false;
        }

        string collapsed = builder.ToString().Trim(' ', '\t', '.', '_');
        if (collapsed.Length == 0)
        {
            return string.Empty;
        }

        while (collapsed.Contains("..", StringComparison.Ordinal))
        {
            collapsed = collapsed.Replace("..", "_", StringComparison.Ordinal);
        }

        collapsed = collapsed.Trim(' ', '\t', '.', '_');
        return collapsed.Length == 0 ? string.Empty : TruncateSafe(collapsed, maxLength);
    }

    private static string TruncateSafe(string value, int maxLength)
    {
        if (value.Length > maxLength)
        {
            int length = maxLength;
            if (length > 0 && char.IsHighSurrogate(value[length - 1]))
            {
                length--;
            }

            value = value[..length];
        }

        return value.TrimEnd(' ', '\t', '.');
    }

    private static bool IsForbiddenCharacter(char c)
    {
        if (c <= 0x1F || c == 0x7F)
        {
            return true;
        }

        // Bidirectional text control characters that can spoof filenames/extensions.
        if ((c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c is '\u200E' or '\u200F' or '\u061C')
        {
            return true;
        }

        return c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|';
    }

    private static bool IsWindowsReservedName(string name)
    {
        int dotIndex = name.IndexOf('.');
        string stem = (dotIndex >= 0 ? name[..dotIndex] : name).TrimEnd(' ', '\t');
        return WindowsReservedNames.Contains(stem);
    }
}
