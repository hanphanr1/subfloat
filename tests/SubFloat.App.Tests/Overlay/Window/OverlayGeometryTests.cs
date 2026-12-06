using SubFloat.App.Features.Overlay.Windowing;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Windowing;

/// <summary>DPI conversion, 8 px snapping, drag and resize maths (SPEC §5.2), all in device pixels.</summary>
public sealed class OverlayGeometryTests
{
    private static readonly PixelRect WorkArea = new(0, 0, 1920, 1040);

    [Theory]
    [InlineData(96u, 1.0)]
    [InlineData(120u, 1.25)]
    [InlineData(144u, 1.5)]
    [InlineData(192u, 2.0)]
    public void Scale_is_dpi_over_96(uint dpi, double expected)
    {
        Assert.Equal(expected, DpiMath.Scale(dpi));
    }

    [Theory]
    [InlineData(8.0, 96u, 8)]
    [InlineData(8.0, 120u, 10)]
    [InlineData(8.0, 144u, 12)]
    [InlineData(8.0, 192u, 16)]
    [InlineData(1.0, 120u, 1)] // 1.25 rounds to 1
    [InlineData(2.0, 120u, 3)] // 2.5 rounds away from zero
    [InlineData(-2.0, 120u, -3)]
    [InlineData(960.0, 144u, 1440)]
    public void Dips_convert_to_whole_device_pixels(double dips, uint dpi, int expected)
    {
        Assert.Equal(expected, DpiMath.ToPixels(dips, dpi));
    }

    [Theory]
    [InlineData(1440, 144u, 960.0)]
    [InlineData(10, 120u, 8.0)]
    [InlineData(0, 192u, 0.0)]
    public void Device_pixels_convert_back_to_dips(int pixels, uint dpi, double expected)
    {
        Assert.Equal(expected, DpiMath.ToDips(pixels, dpi), precision: 10);
    }

    [Theory]
    [InlineData(96u)]
    [InlineData(120u)]
    [InlineData(144u)]
    [InlineData(168u)]
    [InlineData(192u)]
    public void Round_trip_through_dips_keeps_the_pixel_value(uint dpi)
    {
        for (int px = -50; px <= 4000; px += 7)
        {
            Assert.Equal(px, DpiMath.ToPixels(DpiMath.ToDips(px, dpi), dpi));
        }
    }

    [Fact]
    public void Zero_dpi_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DpiMath.Scale(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DpiMath.ToPixels(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DpiMath.ToDips(1, 0));
    }

    [Theory]
    [InlineData(96u, 8)]
    [InlineData(144u, 12)]
    [InlineData(192u, 16)]
    public void Snap_threshold_is_8_dips_in_device_pixels(uint dpi, int expected)
    {
        Assert.Equal(8.0, OverlaySnap.DistanceDips);
        Assert.Equal(expected, OverlaySnap.ThresholdPixels(dpi));
    }

    [Theory]
    [InlineData(8, 0)] // 8 px from the left edge: snaps
    [InlineData(9, 9)] // 9 px: stays
    [InlineData(-8, 0)] // overshoot by 8 snaps back (and is clamped anyway)
    [InlineData(1912, 1920 - 800)] // right edge would be at 2712 -> clamped into the work area
    [InlineData(1128, 1120)] // right edge 1928 -> 8 px past 1920: snaps to the right edge
    [InlineData(1111, 1111)] // right edge 1911: 9 px inside, stays
    [InlineData(555, 560)] // centre 955 vs work-area centre 960: snaps to centre
    [InlineData(551, 551)] // centre 951: 9 px away, stays
    public void Horizontal_snapping_to_edges_and_centre(int left, int expectedLeft)
    {
        var rect = new PixelRect(left, 500, 800, 100);

        PixelRect snapped = OverlaySnap.Snap(rect, WorkArea, threshold: 8);

        Assert.Equal(expectedLeft, snapped.Left);
        Assert.Equal(800, snapped.Width);
        Assert.Equal(100, snapped.Height);
    }

    [Theory]
    [InlineData(6, 0)]
    [InlineData(934, 940)] // bottom 1034 -> 6 px above the work-area bottom 1040
    [InlineData(467, 470)] // centre 517 vs 520
    [InlineData(300, 300)]
    public void Vertical_snapping_to_edges_and_centre(int top, int expectedTop)
    {
        var rect = new PixelRect(300, top, 800, 100);

        PixelRect snapped = OverlaySnap.Snap(rect, WorkArea, threshold: 8);

        Assert.Equal(expectedTop, snapped.Top);
        Assert.Equal(300, snapped.Left);
    }

    [Fact]
    public void Nearest_candidate_wins_when_two_are_within_the_threshold()
    {
        // Work area 0..40 wide, window 20 wide: left edge candidate 0, centre candidate 10, right candidate 20.
        var area = new PixelRect(0, 0, 40, 40);
        var rect = new PixelRect(7, 0, 20, 10);

        PixelRect snapped = OverlaySnap.Snap(rect, area, threshold: 8);

        Assert.Equal(10, snapped.Left);
    }

