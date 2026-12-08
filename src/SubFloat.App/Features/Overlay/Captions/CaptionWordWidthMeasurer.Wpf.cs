using System.Windows.Media;
using SubFloat.Core.Text;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// Thread-safe, bounded glyph-advance width measurer snapshotted from a WPF <see cref="GlyphTypeface"/> on the UI thread.
/// Constructed on the UI thread when font or size changes and safely callable from the presenter's notification worker
/// thread with zero WPF cross-thread calls and zero per-lookup allocations once warmed.
/// </summary>
internal sealed class CaptionWordWidthMeasurer
{
    public const int MaxCachedWords = 512;

    // Cap snapshotted non-ASCII glyph entries so large multi-script fallback fonts remain strictly memory-bounded.
    private const int MaxSnapshottedNonAsciiGlyphs = 8_192;

    private readonly double[] _asciiAdvances;
    private readonly Dictionary<int, double>? _nonAsciiAdvances;
    private readonly double _fallbackCharWidth;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, double> _wordCache = new(MaxCachedWords, StringComparer.Ordinal);
    private readonly string?[] _evictionRing = new string?[MaxCachedWords];
    private int _evictionIndex;

    public CaptionWordWidthMeasurer(Typeface typeface, double fontSize, double fallbackCellEm)
    {
        ArgumentNullException.ThrowIfNull(typeface);
        double clampedSize = Math.Max(1.0, fontSize);
        _fallbackCharWidth = clampedSize * Math.Clamp(fallbackCellEm, 0.3, 1.5);

        // Snapshot glyph advances on the UI thread into immutable managed tables so the presenter worker
        // never makes undocumented cross-thread calls into WPF GlyphTypeface maps.
        var ascii = new double[128];
        Array.Fill(ascii, double.NaN);
        Dictionary<int, double>? nonAscii = null;

        if (typeface.TryGetGlyphTypeface(out GlyphTypeface? glyphTypeface) && glyphTypeface is not null)
        {
            IDictionary<int, ushort> charToGlyph = glyphTypeface.CharacterToGlyphMap;
            IDictionary<ushort, double> advanceWidths = glyphTypeface.AdvanceWidths;

            // Populate ASCII first via direct lookup so ASCII metrics are always complete even after breaking early
            // at the non-ASCII cap on large multi-script/CJK fallback fonts.
            for (int codePoint = 0; codePoint < ascii.Length; codePoint++)
            {
                if (charToGlyph.TryGetValue(codePoint, out ushort glyphIndex)
                    && advanceWidths.TryGetValue(glyphIndex, out double advanceEm)
                    && double.IsFinite(advanceEm)
                    && advanceEm >= 0)
                {
                    ascii[codePoint] = advanceEm * clampedSize;
                }
            }

            foreach (KeyValuePair<int, ushort> entry in charToGlyph)
            {
                int codePoint = entry.Key;
                if ((uint)codePoint < (uint)ascii.Length)
                {
                    continue;
                }

                if (nonAscii is not null && nonAscii.Count >= MaxSnapshottedNonAsciiGlyphs)
                {
                    break;
                }

                if (!advanceWidths.TryGetValue(entry.Value, out double advanceEm)
                    || !double.IsFinite(advanceEm)
                    || advanceEm < 0)
                {
                    continue;
                }

                nonAscii ??= new Dictionary<int, double>(256);
                nonAscii[codePoint] = advanceEm * clampedSize;
            }
        }

        _asciiAdvances = ascii;
        _nonAsciiAdvances = nonAscii;
    }

    public double Measure(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        // Single-character spans (including space) compute directly in O(1) without locking or touching the word cache.
        if (text.Length == 1)
        {
            return MeasureChar(text[0]);
        }

        lock (_gate)
        {
            Dictionary<string, double>.AlternateLookup<ReadOnlySpan<char>> lookup =
                _wordCache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(text, out double cached))
            {
                return cached;
            }
        }

        double width = MeasureUncached(text);
        lock (_gate)
        {
            Dictionary<string, double>.AlternateLookup<ReadOnlySpan<char>> lookup =
                _wordCache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(text, out double existing))
            {
                return existing;
            }

            if (_evictionRing[_evictionIndex] is { } evicted)
            {
                _wordCache.Remove(evicted);
            }

            string key = text.ToString();
            _wordCache[key] = width;
            _evictionRing[_evictionIndex] = key;
            _evictionIndex = (_evictionIndex + 1) % MaxCachedWords;
        }

        return width;
    }

    private double MeasureUncached(ReadOnlySpan<char> text)
    {
        double total = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                int codePoint = char.ConvertToUtf32(c, text[i + 1]);
                total += MeasureCodePoint(codePoint);
                i++;
                continue;
            }

            total += MeasureChar(c);
        }

        return total;
    }

    private double MeasureChar(char c) => MeasureCodePoint(c);

    private double MeasureCodePoint(int codePoint)
    {
        if ((uint)codePoint < (uint)_asciiAdvances.Length)
        {
            double asciiWidth = _asciiAdvances[codePoint];
            if (!double.IsNaN(asciiWidth))
            {
                return asciiWidth;
            }
        }
        else if (_nonAsciiAdvances is not null && _nonAsciiAdvances.TryGetValue(codePoint, out double unicodeWidth))
        {
            return unicodeWidth;
        }

        int cells = TextUnits.GetCellWidth(new System.Text.Rune(codePoint));
        return cells * _fallbackCharWidth;
    }
}
