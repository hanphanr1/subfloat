namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>A rectangle in physical (device) pixels of the virtual screen; right and bottom are exclusive.</summary>
public readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;

    public int Bottom => Top + Height;

    public double CenterX => Left + (Width / 2.0);

    public double CenterY => Top + (Height / 2.0);

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>
/// One display as the overlay sees it.
/// </summary>
/// <param name="Id">Stable id of the display (the GDI device name, for example <c>\\.\DISPLAY2</c>); compared ignoring case.</param>
/// <param name="Bounds">Whole monitor in device pixels.</param>
/// <param name="WorkArea">Monitor minus taskbar and docked bars, in device pixels.</param>
/// <param name="Dpi">Effective DPI of the monitor (96 = 100 %).</param>
/// <param name="IsPrimary">Whether this is the primary display.</param>
public sealed record OverlayMonitor(string Id, PixelRect Bounds, PixelRect WorkArea, uint Dpi, bool IsPrimary);