    [Fact]
    public void Snapping_respects_a_work_area_that_does_not_start_at_zero()
    {
        var area = new PixelRect(-1920, 200, 1920, 1080);
        var rect = new PixelRect(-1915, 1175, 600, 100);

        PixelRect snapped = OverlaySnap.Snap(rect, area, threshold: 8);

        Assert.Equal(-1920, snapped.Left);
        Assert.Equal(1180, snapped.Top);
    }

    [Fact]
    public void A_window_larger_than_the_work_area_is_pinned_to_its_top_left()
    {
        var area = new PixelRect(100, 100, 500, 300);

        PixelRect clamped = OverlaySnap.Clamp(new PixelRect(400, 400, 800, 600), area);

        Assert.Equal(new PixelRect(100, 100, 800, 600), clamped);
    }

    [Fact]
    public void Clamp_keeps_a_window_fully_inside_the_work_area()
    {
        Assert.Equal(new PixelRect(0, 0, 200, 100), OverlaySnap.Clamp(new PixelRect(-50, -60, 200, 100), WorkArea));
        Assert.Equal(new PixelRect(1720, 940, 200, 100), OverlaySnap.Clamp(new PixelRect(1900, 1000, 200, 100), WorkArea));
    }

    [Fact]
    public void Negative_threshold_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OverlaySnap.Snap(new PixelRect(0, 0, 10, 10), WorkArea, threshold: -1));
    }

    [Fact]
    public void Drag_moves_by_the_cursor_delta_then_snaps()
    {
        var start = new PixelRect(500, 500, 800, 100);

        PixelRect moved = OverlayDrag.Move(start, dx: 100, dy: -50, WorkArea, threshold: 8);
        PixelRect snapped = OverlayDrag.Move(start, dx: 57, dy: 0, WorkArea, threshold: 8);

        Assert.Equal(new PixelRect(600, 450, 800, 100), moved);
        Assert.Equal(560, snapped.Left); // 557 is 3 px from the centred position 560
    }

    [Fact]
    public void Resize_from_the_right_grip_changes_only_the_width()
    {
        var start = new PixelRect(500, 500, 800, 100);

        PixelRect wider = OverlayDrag.Resize(start, dx: 120, ResizeEdge.Right, minWidth: 320, WorkArea);
        PixelRect clampedMin = OverlayDrag.Resize(start, dx: -700, ResizeEdge.Right, minWidth: 320, WorkArea);
        PixelRect clampedMax = OverlayDrag.Resize(start, dx: 5000, ResizeEdge.Right, minWidth: 320, WorkArea);

        Assert.Equal(new PixelRect(500, 500, 920, 100), wider);
        Assert.Equal(new PixelRect(500, 500, 320, 100), clampedMin);
        Assert.Equal(new PixelRect(500, 500, 1420, 100), clampedMax);
    }

    [Fact]
    public void Resize_from_the_left_grip_keeps_the_right_edge()
    {
        var start = new PixelRect(500, 500, 800, 100);

        PixelRect wider = OverlayDrag.Resize(start, dx: -120, ResizeEdge.Left, minWidth: 320, WorkArea);
        PixelRect clampedMin = OverlayDrag.Resize(start, dx: 700, ResizeEdge.Left, minWidth: 320, WorkArea);
        PixelRect clampedMax = OverlayDrag.Resize(start, dx: -5000, ResizeEdge.Left, minWidth: 320, WorkArea);

        Assert.Equal(new PixelRect(380, 500, 920, 100), wider);
        Assert.Equal(new PixelRect(980, 500, 320, 100), clampedMin);
        Assert.Equal(new PixelRect(0, 500, 1300, 100), clampedMax);
    }

    [Fact]
    public void Maximum_threshold_snaps_to_the_nearest_candidate_without_overflowing()
    {
        var rect = new PixelRect(300, 300, 800, 100);

        PixelRect snapped = OverlaySnap.Snap(rect, WorkArea, threshold: int.MaxValue);

        Assert.Equal(560, snapped.Left); // centre (260 px away) beats the left edge (300 px)
        Assert.Equal(470, snapped.Top); // centre (170 px away) beats the top edge (300 px)
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, -50)]
    [InlineData(57, 0)]
    [InlineData(-600, 700)]
    [InlineData(3000, 3000)]
    public void Cursor_move_on_one_monitor_equals_the_delta_move(int dx, int dy)
    {
        var monitor = new OverlayMonitor("A", new PixelRect(0, 0, 1920, 1080), WorkArea, 96, IsPrimary: true);
        var start = new PixelRect(500, 500, 800, 100);

        PixelRect moved = OverlayDrag.MoveWithCursor(start, 96, 900, 550, 900 + dx, 550 + dy, monitor);

        Assert.Equal(OverlayDrag.Move(start, dx, dy, WorkArea, threshold: 8), moved);
    }

    [Fact]
    public void Drag_from_100_to_150_percent_keeps_the_window_on_screen_and_under_the_cursor()
    {
        // 100 % primary on the left, 150 % monitor to its right.
        var low = new OverlayMonitor("LOW", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 96, IsPrimary: true);
        var high = new OverlayMonitor("HIGH", new PixelRect(1920, 0, 3840, 2160), new PixelRect(1920, 0, 3840, 2100), 144, IsPrimary: false);
        var start = new PixelRect(480, 800, 960, 120);

        PixelRect last = SweepRight(start, startDpi: 96, grabX: 960, grabY: 850, toX: high.WorkArea.Right - 1, [low, high]);

        Assert.Equal(new PixelRect(high.WorkArea.Right - 1440, last.Top, 1440, 180), last); // flush right, not off-screen
    }

    [Fact]
    public void Drag_from_150_to_100_percent_reaches_the_far_edge_of_the_smaller_monitor()
    {
        // 150 % monitor on the left, 100 % primary to its right.
        var high = new OverlayMonitor("HIGH", new PixelRect(-3840, 0, 3840, 2160), new PixelRect(-3840, 0, 3840, 2100), 144, IsPrimary: false);
        var low = new OverlayMonitor("LOW", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 96, IsPrimary: true);
        var start = new PixelRect(-2640, 810, 1440, 180);

        PixelRect last = SweepRight(start, startDpi: 144, grabX: -1920, grabY: 900, toX: low.WorkArea.Right - 1, [high, low]);

        Assert.Equal(new PixelRect(low.WorkArea.Right - 960, last.Top, 960, 120), last); // reaches the right edge
    }

    [Fact]
    public void Cursor_drag_maths_allocates_nothing()
    {
        var low = new OverlayMonitor("LOW", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 96, IsPrimary: true);
        var high = new OverlayMonitor("HIGH", new PixelRect(1920, 0, 3840, 2160), new PixelRect(1920, 0, 3840, 2100), 144, IsPrimary: false);
        OverlayMonitor[] monitors = [low, high];
        var start = new PixelRect(480, 800, 960, 120);
        int sink = MoveOnce(start, monitors, 960);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int x = 0; x < 10_000; x++)
        {
            sink += MoveOnce(start, monitors, x % 5760);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.NotEqual(int.MinValue, sink);
    }

    private static int MoveOnce(PixelRect start, OverlayMonitor[] monitors, int cursorX)
    {
        OverlayMonitor monitor = OverlayMonitors.FromPoint(monitors, cursorX, 850);
        return OverlayDrag.MoveWithCursor(start, 96, 960, 850, cursorX, 850, monitor).Left;
    }

    /// <summary>
    /// Moves the cursor right one pixel at a time and checks every step: the window is fully inside the work area of
    /// the monitor under the cursor at that monitor's DPI size, the cursor stays inside the window, and the window
    /// never moves backwards (no stall-then-jump-back or early jump to the next monitor).
    /// </summary>
    private static PixelRect SweepRight(
        PixelRect start, uint startDpi, int grabX, int grabY, int toX, IReadOnlyList<OverlayMonitor> monitors)
    {
        PixelRect previous = start;
        for (int x = grabX; x <= toX; x++)
        {
            OverlayMonitor monitor = OverlayMonitors.FromPoint(monitors, x, grabY);
            PixelRect moved = OverlayDrag.MoveWithCursor(start, startDpi, grabX, grabY, x, grabY, monitor);
            PixelRect area = monitor.WorkArea;

            Assert.Equal(DpiMath.ToPixels(DpiMath.ToDips(start.Width, startDpi), monitor.Dpi), moved.Width);
            Assert.True(moved.Left >= area.Left && moved.Right <= area.Right, $"cursor {x}: {moved} outside {area}");
            Assert.True(moved.Top >= area.Top && moved.Bottom <= area.Bottom, $"cursor {x}: {moved} outside {area}");
            Assert.True(x >= moved.Left && x < moved.Right, $"cursor {x} left the window {moved}");
            Assert.True(moved.Left >= previous.Left, $"cursor {x}: window went back from {previous.Left} to {moved.Left}");
            previous = moved;
        }

        return previous;
    }

    [Fact]
    public void PixelRect_exposes_edges_and_centre()
    {
        var rect = new PixelRect(10, 20, 101, 51);

        Assert.Equal(111, rect.Right);
        Assert.Equal(71, rect.Bottom);
        Assert.Equal(60.5, rect.CenterX);
        Assert.Equal(45.5, rect.CenterY);
        Assert.True(rect.Contains(10, 20));
        Assert.False(rect.Contains(111, 20));
    }
}
