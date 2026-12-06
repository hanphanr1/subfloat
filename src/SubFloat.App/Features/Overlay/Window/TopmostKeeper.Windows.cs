namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// Keeps the overlay above other always-on-top windows without a timer: when another application becomes the
/// foreground window (an out-of-context WinEvent, delivered through the UI thread's message loop), the overlay is put
/// back at the top of the topmost band once, without activation. Installed only while the overlay is shown.
/// </summary>
/// <remarks>Create, use and dispose on the UI thread: a WinEvent hook must be removed by the thread that set it.</remarks>
internal sealed class TopmostKeeper : IDisposable
{
    private const uint ReassertFlags =
        OverlayWindowMessages.SwpNoMove | OverlayWindowMessages.SwpNoSize
        | OverlayWindowMessages.SwpNoActivate | OverlayWindowMessages.SwpNoOwnerZOrder;

    private readonly nint _hwnd;
    private readonly OverlayNative.WinEventProc _callback;
    private nint _hook;
    private bool _reasserting;

    public TopmostKeeper(nint hwnd)
    {
        _hwnd = hwnd;
        _callback = OnForegroundChanged; // held in a field so the collector cannot free the native callback
    }

    public bool IsInstalled => _hook != 0;

    /// <summary>Hooks foreground changes; does nothing for a zero window handle.</summary>
    public void Install()
    {
        if (_hook != 0 || _hwnd == 0)
        {
            return;
        }

        _hook = OverlayNative.SetWinEventHook(
            OverlayNative.EventSystemForeground,
            OverlayNative.EventSystemForeground,
            0,
            _callback,
            0,
            0,
            OverlayNative.WinEventOutOfContext | OverlayNative.WinEventSkipOwnProcess);
        Reassert();
    }

    public void Uninstall()
    {
        nint hook = _hook;
        _hook = 0;
        if (hook != 0)
        {
            _ = OverlayNative.UnhookWinEvent(hook);
        }
    }

    public void Dispose() => Uninstall();

    /// <summary>Back to the top of the topmost band, without moving, resizing or activating.</summary>
    public void Reassert()
    {
        if (_hwnd != 0)
        {
            _ = OverlayNative.SetWindowPos(_hwnd, OverlayWindowMessages.HwndTopmost, 0, 0, 0, 0, ReassertFlags);
        }
    }

    private void OnForegroundChanged(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        // SetWindowPos dispatches sent messages synchronously, which can deliver another foreground event here.
        if (_hook == 0 || hwnd == _hwnd || _reasserting)
        {
            return;
        }

        _reasserting = true;
        try
        {
            Reassert();
        }
        finally
        {
            _reasserting = false;
        }
    }
}
