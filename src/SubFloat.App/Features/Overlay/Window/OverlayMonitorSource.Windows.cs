using System.Runtime.InteropServices;

namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// A snapshot of the connected displays. Taken when the overlay is placed, when a drag starts and when Windows
/// reports a display or work-area change; never on a timer.
/// </summary>
public static class OverlayMonitorSource
{
    private static readonly OverlayNative.MonitorEnumProc Callback = OnMonitor;

    public static IReadOnlyList<OverlayMonitor> Snapshot()
    {
        var monitors = new List<OverlayMonitor>(4);
        GCHandle handle = GCHandle.Alloc(monitors);
        try
        {
            _ = OverlayNative.EnumDisplayMonitors(0, 0, Callback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return monitors;
    }

    private static bool OnMonitor(nint monitor, nint hdc, nint rect, nint data)
    {
        var info = new OverlayNative.MonitorInfoEx { Size = Marshal.SizeOf<OverlayNative.MonitorInfoEx>() };
        if (!OverlayNative.GetMonitorInfo(monitor, ref info))
        {
            return true;
        }

        uint dpi = OverlayNative.GetDpiForMonitor(monitor, OverlayNative.MdtEffectiveDpi, out uint dpiX, out _) == 0 && dpiX > 0
            ? dpiX
            : DpiMath.BaseDpi;
        var monitors = (List<OverlayMonitor>)GCHandle.FromIntPtr(data).Target!;
        monitors.Add(new OverlayMonitor(
            info.Device,
            info.Monitor.ToPixelRect(),
            info.Work.ToPixelRect(),
            dpi,
            (info.Flags & OverlayNative.MonitorInfoFPrimary) != 0));
        return true;
    }
}
