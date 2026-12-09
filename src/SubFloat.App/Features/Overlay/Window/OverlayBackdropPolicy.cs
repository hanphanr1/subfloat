using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>Effective backdrop surface chosen for the overlay window.</summary>
public enum OverlayBackdropSurface
{
    /// <summary>No native DWM backdrop; standard WPF plate or transparent surface.</summary>
    None,

    /// <summary>Graceful WPF visual frosted-glass fallback (translucent frost tint + top inner highlight).</summary>
    VisualFallback,

    /// <summary>Native Windows 11 DWM Acrylic/Transient backdrop with rounded corners.</summary>
    DwmAcrylic,
}

/// <summary>Runtime capabilities consulted when deciding whether native Win11 DWM Acrylic is safe.</summary>
public readonly record struct OverlayBackdropCapabilities(
    int WindowsBuild,
    bool IsHighContrast,
    bool IsHardwareAccelerated,
    bool UsesPerPixelTransparency);

/// <summary>Result of evaluating the backdrop policy for a background mode.</summary>
public readonly record struct OverlayBackdropDecision(
    OverlayBackdropSurface Surface,
    bool RequestRoundedCorners);

/// <summary>Win32 DWM/Composition surface seam for deterministic unit testing without live HWNDs.</summary>
public interface IOverlayBackdropNative
{
    bool TrySetCornerPreference(nint hwnd, int preference);

    bool TrySetSystemBackdrop(nint hwnd, int backdropType);

    bool TrySetAcrylicAccent(nint hwnd, bool enable, uint gradientColor);
}

/// <summary>Applies or clears the overlay window's native backdrop surface safely.</summary>
public interface IOverlayBackdropApplier
{
    OverlayBackdropDecision Apply(nint hwnd, OverlayBackgroundMode mode, OverlayBackdropCapabilities capabilities);
}

/// <summary>
/// Pure decision rules for the overlay's FrostedGlass backdrop.
/// Protects WPF layered (<c>AllowsTransparency="True"</c>) windows, Windows 10, High Contrast, and software/headless
/// renderers from black-box or blur-leak artifacts while enabling Win11 DWM Acrylic wherever safely supported.
/// </summary>
public static class OverlayBackdropPolicy
{
    /// <summary>Windows 11 22H2 (build 22621) introduced <c>DWMWA_SYSTEMBACKDROP_TYPE</c>.</summary>
    public const int Windows11BackdropMinBuild = 22621;

    /// <summary><c>DWMWCP_ROUND</c> (2) for <c>DWMWA_WINDOW_CORNER_PREFERENCE</c>.</summary>
    public const int DwmCornerRound = 2;

    /// <summary><c>DWMSBT_NONE</c> (1) for <c>DWMWA_SYSTEMBACKDROP_TYPE</c>.</summary>
    public const int DwmSystemBackdropNone = 1;

    /// <summary><c>DWMSBT_TRANSIENTWINDOW</c> (3, Acrylic) for <c>DWMWA_SYSTEMBACKDROP_TYPE</c>.</summary>
    public const int DwmSystemBackdropAcrylic = 3;

    /// <summary>ABGR subtle dark frost tint (<c>#B018181E</c>) used if <c>SetWindowCompositionAttribute</c> Acrylic runs.</summary>
    public const uint DefaultAcrylicGradientColor = 0xB01E1818;

    public static OverlayBackdropDecision Decide(OverlayBackgroundMode mode, OverlayBackdropCapabilities capabilities)
    {
        if (mode != OverlayBackgroundMode.FrostedGlass)
        {
            return new OverlayBackdropDecision(OverlayBackdropSurface.None, RequestRoundedCorners: false);
        }

        if (capabilities.IsHighContrast)
        {
            return new OverlayBackdropDecision(OverlayBackdropSurface.VisualFallback, RequestRoundedCorners: false);
        }

        // Layered per-pixel transparency (WPF AllowsTransparency="True") spans the transparent hover-bar row too;
        // DWM system backdrops require non-layered HwndTargets, so layered windows use the sleek visual frost layer.
        if (capabilities.WindowsBuild >= Windows11BackdropMinBuild
            && capabilities.IsHardwareAccelerated
            && !capabilities.UsesPerPixelTransparency)
        {
            return new OverlayBackdropDecision(OverlayBackdropSurface.DwmAcrylic, RequestRoundedCorners: true);
        }

        return new OverlayBackdropDecision(OverlayBackdropSurface.VisualFallback, RequestRoundedCorners: false);
    }
}

/// <summary>
/// Safe native backdrop coordinator that applies Win11 DWM Acrylic when <see cref="OverlayBackdropPolicy"/> approves
/// and degrades cleanly to <see cref="OverlayBackdropSurface.VisualFallback"/> on any Win32 failure (never throws).
/// </summary>
public sealed class OverlayBackdropApplier : IOverlayBackdropApplier
{
    private readonly IOverlayBackdropNative _native;
    private bool _nativeActive;

    public OverlayBackdropApplier(IOverlayBackdropNative native) =>
        _native = native ?? throw new ArgumentNullException(nameof(native));

    public OverlayBackdropDecision Apply(nint hwnd, OverlayBackgroundMode mode, OverlayBackdropCapabilities capabilities)
    {
        OverlayBackdropDecision planned = OverlayBackdropPolicy.Decide(mode, capabilities);
        if (hwnd == 0)
        {
            return planned.Surface == OverlayBackdropSurface.DwmAcrylic
                ? new OverlayBackdropDecision(OverlayBackdropSurface.VisualFallback, RequestRoundedCorners: false)
                : planned;
        }

        if (planned.Surface != OverlayBackdropSurface.DwmAcrylic)
        {
            if (_nativeActive)
            {
                _ = _native.TrySetSystemBackdrop(hwnd, OverlayBackdropPolicy.DwmSystemBackdropNone);
                _ = _native.TrySetAcrylicAccent(hwnd, enable: false, gradientColor: 0);
                _nativeActive = false;
            }

            return planned;
        }

        bool rounded = _native.TrySetCornerPreference(hwnd, OverlayBackdropPolicy.DwmCornerRound);
        if (_native.TrySetSystemBackdrop(hwnd, OverlayBackdropPolicy.DwmSystemBackdropAcrylic))
        {
            _nativeActive = true;
            return new OverlayBackdropDecision(OverlayBackdropSurface.DwmAcrylic, RequestRoundedCorners: rounded);
        }

        if (_native.TrySetAcrylicAccent(hwnd, enable: true, OverlayBackdropPolicy.DefaultAcrylicGradientColor))
        {
            _nativeActive = true;
            return new OverlayBackdropDecision(OverlayBackdropSurface.DwmAcrylic, RequestRoundedCorners: rounded);
        }

        _nativeActive = false;
        return new OverlayBackdropDecision(OverlayBackdropSurface.VisualFallback, RequestRoundedCorners: false);
    }
}
