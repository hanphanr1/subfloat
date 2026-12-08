using System.Windows.Media;
using SubFloat.Core.Text;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// Thread-safe, bounded glyph-advance width measurer backed by WPF <see cref="GlyphTypeface"/>.
/// Constructed on the UI thread when font or size changes and safely callable from the presenter's
/// notification worker thread with zero WPF dispatcher round-trips and zero per-lookup allocations once warmed.
/// </summary>
internal sealed class CaptionWordWidthMeasurer
{
    public const int MaxCachedWords = 512;

    private readonly GlyphTypeface? _glyphTypeface;
    private readonly double _fontSize;
    private readonly double _fallbackCharWidth;
    private readonly Lock _gate = new();
    private readonly BoundedLruCache<string, double> _wordCache = new(MaxCachedWords);

    public CaptionWordWidthMeasurer(Typeface typeface, double fontSize, double fallbackCellEm)
    {
        ArgumentNullException.ThrowIfNull(typeface);
        _fontSize = Math.Max(1.0, fontSize);
        _fallbackCharWidth = _fontSize * Math.Clamp(fallbackCellEm, 0.3, 1.5);
        typeface.TryGetGlyphTypeface(out _glyphTypeface);
    }

    public double Measure(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        // Single-character spans (including space) compute directly in O(1) without touching the word cache.
        if (text.Length == 1)
        {
            return MeasureChar(text[0]);
        }

        string key = text.ToString();
        lock (_gate)
        {
            if (_wordCache.TryGet(key, out double cached))
            {
                return cached;
            }
        }

        double width = MeasureUncached(text);
        lock (_gate)
        {
            _wordCache.Set(key, width);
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
        if (_glyphTypeface is not null
            && _glyphTypeface.CharacterToGlyphMap.TryGetValue(codePoint, out ushort glyphIndex)
            && _glyphTypeface.AdvanceWidths.TryGetValue(glyphIndex, out double advanceEm))
        {
            return advanceEm * _fontSize;
        }

        int cells = TextUnits.GetCellWidth(new System.Text.Rune(codePoint));
        return cells * _fallbackCharWidth;
    }
}
