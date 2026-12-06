using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>Where the overlay goes: the monitor, the rectangle in device pixels, and whether the remembered monitor was gone.</summary>
public readonly record struct OverlayPlacementResult(OverlayMonitor Monitor, PixelRect Rect, bool FellBack);

/// <summary>Position presets: the non-drag way to place the overlay (SPEC §5.2, ship gate item 9).</summary>
public static class OverlayPresets
{
    /// <summary>Gap between a preset-placed overlay and the work-area edges, in device-independent units.</summary>
    public const double EdgeMarginDips = 48;

    public static int EdgeMarginPixels(uint dpi) => DpiMath.ToPixels(EdgeMarginDips, dpi);

    /// <summary>
    /// The rectangle of a <paramref name="width"/> × <paramref name="height"/> window at <paramref name="preset"/>,
    /// kept inside <paramref name="workArea"/>. <see cref="OverlayPreset.Custom"/> (with no position known) places
    /// like <see cref="OverlayPreset.BottomCenter"/>.
    /// </summary>
    public static PixelRect Place(OverlayPreset preset, PixelRect workArea, int width, int height, int margin)
    {
        int left = preset switch
        {
            OverlayPreset.BottomLeft or OverlayPreset.TopLeft => workArea.Left + margin,
            OverlayPreset.BottomRight or OverlayPreset.TopRight => workArea.Right - margin - width,
            _ => workArea.Left + ((workArea.Width - width) / 2),
        };
        int top = preset switch
        {
            OverlayPreset.TopCenter or OverlayPreset.TopLeft or OverlayPreset.TopRight => workArea.Top + margin,
            OverlayPreset.Center => workArea.Top + ((workArea.Height - height) / 2),
            _ => workArea.Bottom - margin - height,
        };
        return OverlaySnap.Clamp(new PixelRect(left, top, width, height), workArea);
    }
}

/// <summary>Monitor lookups over a snapshot of the displays. Loops, no LINQ: called during drags.</summary>
public static class OverlayMonitors
{
    /// <summary>The primary monitor, or the first one when none is flagged.</summary>
    /// <exception cref="ArgumentException"><paramref name="monitors"/> is empty.</exception>
    public static OverlayMonitor Primary(IReadOnlyList<OverlayMonitor> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count == 0)
        {
            throw new ArgumentException("At least one monitor is required.", nameof(monitors));
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].IsPrimary)
            {
                return monitors[i];
            }
        }

        return monitors[0];
    }

    /// <summary>The monitor with <paramref name="id"/> (ignoring case), or <c>null</c>.</summary>
    public static OverlayMonitor? FindById(IReadOnlyList<OverlayMonitor> monitors, string? id)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            if (string.Equals(monitors[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return monitors[i];
            }
        }

        return null;
    }

    /// <summary>The monitor containing the point, else the nearest one (like <c>MONITOR_DEFAULTTONEAREST</c>).</summary>
    public static OverlayMonitor FromPoint(IReadOnlyList<OverlayMonitor> monitors, int x, int y)
    {
        OverlayMonitor nearest = Primary(monitors);
        long nearestDistance = long.MaxValue;
        for (int i = 0; i < monitors.Count; i++)
        {
            PixelRect bounds = monitors[i].Bounds;
            if (bounds.Contains(x, y))
            {
                return monitors[i];
            }

            long dx = x < bounds.Left ? bounds.Left - (long)x : x >= bounds.Right ? (long)x - bounds.Right + 1 : 0;
            long dy = y < bounds.Top ? bounds.Top - (long)y : y >= bounds.Bottom ? (long)y - bounds.Bottom + 1 : 0;
            long distance = (dx * dx) + (dy * dy);
            if (distance < nearestDistance)
            {
                nearest = monitors[i];
                nearestDistance = distance;
            }
        }

        return nearest;
    }
}

