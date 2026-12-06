namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// Snapping of the unlocked overlay to the edges and centre of the monitor's work area (SPEC §5.2, 8 px), and the
/// clamp that keeps it fully on screen. Integer maths only: it runs on every mouse move of a drag.
/// </summary>
public static class OverlaySnap
{
    /// <summary>Snap distance in device-independent units; scaled per monitor by <see cref="ThresholdPixels"/>.</summary>
    public const double DistanceDips = 8;

    public static int ThresholdPixels(uint dpi) => DpiMath.ToPixels(DistanceDips, dpi);

    /// <summary>
    /// Moves <paramref name="rect"/> onto the nearest of the work area's start edge, end edge or centre on each axis
    /// when that is at most <paramref name="threshold"/> pixels away (edges win ties), then clamps it into the area.
    /// </summary>
    public static PixelRect Snap(PixelRect rect, PixelRect workArea, int threshold)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(threshold);

        int left = SnapAxis(rect.Left, rect.Width, workArea.Left, workArea.Width, threshold);
        int top = SnapAxis(rect.Top, rect.Height, workArea.Top, workArea.Height, threshold);
        return Clamp(rect with { Left = left, Top = top }, workArea);
    }

    /// <summary>
    /// Keeps <paramref name="rect"/> inside <paramref name="workArea"/> without resizing it; a rectangle larger than
    /// the area is pinned to the area's top-left corner.
    /// </summary>
    public static PixelRect Clamp(PixelRect rect, PixelRect workArea) => rect with
    {
        Left = ClampAxis(rect.Left, rect.Width, workArea.Left, workArea.Width),
        Top = ClampAxis(rect.Top, rect.Height, workArea.Top, workArea.Height),
    };

    private static int SnapAxis(int start, int size, int areaStart, int areaSize, int threshold)
    {
        int best = start;
        long bestDistance = (long)threshold + 1;
        Consider(areaStart, start, ref best, ref bestDistance);
        Consider(areaStart + areaSize - size, start, ref best, ref bestDistance);
        Consider(areaStart + ((areaSize - size) / 2), start, ref best, ref bestDistance);
        return best;
    }

    private static void Consider(int candidate, int start, ref int best, ref long bestDistance)
    {
        long distance = Math.Abs((long)candidate - start);
        if (distance < bestDistance)
        {
            best = candidate;
            bestDistance = distance;
        }
    }

    private static int ClampAxis(int start, int size, int areaStart, int areaSize) =>
        size >= areaSize ? areaStart : Math.Clamp(start, areaStart, areaStart + areaSize - size);
}

/// <summary>Which corner grip the user is dragging; the opposite edge stays put.</summary>
public enum ResizeEdge
{
    Left,
    Right,
}

/// <summary>Drag and resize maths for the unlocked overlay, in device pixels.</summary>
public static class OverlayDrag
{
    /// <summary>Smallest caption block width, in device-independent units.</summary>
    public const double MinWidthDips = 320;

    /// <summary>The window moved by the cursor delta since the drag started, snapped and kept on screen.</summary>
    public static PixelRect Move(PixelRect start, int dx, int dy, PixelRect workArea, int threshold) =>
        OverlaySnap.Snap(start with { Left = start.Left + dx, Top = start.Top + dy }, workArea, threshold);

    /// <summary>
    /// The window during a move drag that may cross monitors of different DPI (Per-Monitor-V2). The window takes the
    /// pixel size it has at <paramref name="monitor"/>'s DPI (capped to its work area), the point the cursor grabbed
    /// stays under the cursor at the same fraction of the window, and the result is snapped and kept inside the work
    /// area of <paramref name="monitor"/>, the monitor under the cursor. On one monitor this equals <see cref="Move"/>.
    /// </summary>
    /// <param name="start">Window rectangle when the drag started.</param>
    /// <param name="startDpi">DPI the window had when the drag started.</param>
    /// <param name="startCursorX">Cursor x when the drag started.</param>
    /// <param name="startCursorY">Cursor y when the drag started.</param>
    /// <param name="cursorX">Cursor x now.</param>
    /// <param name="cursorY">Cursor y now.</param>
    /// <param name="monitor">The monitor under the cursor now.</param>
    public static PixelRect MoveWithCursor(
        PixelRect start, uint startDpi, int startCursorX, int startCursorY, int cursorX, int cursorY, OverlayMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentOutOfRangeException.ThrowIfZero(startDpi);

        PixelRect area = monitor.WorkArea;
        int width = Math.Min(Rescale(start.Width, startDpi, monitor.Dpi), area.Width);
        int height = Math.Min(Rescale(start.Height, startDpi, monitor.Dpi), area.Height);
        int left = cursorX - Rescale(startCursorX - start.Left, (uint)Math.Max(start.Width, 0), (uint)width);
        int top = cursorY - Rescale(startCursorY - start.Top, (uint)Math.Max(start.Height, 0), (uint)height);
        return OverlaySnap.Snap(new PixelRect(left, top, width, height), area, OverlaySnap.ThresholdPixels(monitor.Dpi));
    }

    private static int Rescale(int value, uint from, uint to)
    {
        if (from == 0)
        {
            return 0;
        }

        return from == to ? value : (int)Math.Round(value * (double)to / from, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Width change from a corner grip: the dragged edge follows the cursor, the other edge stays, the width stays
    /// between <paramref name="minWidth"/> and the work area. Height is owned by the caption block and never changes.
    /// </summary>
    public static PixelRect Resize(PixelRect start, int dx, ResizeEdge edge, int minWidth, PixelRect workArea)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minWidth);

        if (edge == ResizeEdge.Right)
        {
            int right = Math.Clamp(start.Right + dx, start.Left + minWidth, Math.Max(start.Left + minWidth, workArea.Right));
            return start with { Width = right - start.Left };
        }

        int left = Math.Clamp(start.Left + dx, Math.Min(workArea.Left, start.Right - minWidth), start.Right - minWidth);
        return start with { Left = left, Width = start.Right - left };
    }
}
