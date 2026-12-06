using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SubFloat.App.Features.Demo;

/// <summary>Synthetic procedural scenes rendered behind the overlay during UI smoke tests (zero third-party media or brands).</summary>
public enum DemoBackdropKind
{
    /// <summary>Low-luminance dark studio geometric canvas.</summary>
    Dark,

    /// <summary>Pure white high-luminance canvas with subtle light wireframes (worst-case SPEC §5.2 contrast test).</summary>
    White,

    /// <summary>High-contrast alternating dark/white geometric stripes and shapes behind the caption region.</summary>
    Busy,
}

/// <summary>
/// Deterministic, zero-timer, frozen-resource procedural backdrop renderer for <see cref="ProceduralBackdropWindow"/>
/// and composed fallback / animation frame rendering. Contains zero real media, photos, or brand artwork.
/// </summary>
public static class ProceduralBackdropRenderer
{
    private static readonly SolidColorBrush PureWhite = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush WhitePanel = Freeze(new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6)));
    private static readonly SolidColorBrush WhiteAccentBlock = Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)));
    private static readonly Pen WhiteRulePen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0xDC, 0xDF, 0xE4))), 1.0));

    private static readonly LinearGradientBrush DarkGradient = Freeze(new LinearGradientBrush(
        Color.FromRgb(0x0E, 0x11, 0x17),
        Color.FromRgb(0x18, 0x1E, 0x2B),
        new Point(0, 0),
        new Point(1, 1)));

    private static readonly SolidColorBrush DarkCard = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x26)));
    private static readonly SolidColorBrush DarkBlock = Freeze(new SolidColorBrush(Color.FromRgb(0x20, 0x27, 0x36)));
    private static readonly SolidColorBrush DarkSoftGlow = Freeze(new SolidColorBrush(Color.FromArgb(0x28, 0x3B, 0x4E, 0x6B)));
    private static readonly Pen DarkGridPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF))), 1.0));

    private static readonly SolidColorBrush BusyDark = Freeze(new SolidColorBrush(Color.FromRgb(0x11, 0x14, 0x1C)));
    private static readonly SolidColorBrush BusyMid = Freeze(new SolidColorBrush(Color.FromRgb(0x52, 0x5B, 0x6E)));
    private static readonly SolidColorBrush BusyLight = Freeze(new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)));
    private static readonly SolidColorBrush BusySlate = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x33, 0x44)));
    private static readonly Pen BusyCrispPen = Freeze(new Pen(BusyDark, 2.0));

    public static void Draw(DrawingContext dc, Size size, DemoBackdropKind kind)
    {
        ArgumentNullException.ThrowIfNull(dc);
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        switch (kind)
        {
            case DemoBackdropKind.White:
                DrawWhite(dc, size);
                break;
            case DemoBackdropKind.Busy:
                DrawBusy(dc, size);
                break;
            default:
                DrawDark(dc, size);
                break;
        }
    }

    public static RenderTargetBitmap RenderToBitmap(int width, int height, DemoBackdropKind kind, double dpi = 96.0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);

        double scale = dpi / 96.0;
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            Draw(dc, new Size(width / scale, height / scale), kind);
        }

        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawDark(DrawingContext dc, Size size)
    {
        double w = size.Width;
        double h = size.Height;
        dc.DrawRectangle(DarkGradient, null, new Rect(0, 0, w, h));

        // Subtle architectural grid lines.
        const double step = 64.0;
        for (double x = step; x < w; x += step)
        {
            dc.DrawLine(DarkGridPen, new Point(x, 0), new Point(x, h));
        }

        for (double y = step; y < h; y += step)
        {
            dc.DrawLine(DarkGridPen, new Point(0, y), new Point(w, y));
        }

        // Abstract neutral studio stage shapes (no brands, no media).
        dc.DrawEllipse(DarkSoftGlow, null, new Point(w * 0.28, h * 0.32), w * 0.24, h * 0.26);
        dc.DrawEllipse(DarkSoftGlow, null, new Point(w * 0.76, h * 0.24), w * 0.18, h * 0.20);

        dc.DrawRoundedRectangle(DarkCard, DarkGridPen, new Rect(w * 0.06, h * 0.08, w * 0.56, h * 0.44), 10, 10);
        dc.DrawRoundedRectangle(DarkBlock, null, new Rect(w * 0.09, h * 0.13, w * 0.22, h * 0.04), 6, 6);
        dc.DrawRoundedRectangle(DarkBlock, null, new Rect(w * 0.09, h * 0.20, w * 0.48, h * 0.26), 8, 8);

        dc.DrawRoundedRectangle(DarkCard, DarkGridPen, new Rect(w * 0.66, h * 0.08, w * 0.28, h * 0.44), 10, 10);
        for (int row = 0; row < 4; row++)
        {
            dc.DrawRoundedRectangle(
                DarkBlock,
                null,
                new Rect(w * 0.69, h * (0.14 + (row * 0.09)), w * 0.22, h * 0.055),
                6,
                6);
        }
    }

    private static void DrawWhite(DrawingContext dc, Size size)
    {
        double w = size.Width;
        double h = size.Height;
        dc.DrawRectangle(PureWhite, null, new Rect(0, 0, w, h));

        // Keep the lower caption region pure #FFFFFF so contrast probes measure true worst-case white backing.
        dc.DrawRoundedRectangle(WhitePanel, WhiteRulePen, new Rect(w * 0.06, h * 0.08, w * 0.88, h * 0.38), 10, 10);
        dc.DrawRoundedRectangle(WhiteAccentBlock, null, new Rect(w * 0.10, h * 0.14, w * 0.30, h * 0.04), 6, 6);
        dc.DrawRoundedRectangle(WhiteAccentBlock, null, new Rect(w * 0.10, h * 0.22, w * 0.76, h * 0.03), 6, 6);
        dc.DrawRoundedRectangle(WhiteAccentBlock, null, new Rect(w * 0.10, h * 0.28, w * 0.68, h * 0.03), 6, 6);
        dc.DrawRoundedRectangle(WhiteAccentBlock, null, new Rect(w * 0.10, h * 0.34, w * 0.54, h * 0.03), 6, 6);
    }

    private static void DrawBusy(DrawingContext dc, Size size)
    {
        double w = size.Width;
        double h = size.Height;
        dc.DrawRectangle(BusyLight, null, new Rect(0, 0, w, h));

        // High-contrast vertical + checkerboard geometric tapestry crossing the caption zone.
        const int cols = 16;
        const int rows = 9;
        double cellW = w / cols;
        double cellH = h / rows;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                Brush fill = ((r + c) % 4) switch
                {
                    0 => BusyDark,
                    1 => PureWhite,
                    2 => BusyMid,
                    _ => BusyLight,
                };
                dc.DrawRectangle(fill, null, new Rect(c * cellW, r * cellH, cellW + 0.5, cellH + 0.5));
            }
        }

        // Bold diagonal high-contrast bands directly through the lower half behind the caption overlay.
        double bandWidth = w * 0.07;
        for (int i = -2; i < 14; i++)
        {
            double x = i * bandWidth * 1.6;
            Brush bandBrush = i % 2 == 0 ? PureWhite : BusyDark;
            var geom = new StreamGeometry();
            using (StreamGeometryContext ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(x, 0), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(x + bandWidth, 0), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(x + bandWidth - (h * 0.45), h), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(x - (h * 0.45), h), isStroked: false, isSmoothJoin: false);
            }

            geom.Freeze();
            dc.DrawGeometry(bandBrush, null, geom);
        }

        // Sharp geometric cards layered in the upper and lower regions for high-frequency edge transitions.
        dc.DrawRoundedRectangle(BusySlate, BusyCrispPen, new Rect(w * 0.08, h * 0.10, w * 0.34, h * 0.30), 10, 10);
        dc.DrawRoundedRectangle(PureWhite, BusyCrispPen, new Rect(w * 0.54, h * 0.12, w * 0.38, h * 0.28), 10, 10);
        dc.DrawRoundedRectangle(BusyDark, BusyCrispPen, new Rect(w * 0.14, h * 0.58, w * 0.24, h * 0.24), 8, 8);
        dc.DrawRoundedRectangle(PureWhite, BusyCrispPen, new Rect(w * 0.62, h * 0.58, w * 0.24, h * 0.24), 8, 8);
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze)
        {
            freezable.Freeze();
        }

        return freezable;
    }
}
