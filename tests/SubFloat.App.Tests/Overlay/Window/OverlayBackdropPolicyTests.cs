using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Windowing;

/// <summary>
/// Unit tests for <see cref="OverlayBackdropPolicy"/> and <see cref="OverlayBackdropApplier"/> covering Win11 Acrylic,
/// DWM fallback chain, layered WPF safety, Win10 fallback, High Contrast fallback, software/CI renderer fallback,
/// and clean teardown on mode switching.
/// </summary>
public sealed class OverlayBackdropPolicyTests
{
    [Fact]
    public void Win11_non_layered_hardware_accelerated_frosted_glass_selects_dwm_acrylic_with_rounded_corners()
    {
        var native = new FakeBackdropNative();
        var applier = new OverlayBackdropApplier(native);
        var win11NonLayered = new OverlayBackdropCapabilities(
            WindowsBuild: 22631,
            IsHighContrast: false,
            IsHardwareAccelerated: true,
            UsesPerPixelTransparency: false);

        OverlayBackdropDecision decision = applier.Apply(hwnd: 0x1234, OverlayBackgroundMode.FrostedGlass, win11NonLayered);

        Assert.Equal(OverlayBackdropSurface.DwmAcrylic, decision.Surface);
        Assert.True(decision.RequestRoundedCorners);
        Assert.Equal(OverlayBackdropPolicy.DwmCornerRound, native.LastCornerPreference);
        Assert.Equal(OverlayBackdropPolicy.DwmSystemBackdropAcrylic, native.LastSystemBackdrop);
        Assert.Equal(0, native.AcrylicAccentCalls);
    }

    [Fact]
    public void Win11_falls_back_to_composition_acrylic_then_visual_fallback_when_native_calls_fail()
    {
        var win11NonLayered = new OverlayBackdropCapabilities(22631, IsHighContrast: false, IsHardwareAccelerated: true, UsesPerPixelTransparency: false);

        // SystemBackdrop fails -> falls back to SetWindowCompositionAttribute Acrylic.
        var accentOnlyNative = new FakeBackdropNative { SystemBackdropSucceeds = false, AcrylicAccentSucceeds = true };
        var applier1 = new OverlayBackdropApplier(accentOnlyNative);
        OverlayBackdropDecision accentDecision = applier1.Apply(0x1234, OverlayBackgroundMode.FrostedGlass, win11NonLayered);
        Assert.Equal(OverlayBackdropSurface.DwmAcrylic, accentDecision.Surface);
        Assert.True(accentOnlyNative.LastAcrylicEnabled);

        // Both native APIs fail -> gracefully degrades to VisualFallback without throwing.
        var failingNative = new FakeBackdropNative { CornerSucceeds = false, SystemBackdropSucceeds = false, AcrylicAccentSucceeds = false };
        var applier2 = new OverlayBackdropApplier(failingNative);
        OverlayBackdropDecision fallbackDecision = applier2.Apply(0x1234, OverlayBackgroundMode.FrostedGlass, win11NonLayered);
        Assert.Equal(OverlayBackdropSurface.VisualFallback, fallbackDecision.Surface);
        Assert.False(fallbackDecision.RequestRoundedCorners);
    }

    [Theory]
    [InlineData(19045, false, true, false)] // Windows 10
    [InlineData(22631, true, true, false)]  // High Contrast on Windows 11
    [InlineData(22631, false, false, false)] // Software renderer / WARP (CI headless)
    [InlineData(22631, false, true, true)]  // WPF AllowsTransparency layered window
    public void Unsupported_environments_select_visual_fallback_without_calling_native_backdrop(
        int build,
        bool highContrast,
        bool hardwareAccelerated,
        bool perPixelTransparency)
    {
        var native = new FakeBackdropNative();
        var applier = new OverlayBackdropApplier(native);
        var caps = new OverlayBackdropCapabilities(build, highContrast, hardwareAccelerated, perPixelTransparency);

        OverlayBackdropDecision decision = applier.Apply(0x1234, OverlayBackgroundMode.FrostedGlass, caps);

        Assert.Equal(OverlayBackdropSurface.VisualFallback, decision.Surface);
        Assert.False(decision.RequestRoundedCorners);
        Assert.Equal(0, native.SystemBackdropCalls);
        Assert.Equal(0, native.AcrylicAccentCalls);
    }

    [Theory]
    [InlineData(OverlayBackgroundMode.None)]
    [InlineData(OverlayBackgroundMode.TranslucentDark)]
    public void Switching_out_of_frosted_glass_resets_previously_active_native_backdrop(OverlayBackgroundMode nextMode)
    {
        var native = new FakeBackdropNative();
        var applier = new OverlayBackdropApplier(native);
        var win11NonLayered = new OverlayBackdropCapabilities(22631, false, true, false);

        Assert.Equal(OverlayBackdropSurface.DwmAcrylic, applier.Apply(0x1234, OverlayBackgroundMode.FrostedGlass, win11NonLayered).Surface);

        OverlayBackdropDecision next = applier.Apply(0x1234, nextMode, win11NonLayered);

        Assert.Equal(OverlayBackdropSurface.None, next.Surface);
        Assert.Equal(OverlayBackdropPolicy.DwmSystemBackdropNone, native.LastSystemBackdrop);
        Assert.False(native.LastAcrylicEnabled);
    }

    private sealed class FakeBackdropNative : IOverlayBackdropNative
    {
        public bool CornerSucceeds { get; set; } = true;

        public bool SystemBackdropSucceeds { get; set; } = true;

        public bool AcrylicAccentSucceeds { get; set; } = true;

        public int LastCornerPreference { get; private set; }

        public int LastSystemBackdrop { get; private set; }

        public bool LastAcrylicEnabled { get; private set; }

        public int SystemBackdropCalls { get; private set; }

        public int AcrylicAccentCalls { get; private set; }

        public bool TrySetCornerPreference(nint hwnd, int preference)
        {
            LastCornerPreference = preference;
            return CornerSucceeds;
        }

        public bool TrySetSystemBackdrop(nint hwnd, int backdropType)
        {
            SystemBackdropCalls++;
            LastSystemBackdrop = backdropType;
            return SystemBackdropSucceeds;
        }

        public bool TrySetAcrylicAccent(nint hwnd, bool enable, uint gradientColor)
        {
            AcrylicAccentCalls++;
            LastAcrylicEnabled = enable;
            return AcrylicAccentSucceeds;
        }
    }
}
