using System.Globalization;
using System.Text;

namespace SubFloat.Core.History;

/// <summary>
/// Streaming transcript exporters for SRT, WebVTT, and plain text across source, translation, and bilingual views
/// (SPEC AC12).
/// </summary>
/// <remarks>
/// Format contract:
/// <list type="bullet">
/// <item><description>Encoding: UTF-8 without BOM.</description></item>
/// <item><description>Line endings: LF (<c>\n</c>) across all platforms.</description></item>
/// <item><description>SRT: 1-based contiguous cue numbers, <c>HH:MM:SS,mmm --&gt; HH:MM:SS,mmm</c> timestamps. SRT has no escape syntax and players render <c>&lt;i&gt;</c>/<c>&lt;font&gt;</c>-style tags, so cue text <c>&lt;</c> and <c>&gt;</c> are replaced with the look-alike fullwidth <c>U+FF1C</c>/<c>U+FF1E</c>; this also neutralises <c>--&gt;</c> inside text.</description></item>
/// <item><description>VTT: <c>WEBVTT</c> header, <c>HH:MM:SS.mmm --&gt; HH:MM:SS.mmm</c> timestamps, cue text escapes <c>&amp;</c>, <c>&lt;</c>, and <c>&gt;</c> (which also neutralises <c>--&gt;</c>).</description></item>
/// <item><description>TXT: <c>[HH:MM:SS]</c> timestamp prefix; bilingual entries are separated by a blank line; text is written verbatim.</description></item>
/// <item><description>Invalid UTF-16 (lone surrogates) in entry text is replaced with <c>U+FFFD</c> in every format, never thrown.</description></item>
/// <item><description>Cue timing (SRT/VTT): every cue lasts at least <see cref="MinimumCueDuration"/>; a cue ends at the next cue's start when they overlap; a cue that would start before the previous cue's end (same start, out-of-order input) is delayed to that end, so no cue is ever zero-length, negative, overlapping, or hidden.</description></item>
/// <item><description>Order: entries are exported in the order given. <see cref="HistoryStore.ReadEntries(string)"/> already returns entries sorted by start offset within a bounded window.</description></item>
/// <item><description>Memory: O(1) streaming using a 1-cue lookahead buffer for overlap clamping; never materialises the full transcript in memory.</description></item>
/// </list>
/// </remarks>
public static class HistoryExporter
{
    /// <summary>
    /// Shortest SRT/VTT cue the exporters emit. A shorter, zero-length, or same-start cue is extended to this length;
    /// if the next cue starts within it, the next cue is delayed rather than overlapping or hiding this one.
    /// </summary>
    public static readonly TimeSpan MinimumCueDuration = TimeSpan.FromMilliseconds(MinimumCueDurationMs);

    private const long MinimumCueDurationMs = 500;
    private const int StreamWriterBufferBytes = 4096;
    private const string ReplacementChar = "\uFFFD";

    // Text is sanitised before encoding, so the replacement fallback is only a second line of defence.
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>Streams formatted transcript entries directly to <paramref name="writer"/>.</summary>
    public static void Export(
        IEnumerable<HistoryEntry> entries,
        TextWriter writer,
        HistoryExportFormat format,
        HistoryExportContent content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(writer);
        ValidateFormatAndContent(format, content);

        switch (format)
        {
            case HistoryExportFormat.Srt:
                ExportSubtitles(entries, writer, isVtt: false, content, cancellationToken);
                break;
            case HistoryExportFormat.Vtt:
                ExportSubtitles(entries, writer, isVtt: true, content, cancellationToken);
                break;
            case HistoryExportFormat.Txt:
                ExportText(entries, writer, content, cancellationToken);
                break;
        }
    }

