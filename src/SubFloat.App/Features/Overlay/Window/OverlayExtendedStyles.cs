namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// The overlay's extended window styles (SPEC §5.2, AC10): <c>WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE</c>
/// always, plus <c>WS_EX_TRANSPARENT</c> (click-through) when locked; never <c>WS_EX_APPWINDOW</c> (no taskbar button).
/// Pure flag maths so it is testable anywhere; the window applies it through <c>SetWindowLongPtr</c>.
/// </summary>
/// <remarks>
/// The namespace is <c>Windowing</c>, not <c>Window</c>, so code under <c>SubFloat.App.Features.Overlay</c> can keep
/// using the WPF <c>Window</c> type without a namespace clash.
/// </remarks>
public static class OverlayExtendedStyles
{
    public const long Topmost = 0x0000_0008;
    public const long Transparent = 0x0000_0020;
    public const long ToolWindow = 0x0000_0080;
    public const long AppWindow = 0x0004_0000;
    public const long Layered = 0x0008_0000;
    public const long NoActivate = 0x0800_0000;

    /// <summary>Bits present in every state.</summary>
    public const long Always = Layered | ToolWindow | NoActivate;

    /// <summary>Every bit this type decides; all other bits belong to the framework and are left untouched.</summary>
    public const long Managed = Always | Transparent | AppWindow;

    /// <summary>The managed bits for the given lock state.</summary>
    public static long Expected(bool locked) => locked ? Always | Transparent : Always;

    /// <summary><paramref name="current"/> with the managed bits set exactly for <paramref name="locked"/>.</summary>
    public static long Apply(long current, bool locked) => (current & ~Managed) | Expected(locked);

    /// <summary>Whether the managed bits of <paramref name="current"/> are exactly those for <paramref name="locked"/>.</summary>
    public static bool IsExact(long current, bool locked) => (current & Managed) == Expected(locked);
}