/// <summary>
/// Reads and writes the overlay position in <see cref="OverlaySettings"/>: a preset, or a dragged position remembered
/// per monitor id as the centre fraction of that monitor's work area (so it survives resolution and DPI changes).
/// If the remembered monitor is gone a dragged position goes bottom-centre on the primary monitor and a chosen preset
/// applies there; either way the remembered monitor is kept so the overlay returns to it when it is reconnected (SPEC §5.2).
/// </summary>
/// <remarks>Not thread-safe: the overlay window owns it on the UI thread. Persisting the settings is the owner's job.</remarks>
public sealed class OverlayPlacementStore(OverlaySettings settings)
{
    private readonly OverlaySettings _settings = settings ?? throw new ArgumentNullException(nameof(settings));

    /// <summary>
    /// Places a caption block of <paramref name="widthDips"/> × <paramref name="heightDips"/> (device-independent
    /// units, converted with the target monitor's DPI and capped to its work area).
    /// </summary>
    public OverlayPlacementResult Resolve(IReadOnlyList<OverlayMonitor> monitors, double widthDips, double heightDips)
    {
        CheckSize(widthDips, nameof(widthDips));
        CheckSize(heightDips, nameof(heightDips));
        OverlayMonitor primary = OverlayMonitors.Primary(monitors);

        OverlayMonitor? remembered = OverlayMonitors.FindById(monitors, _settings.MonitorId);
        bool fellBack = remembered is null && !string.IsNullOrEmpty(_settings.MonitorId);
        OverlayMonitor monitor = remembered ?? primary;

        PixelRect area = monitor.WorkArea;
        int width = Math.Min(DpiMath.ToPixels(widthDips, monitor.Dpi), area.Width);
        int height = Math.Min(DpiMath.ToPixels(heightDips, monitor.Dpi), area.Height);
        int margin = OverlayPresets.EdgeMarginPixels(monitor.Dpi);

        PixelRect rect;
        if (fellBack && _settings.Preset == OverlayPreset.Custom)
        {
            rect = OverlayPresets.Place(OverlayPreset.BottomCenter, area, width, height, margin);
        }
        else if (_settings.Preset == OverlayPreset.Custom
            && _settings.Placements.TryGetValue(monitor.Id, out OverlayPlacement? saved)
            && saved is not null)
        {
            int left = (int)Math.Round(area.Left + (saved.X * area.Width) - (width / 2.0), MidpointRounding.AwayFromZero);
            int top = (int)Math.Round(area.Top + (saved.Y * area.Height) - (height / 2.0), MidpointRounding.AwayFromZero);
            rect = OverlaySnap.Clamp(new PixelRect(left, top, width, height), area);
        }
        else
        {
            rect = OverlayPresets.Place(_settings.Preset, area, width, height, margin);
        }

        return new OverlayPlacementResult(monitor, rect, fellBack);
    }

    /// <summary>Remembers a dragged position on <paramref name="monitor"/> and switches to <see cref="OverlayPreset.Custom"/>.</summary>
    public void Save(OverlayMonitor monitor, PixelRect rect)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        PixelRect area = monitor.WorkArea;
        _settings.MonitorId = monitor.Id;
        _settings.Preset = OverlayPreset.Custom;
        _settings.Placements[monitor.Id] = new OverlayPlacement
        {
            X = Fraction(rect.CenterX - area.Left, area.Width),
            Y = Fraction(rect.CenterY - area.Top, area.Height),
        };
    }

    /// <summary>Chooses a preset; dragged positions stay stored for when <see cref="OverlayPreset.Custom"/> comes back.</summary>
    public void SetPreset(OverlayPreset preset) => _settings.Preset = preset;

    private static double Fraction(double offset, int size) =>
        size <= 0 ? 0.5 : Math.Clamp(offset / size, SettingsLimits.MinPlacement, SettingsLimits.MaxPlacement);

    private static void CheckSize(double value, string name)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(name, value, "Size must be a finite, non-negative number of device-independent units.");
        }
    }
}