    /// <summary>Streams formatted transcript entries as UTF-8 (without BOM) with LF endings to <paramref name="stream"/>.</summary>
    public static void Export(
        IEnumerable<HistoryEntry> entries,
        Stream stream,
        HistoryExportFormat format,
        HistoryExportContent content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
        {
            throw new ArgumentException("Target stream must be writable.", nameof(stream));
        }

        ValidateFormatAndContent(format, content);

        using var writer = new StreamWriter(stream, Utf8NoBom, StreamWriterBufferBytes, leaveOpen: true)
        {
            NewLine = "\n",
        };
        Export(entries, writer, format, content, cancellationToken);
        writer.Flush();
    }

    /// <summary>
    /// Streams formatted transcript entries to an owner-only temporary file in the target folder, flushes to disk,
    /// and atomically replaces <paramref name="filePath"/>. Cleans up the temporary file on error or cancellation.
    /// </summary>
    public static void ExportToFile(
        IEnumerable<HistoryEntry> entries,
        string filePath,
        HistoryExportFormat format,
        HistoryExportContent content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ValidateFormatAndContent(format, content);

        string targetPath = Path.GetFullPath(filePath);
        string directory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException("Target export path has no parent directory.", nameof(filePath));
        Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = StreamWriterBufferBytes,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = HistoryStore.OwnerReadWrite;
            }

            using (var stream = new FileStream(tempPath, options))
            {
                Export(entries, stream, format, content, cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static void ExportSubtitles(
        IEnumerable<HistoryEntry> entries,
        TextWriter writer,
        bool isVtt,
        HistoryExportContent content,
        CancellationToken cancellationToken)
    {
        if (isVtt)
        {
            writer.Write("WEBVTT\n");
        }

        // 1-cue lookahead lets us clamp overlapping cues in O(1) memory while streaming.
        bool hasPending = false;
        PendingCue pending = default;
        long cueNumber = 0;

        foreach (HistoryEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is null)
            {
                continue;
            }

            if (!TrySelectLines(entry, content, out string primary, out string? secondary))
            {
                continue;
            }

            long startMs = ToNonNegativeMilliseconds(entry.StartOffset);
            long endMs = Math.Max(startMs, ToNonNegativeMilliseconds(entry.EndOffset));

            if (hasPending)
            {
                long pendingEndMs = ResolveCueEnd(pending, nextStartMs: startMs);
                cueNumber++;
                WriteSubtitleCue(writer, isVtt, cueNumber, pending.StartMs, pendingEndMs, pending.Primary, pending.Secondary);

                // A cue never starts before the previous cue ends: out-of-order or same-start entries are delayed,
                // never hidden behind a zero-length cue.
                startMs = Math.Max(startMs, pendingEndMs);
                endMs = Math.Max(endMs, startMs);
            }

            pending = new PendingCue(startMs, endMs, primary, secondary);
            hasPending = true;
        }

        if (hasPending)
        {
            cueNumber++;
            WriteSubtitleCue(writer, isVtt, cueNumber, pending.StartMs, ResolveCueEnd(pending, nextStartMs: null), pending.Primary, pending.Secondary);
        }
    }

    /// <summary>
    /// End of <paramref name="cue"/>: its own end clamped to the next cue's start (overlap policy), but never shorter
    /// than <see cref="MinimumCueDuration"/>. When the next cue starts sooner than that, the next cue is delayed to
    /// this end instead, so every cue stays visible and cues never overlap.
    /// </summary>
    private static long ResolveCueEnd(in PendingCue cue, long? nextStartMs)
    {
        long endMs = nextStartMs is long next ? Math.Min(cue.EndMs, next) : cue.EndMs;
        return Math.Max(endMs, cue.StartMs + MinimumCueDurationMs);
    }

    private static void ExportText(
        IEnumerable<HistoryEntry> entries,
        TextWriter writer,
        HistoryExportContent content,
        CancellationToken cancellationToken)
    {
        bool wroteAny = false;
        Span<char> stampBuffer = stackalloc char[24];

        foreach (HistoryEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is null)
            {
                continue;
            }

            if (!TrySelectLines(entry, content, out string primary, out string? secondary))
            {
                continue;
            }

            if (wroteAny && content == HistoryExportContent.Bilingual)
            {
                writer.Write('\n');
            }

            long startMs = ToNonNegativeMilliseconds(entry.StartOffset);
            int stampLen = FormatTxtStamp(startMs, stampBuffer);
            writer.Write(stampBuffer[..stampLen]);
            writer.Write(' ');
            WriteNormalizedText(writer, primary, TextEscaping.None);
            writer.Write('\n');

            if (secondary is not null)
            {
                WriteNormalizedText(writer, secondary, TextEscaping.None);
                writer.Write('\n');
            }

            wroteAny = true;
        }
    }

