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
        int bestDistance = threshold + 1;
        Consider(areaStart, start, ref best, ref bestDistance);
        Consider(areaStart + areaSize - size, start, ref best, ref bestDistance);
        Consider(areaStart + ((areaSize - size) / 2), start, ref best, ref bestDistance);
        return best;
    }

    private static void Consider(int candidate, int start, ref int best, ref int bestDistance)
    {
        int distance = Math.Abs(candidate - start);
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
