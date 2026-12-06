namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// The window-message rules of the overlay, as pure functions over Win32 values. The window procedure hook applies
/// them; nothing here polls. Together they keep the overlay in the topmost band without a timer and make sure it is
/// never activated, by a click or by a position change.
/// </summary>
public static class OverlayWindowMessages
{
    public const int SettingChange = 0x001A;
    public const int MouseActivate = 0x0021;
    public const int WindowPosChanging = 0x0046;
    public const int StyleChanging = 0x007C;
    public const int DisplayChange = 0x007E;

    /// <summary><c>MA_NOACTIVATE</c>: the click is delivered, the window is not activated.</summary>
    public const int MouseActivateNoActivate = 3;

    /// <summary><c>SPI_SETWORKAREA</c>: the taskbar or a docked bar moved, so the work area changed.</summary>
    public const nint SpiSetWorkArea = 0x002F;

    public const int GwlExStyle = -20;

    public const nint HwndTop = 0;
    public const nint HwndBottom = 1;
    public const nint HwndTopmost = -1;
    public const nint HwndNoTopmost = -2;

    public const uint SwpNoSize = 0x0001;
    public const uint SwpNoMove = 0x0002;
    public const uint SwpNoZOrder = 0x0004;
    public const uint SwpNoActivate = 0x0010;
    public const uint SwpFrameChanged = 0x0020;
    public const uint SwpNoOwnerZOrder = 0x0200;

    /// <summary>
    /// For <c>WM_WINDOWPOSCHANGING</c>: adds <c>SWP_NOACTIVATE</c>, and when the z-order is changing, forces it into the
    /// topmost band (<c>HWND_TOPMOST</c>).
    /// </summary>
    /// <returns><c>true</c> when a value was changed and must be written back.</returns>
    public static bool KeepTopmostAndInactive(ref nint insertAfter, ref uint flags)
    {
        bool changed = false;
        if ((flags & SwpNoActivate) == 0)
        {
            flags |= SwpNoActivate;
            changed = true;
        }

        if ((flags & SwpNoZOrder) == 0 && insertAfter != HwndTopmost)
        {
            insertAfter = HwndTopmost;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Whether the <c>WPARAM</c> of <c>WM_STYLECHANGING</c> names <c>GWL_EXSTYLE</c>; only the low 32 bits count, so a
    /// zero-extended -20 on 64-bit matches too.
    /// </summary>
    public static bool IsExtendedStyleIndex(nint wParam) => unchecked((int)wParam) == GwlExStyle;

    /// <summary>For <c>WM_STYLECHANGING</c> on <c>GWL_EXSTYLE</c>: the requested style with the overlay bits enforced.</summary>
    public static long CorrectExtendedStyle(long requested, bool locked) => OverlayExtendedStyles.Apply(requested, locked);

    /// <summary>Whether a broadcast message means monitors or work areas changed and the overlay must be placed again.</summary>
    public static bool RequiresReplacement(int message, nint wParam) =>
        message == DisplayChange || (message == SettingChange && wParam == SpiSetWorkArea);
}