    private static void WriteSubtitleCue(
        TextWriter writer,
        bool isVtt,
        long cueNumber,
        long startMs,
        long endMs,
        string primary,
        string? secondary)
    {
        if (isVtt || cueNumber > 1)
        {
            writer.Write('\n');
        }

        Span<char> buffer = stackalloc char[32];

        if (!isVtt)
        {
            cueNumber.TryFormat(buffer, out int numLen, provider: CultureInfo.InvariantCulture);
            writer.Write(buffer[..numLen]);
            writer.Write('\n');
        }

        char msSeparator = isVtt ? '.' : ',';
        int startLen = FormatSubtitleTimestamp(startMs, msSeparator, buffer);
        writer.Write(buffer[..startLen]);
        writer.Write(" --> ");
        int endLen = FormatSubtitleTimestamp(endMs, msSeparator, buffer);
        writer.Write(buffer[..endLen]);
        writer.Write('\n');

        TextEscaping escaping = isVtt ? TextEscaping.Vtt : TextEscaping.Srt;
        WriteNormalizedText(writer, primary, escaping);
        writer.Write('\n');

        if (secondary is not null)
        {
            WriteNormalizedText(writer, secondary, escaping);
            writer.Write('\n');
        }
    }

    private static bool TrySelectLines(
        HistoryEntry entry,
        HistoryExportContent content,
        out string primary,
        out string? secondary)
    {
        string? source = HasContent(entry.SourceText) ? entry.SourceText : null;
        string? translation = HasContent(entry.TranslationText) ? entry.TranslationText : null;

        switch (content)
        {
            case HistoryExportContent.Source:
                if (source is not null)
                {
                    primary = source;
                    secondary = null;
                    return true;
                }

                break;

            case HistoryExportContent.Translation:
                if (translation is not null)
                {
                    primary = translation;
                    secondary = null;
                    return true;
                }

                break;

            case HistoryExportContent.Bilingual:
                if (source is not null)
                {
                    primary = source;
                    secondary = translation;
                    return true;
                }

                if (translation is not null)
                {
                    primary = translation;
                    secondary = null;
                    return true;
                }

                break;
        }

        primary = string.Empty;
        secondary = null;
        return false;
    }

    private static bool HasContent(string? text) => !string.IsNullOrWhiteSpace(text);

    /// <summary>
    /// Writes text with CRLF/CR normalised to LF, blank lines collapsed so subtitle cues never split prematurely,
    /// lone surrogates replaced with <c>U+FFFD</c>, and the format's markup escaping.
    /// </summary>
    private static void WriteNormalizedText(TextWriter writer, string text, TextEscaping escaping)
    {
        ReadOnlySpan<char> remaining = text.AsSpan();
        bool wroteLine = false;

        while (!remaining.IsEmpty)
        {
            int breakIndex = remaining.IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line;
            if (breakIndex < 0)
            {
                line = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }
            else
            {
                line = remaining[..breakIndex];
                int nextIndex = breakIndex + 1;
                if (remaining[breakIndex] == '\r' && nextIndex < remaining.Length && remaining[nextIndex] == '\n')
                {
                    nextIndex++;
                }

                remaining = remaining[nextIndex..];
            }

            line = line.Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            if (wroteLine)
            {
                writer.Write('\n');
            }

            WriteEscaped(writer, line, escaping);
            wroteLine = true;
        }
    }

