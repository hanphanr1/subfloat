using System.Buffers;
using System.Globalization;
using System.Text;

namespace SubFloat.Engines.Translation.Local;

/// <summary>Input normalisation, bounded sentence segmentation and the packed UTF-8 batch format of the native shim.</summary>
internal static class OpusMtText
{
    /// <summary>Removes NUL/control/format characters, collapses whitespace to single spaces, repairs lone surrogates, and composes to NFC.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        Span<char> units = stackalloc char[2];
        bool pendingSpace = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                pendingSpace |= sb.Length > 0;
                continue;
            }

            if (rune.Value is not (0x200C or 0x200D) && Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            int written = rune.EncodeToUtf16(units);
            sb.Append(units[..written]);
        }

        string result = sb.ToString();
        return result.IsNormalized(NormalizationForm.FormC) ? result : result.Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Splits normalised text into sentence-aligned segments of at most <paramref name="maxSegmentChars"/> characters,
    /// packing short sentences together. Throws <see cref="OpusMtException"/> when more than <paramref name="maxSegments"/> are needed.
    /// </summary>
    public static IReadOnlyList<string> Segment(string text, int maxSegmentChars, int maxSegments)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegmentChars, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegments, 1);
        if (text.Length <= maxSegmentChars)
        {
            return [text];
        }

        var pieces = new List<(string Text, bool SpaceBefore)>();
        int start = 0;
        bool spaceBefore = false;
        while (start < text.Length)
        {
            int end = FindSentenceEnd(text, start);
            AddBounded(pieces, text[start..end], spaceBefore, maxSegmentChars);
            int next = end;
            while (next < text.Length && text[next] == ' ')
            {
                next++;
            }

            spaceBefore = next > end;
            start = next;
        }

        var segments = new List<string>();
        var current = new StringBuilder(maxSegmentChars);
        foreach ((string piece, bool space) in pieces)
        {
            int separator = current.Length > 0 && space ? 1 : 0;
            if (current.Length > 0 && current.Length + separator + piece.Length > maxSegmentChars)
            {
                segments.Add(current.ToString());
                current.Clear();
                separator = 0;
            }

            if (separator == 1)
            {
                current.Append(' ');
            }

            current.Append(piece);
        }

        if (current.Length > 0)
        {
            segments.Add(current.ToString());
        }

        if (segments.Count > maxSegments)
        {
            throw new OpusMtException(
                OpusMtErrorKind.InputTooLong,
                string.Create(CultureInfo.InvariantCulture, $"Source text needs more than {maxSegments} segments."));
        }

        return segments;
    }

    /// <summary>Joins translated segments: no separator for ja/zh targets, a single space otherwise.</summary>
    public static string Join(IEnumerable<string> segments, string targetLanguage)
    {
        if (segments is IReadOnlyList<string> list)
        {
            if (list.Count == 0)
            {
                return string.Empty;
            }

            if (list.Count == 1)
            {
                return list[0].Trim();
            }
        }

        string language = OpusMtRoute.NormalizeLanguage(targetLanguage);
        bool addSpace = language is not ("ja" or "zh");
        var sb = new StringBuilder();
        foreach (string segment in segments)
        {
            ReadOnlySpan<char> trimmed = segment.AsSpan().Trim();
            if (trimmed.IsEmpty)
            {
                continue;
            }

            if (addSpace && sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(trimmed);
        }

        return sb.ToString();
    }

    /// <summary>Packs lines as NUL-terminated UTF-8 into a buffer rented from <see cref="ArrayPool{T}.Shared"/>.</summary>
    public static byte[] PackUtf8(IReadOnlyList<string> lines, out int length)
    {
        length = 0;
        foreach (string line in lines)
        {
            length = checked(length + Encoding.UTF8.GetByteCount(line) + 1);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
        int offset = 0;
        foreach (string line in lines)
        {
            int written = Encoding.UTF8.GetBytes(line, buffer.AsSpan(offset));
            for (int i = offset; i < offset + written; i++)
            {
                if (buffer[i] == 0)
                {
                    buffer[i] = (byte)' ';
                }
            }

            offset += written;
            buffer[offset++] = 0;
        }

        return buffer;
    }

    public static string[] UnpackUtf8(byte[] buffer, int length, int count)
    {
        if (length < 0 || length > buffer.Length)
        {
            throw Malformed();
        }

        var lines = new string[count];
        int start = 0;
        for (int i = 0; i < count; i++)
        {
            int end = start < length ? Array.IndexOf(buffer, (byte)0, start, length - start) : -1;
            if (end < 0)
            {
                throw Malformed();
            }

            lines[i] = Encoding.UTF8.GetString(buffer, start, end - start);
            start = end + 1;
        }

        if (start != length)
        {
            throw Malformed();
        }

        return lines;
    }

    private static OpusMtException Malformed() =>
        new(OpusMtErrorKind.Internal, "The local translation engine returned a malformed batch.");

    private static int FindSentenceEnd(string text, int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            bool cjk = c is '。' or '！' or '？' or '．';
            if (!cjk && c is not ('.' or '!' or '?' or '…'))
            {
                continue;
            }

            int j = i + 1;
            while (j < text.Length && (text[j] is '.' or '!' or '?' or '…' or '。' or '！' or '？' or '"' or '\'' or '”' or '’' or ')' or '」' or '』'))
            {
                j++;
            }

            if (cjk || j == text.Length || text[j] == ' ')
            {
                return j;
            }

            i = j - 1;
        }

        return text.Length;
    }

    private static void AddBounded(List<(string Text, bool SpaceBefore)> pieces, string sentence, bool spaceBefore, int maxChars)
    {
        while (sentence.Length > maxChars)
        {
            int cut = sentence.LastIndexOf(' ', maxChars);
            bool atSpace = cut > 0;
            if (!atSpace)
            {
                cut = char.IsHighSurrogate(sentence[maxChars - 1]) ? maxChars - 1 : maxChars;
            }

            pieces.Add((sentence[..cut], spaceBefore));
            sentence = atSpace ? sentence[(cut + 1)..] : sentence[cut..];
            spaceBefore = atSpace;
        }

        if (sentence.Length > 0)
        {
            pieces.Add((sentence, spaceBefore));
        }
    }
}
