using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Windowing;

/// <summary>Lock state round trips and the window-message rules that keep the overlay topmost and never active.</summary>
public sealed class OverlayLockAndMessageTests
{
    [Fact]
    public void Lock_state_reads_and_writes_the_settings()
    {
        var settings = new OverlaySettings();
        var state = new OverlayLockState(settings);

        Assert.True(state.Locked); // SPEC: default is locked (click-through)
        Assert.True(state.Set(false));
        Assert.False(settings.Locked);
        Assert.False(state.Set(false)); // no change, no event
    }

    [Fact]
    public void Lock_toggling_round_trips_and_raises_one_event_per_change()
    {
        var settings = new OverlaySettings { Locked = true };
        var state = new OverlayLockState(settings);
        List<bool> seen = [];
        state.Changed += (_, locked) => seen.Add(locked);

        Assert.False(state.Toggle());
        Assert.True(state.Toggle());
        state.Set(true);

        Assert.True(settings.Locked);
        Assert.Equal([false, true], seen);
        Assert.Equal(OverlayExtendedStyles.Expected(locked: true), OverlayExtendedStyles.Expected(state.Locked));
    }

    [Fact]
    public void Mouse_activation_is_always_refused()
    {
        Assert.Equal(0x0021, OverlayWindowMessages.MouseActivate);
        Assert.Equal(3, OverlayWindowMessages.MouseActivateNoActivate); // MA_NOACTIVATE
    }

    [Fact]
    public void Position_changes_never_activate_and_keep_the_topmost_band()
    {
        nint insertAfter = OverlayWindowMessages.HwndTop;
        uint flags = OverlayWindowMessages.SwpNoMove | OverlayWindowMessages.SwpNoSize;

        bool changed = OverlayWindowMessages.KeepTopmostAndInactive(ref insertAfter, ref flags);

        Assert.True(changed);
        Assert.Equal(OverlayWindowMessages.HwndTopmost, insertAfter);
        Assert.NotEqual(0u, flags & OverlayWindowMessages.SwpNoActivate);
        Assert.NotEqual(0u, flags & OverlayWindowMessages.SwpNoMove);
    }

    [Theory]
    [InlineData(-2)] // HWND_NOTOPMOST
    [InlineData(1)] // HWND_BOTTOM
    [InlineData(0x1234)] // behind another window
    public void Any_z_order_request_is_rewritten_to_topmost(long requested)
    {
        nint insertAfter = (nint)requested;
        uint flags = OverlayWindowMessages.SwpNoActivate;

        Assert.True(OverlayWindowMessages.KeepTopmostAndInactive(ref insertAfter, ref flags));
        Assert.Equal(OverlayWindowMessages.HwndTopmost, insertAfter);
    }

    [Fact]
    public void Requests_without_a_z_order_change_keep_their_insert_after_value()
    {
        nint insertAfter = 0x1234;
        uint flags = OverlayWindowMessages.SwpNoZOrder | OverlayWindowMessages.SwpNoActivate;

        Assert.False(OverlayWindowMessages.KeepTopmostAndInactive(ref insertAfter, ref flags));
        Assert.Equal((nint)0x1234, insertAfter);
        Assert.Equal(OverlayWindowMessages.SwpNoZOrder | OverlayWindowMessages.SwpNoActivate, flags);
    }

    [Fact]
    public void Already_topmost_and_inactive_requests_are_left_alone()
    {
        nint insertAfter = OverlayWindowMessages.HwndTopmost;
        uint flags = OverlayWindowMessages.SwpNoActivate;

        Assert.False(OverlayWindowMessages.KeepTopmostAndInactive(ref insertAfter, ref flags));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Style_change_requests_on_the_extended_style_are_corrected(bool locked)
    {
        long requested = OverlayExtendedStyles.AppWindow; // e.g. a framework toggling taskbar visibility

        long corrected = OverlayWindowMessages.CorrectExtendedStyle(requested, locked);

        Assert.True(OverlayExtendedStyles.IsExact(corrected, locked));
    }

    [Fact]
    public void Extended_style_index_matches_sign_and_zero_extended_wparam()
    {
        Assert.True(OverlayWindowMessages.IsExtendedStyleIndex(OverlayWindowMessages.GwlExStyle));
        Assert.True(OverlayWindowMessages.IsExtendedStyleIndex(unchecked((nint)0xFFFF_FFECu)));
        Assert.False(OverlayWindowMessages.IsExtendedStyleIndex(-16)); // GWL_STYLE
        Assert.False(OverlayWindowMessages.IsExtendedStyleIndex(0));
    }

    [Fact]
    public void Frame_changed_flag_is_the_win32_value()
    {
        Assert.Equal(0x0020u, OverlayWindowMessages.SwpFrameChanged);
    }

    [Fact]
    public void Display_and_work_area_changes_require_a_new_placement()
    {
        Assert.True(OverlayWindowMessages.RequiresReplacement(OverlayWindowMessages.DisplayChange, wParam: 0));
        Assert.True(OverlayWindowMessages.RequiresReplacement(OverlayWindowMessages.SettingChange, OverlayWindowMessages.SpiSetWorkArea));
        Assert.False(OverlayWindowMessages.RequiresReplacement(OverlayWindowMessages.SettingChange, wParam: 0x0072));
        Assert.False(OverlayWindowMessages.RequiresReplacement(OverlayWindowMessages.MouseActivate, wParam: 0));
    }
}