    /// <summary>
    /// Writes one line, replacing lone surrogates with <c>U+FFFD</c> and applying the format's escaping: WebVTT entity
    /// escaping (<c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>) or SRT fullwidth look-alikes for <c>&lt;</c>/<c>&gt;</c>.
    /// </summary>
    private static void WriteEscaped(TextWriter writer, ReadOnlySpan<char> span, TextEscaping escaping)
    {
        int segmentStart = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            string? replacement;
            if (char.IsHighSurrogate(c) && i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]))
            {
                i++; // Valid pair: keep both halves.
                continue;
            }
            else if (char.IsSurrogate(c))
            {
                replacement = ReplacementChar;
            }
            else
            {
                replacement = (escaping, c) switch
                {
                    (TextEscaping.Vtt, '&') => "&amp;",
                    (TextEscaping.Vtt, '<') => "&lt;",
                    (TextEscaping.Vtt, '>') => "&gt;",
                    (TextEscaping.Srt, '<') => "\uFF1C",
                    (TextEscaping.Srt, '>') => "\uFF1E",
                    _ => null,
                };
            }

            if (replacement is null)
            {
                continue;
            }

            if (i > segmentStart)
            {
                writer.Write(span[segmentStart..i]);
            }

            writer.Write(replacement);
            segmentStart = i + 1;
        }

        if (segmentStart < span.Length)
        {
            writer.Write(span[segmentStart..]);
        }
    }

    private static long ToNonNegativeMilliseconds(TimeSpan offset)
    {
        if (offset <= TimeSpan.Zero)
        {
            return 0;
        }

        return offset.Ticks / TimeSpan.TicksPerMillisecond;
    }

    private static int FormatSubtitleTimestamp(long totalMs, char msSeparator, Span<char> destination)
    {
        long hours = totalMs / 3_600_000;
        int minutes = (int)((totalMs / 60_000) % 60);
        int seconds = (int)((totalMs / 1_000) % 60);
        int millis = (int)(totalMs % 1_000);

        int pos = 0;
        hours.TryFormat(destination[pos..], out int hLen, "D2", CultureInfo.InvariantCulture);
        pos += hLen;
        destination[pos++] = ':';
        minutes.TryFormat(destination[pos..], out int mLen, "D2", CultureInfo.InvariantCulture);
        pos += mLen;
        destination[pos++] = ':';
        seconds.TryFormat(destination[pos..], out int sLen, "D2", CultureInfo.InvariantCulture);
        pos += sLen;
        destination[pos++] = msSeparator;
        millis.TryFormat(destination[pos..], out int msLen, "D3", CultureInfo.InvariantCulture);
        pos += msLen;
        return pos;
    }

    private static int FormatTxtStamp(long totalMs, Span<char> destination)
    {
        long hours = totalMs / 3_600_000;
        int minutes = (int)((totalMs / 60_000) % 60);
        int seconds = (int)((totalMs / 1_000) % 60);

        int pos = 0;
        destination[pos++] = '[';
        hours.TryFormat(destination[pos..], out int hLen, "D2", CultureInfo.InvariantCulture);
        pos += hLen;
        destination[pos++] = ':';
        minutes.TryFormat(destination[pos..], out int mLen, "D2", CultureInfo.InvariantCulture);
        pos += mLen;
        destination[pos++] = ':';
        seconds.TryFormat(destination[pos..], out int sLen, "D2", CultureInfo.InvariantCulture);
        pos += sLen;
        destination[pos++] = ']';
        return pos;
    }

    private static void ValidateFormatAndContent(HistoryExportFormat format, HistoryExportContent content)
    {
        if (!Enum.IsDefined(format))
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format.");
        }

        if (!Enum.IsDefined(content))
        {
            throw new ArgumentOutOfRangeException(nameof(content), content, "Unknown export content.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private readonly record struct PendingCue(long StartMs, long EndMs, string Primary, string? Secondary);

    private enum TextEscaping
    {
        None,
        Srt,
        Vtt,
    }
}
