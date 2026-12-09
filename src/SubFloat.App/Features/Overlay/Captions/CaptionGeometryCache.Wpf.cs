using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>Glyph outlines of one text run, frozen, with the advance used to place the run after it.</summary>
public sealed record CaptionGlyphRun(Geometry Geometry, double Advance, double Height);

/// <summary>Everything that changes a run's glyph outlines. Brushes and the outline pen do not: they apply at draw time.</summary>
public readonly record struct CaptionGeometryKey(string Text, Typeface Typeface, double FontSize, double PixelsPerDip);

/// <summary>
/// Shared, bounded cache of built glyph outlines for the caption lines of one view. A line that moves from slot 2 to
/// slot 1, or text that comes back, is drawn from here instead of being rebuilt. UI thread only.
/// </summary>
public sealed class CaptionGeometryCache
{
    /// <summary>Bounded LRU capacity covering committed prefixes, incremental appended tails, and promoted lines across 4 slots.</summary>
    public const int DefaultCapacity = 48;

    private readonly BoundedLruCache<CaptionGeometryKey, CaptionGlyphRun> _runs;

    public CaptionGeometryCache(int capacity = DefaultCapacity) => _runs = new BoundedLruCache<CaptionGeometryKey, CaptionGlyphRun>(capacity);

    /// <summary>Glyph runs built so far (cache misses); for tests and diagnostics.</summary>
    public long BuildCount { get; private set; }

    public int Count => _runs.Count;

    public CaptionGlyphRun Get(in CaptionGeometryKey key)
    {
        if (_runs.TryGet(key, out CaptionGlyphRun run))
        {
            return run;
        }

        var text = new FormattedText(
            key.Text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            key.Typeface,
            key.FontSize,
            Brushes.Black,
            key.PixelsPerDip);
        Geometry geometry = text.BuildGeometry(new Point(0, 0));
        geometry.Freeze();
        run = new CaptionGlyphRun(geometry, text.WidthIncludingTrailingWhitespace, text.Height);
        _runs.Set(key, run);
        BuildCount++;
        return run;
    }

    public void Clear() => _runs.Clear();
}
