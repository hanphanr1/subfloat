using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SubFloat.App.Design;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// The caption overlay window (SPEC §5.2): layered, tool window, never activated, topmost, click-through when locked.
/// Unlocked it shows a dashed frame, corner grips and a small bar with a lock button; it drags from anywhere and snaps
/// to the work-area edges and centre. Presets (<see cref="ApplyPreset"/>) are the non-drag way to place it.
/// </summary>
/// <remarks>
/// <para>
/// Sized to the caption block: the width is <see cref="CaptionWidthDips"/> (capped to the work area), the height comes
/// from the content. Placement is in device pixels through <c>SetWindowPos</c>, so it is exact on every monitor of a
/// Per-Monitor-V2 setup.
/// </para>
/// <para>
/// No timers. The window procedure hook refuses mouse activation, keeps position changes non-activating and in the
/// topmost band, enforces the extended styles, and places the window again on display, work-area and DPI changes. A
/// foreground WinEvent hook (<see cref="TopmostKeeper"/>) re-asserts topmost while shown. Hooks are removed on close.
/// </para>
/// <para>
/// The window mutates <see cref="Settings"/> (lock state, preset, per-monitor position) and raises
/// <see cref="LockChanged"/> / <see cref="PlacementChanged"/>; saving the settings file is the owner's job. UI thread only.
/// </para>
/// </remarks>
public partial class OverlayWindow
{
    public const double DefaultCaptionWidthDips = 960;

    private const uint MoveFlags =
        OverlayWindowMessages.SwpNoSize | OverlayWindowMessages.SwpNoZOrder
        | OverlayWindowMessages.SwpNoActivate | OverlayWindowMessages.SwpNoOwnerZOrder;

    private const uint MoveAndSizeFlags =
        OverlayWindowMessages.SwpNoZOrder | OverlayWindowMessages.SwpNoActivate | OverlayWindowMessages.SwpNoOwnerZOrder;

    private const uint FrameChangedFlags =
        OverlayWindowMessages.SwpNoMove | OverlayWindowMessages.SwpNoSize | OverlayWindowMessages.SwpNoZOrder
        | OverlayWindowMessages.SwpNoActivate | OverlayWindowMessages.SwpNoOwnerZOrder | OverlayWindowMessages.SwpFrameChanged;

    private static readonly int WindowPosInsertAfterOffset = IntPtr.Size;
    private static readonly int WindowPosFlagsOffset = (IntPtr.Size * 2) + 16;
    private const int StyleStructNewOffset = 4;

    private readonly OverlayLockState _lock;
    private readonly OverlayPlacementStore _store;
    private readonly HwndSourceHook _hook;
    private readonly Action _queuedReposition;
    private IReadOnlyList<OverlayMonitor> _monitors = [];
    private HwndSource? _source;
    private TopmostKeeper? _topmost;
    private nint _hwnd;
    private bool _repositionQueued;
    private bool _repositionDeferred;
    private double _captionWidthDips = DefaultCaptionWidthDips;

    private DragMode _drag;
    private OverlayNative.Point _dragCursor;
    private PixelRect _dragStart;
    private uint _dragStartDpi;

    public OverlayWindow(OverlaySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings;
        _lock = new OverlayLockState(settings);
        _store = new OverlayPlacementStore(settings);
        _hook = WndProc;
        _queuedReposition = RunQueuedReposition;

        InitializeComponent();
        Width = _captionWidthDips;
        ApplyChrome(_lock.Locked);

        _lock.Changed += OnLockChanged;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SizeChanged += OnSizeChanged;
        DpiChanged += OnDpiChanged;
        Closed += OnClosed;
        Root.MouseLeftButtonDown += OnRootMouseLeftButtonDown;
        GripTopLeft.MouseLeftButtonDown += OnLeftGripMouseLeftButtonDown;
        GripBottomLeft.MouseLeftButtonDown += OnLeftGripMouseLeftButtonDown;
        GripTopRight.MouseLeftButtonDown += OnRightGripMouseLeftButtonDown;
        GripBottomRight.MouseLeftButtonDown += OnRightGripMouseLeftButtonDown;
    }

    private enum DragMode
    {
        None,
        Move,
        ResizeLeft,
        ResizeRight,
    }

    /// <summary>Raised with the new state after the lock changed (button, hotkey or <see cref="SetLocked"/>).</summary>
    public event EventHandler<bool>? LockChanged;

    /// <summary>Raised after a drag or resize ended at a new position; <see cref="Settings"/> holds it, ready to save.</summary>
    public event EventHandler? PlacementChanged;

    public OverlaySettings Settings { get; }

    /// <summary>The native window handle, or 0 before the window is first shown and after it is closed.</summary>
    public nint Handle => _hwnd;

    public bool IsLocked => _lock.Locked;

    /// <summary>The last placement applied, for diagnostics and tests.</summary>
    public OverlayPlacementResult? LastPlacement { get; private set; }

    /// <summary>The caption block (filled by the caption renderer).</summary>
    public object? CaptionContent
    {
        get => CaptionHost.Content;
        set => CaptionHost.Content = value;
    }

    /// <summary>Localised hint on the unlocked bar ("Kéo để di chuyển").</summary>
    public string? DragHintText
    {
        get => DragHint.Text;
        set => DragHint.Text = value;
    }

    /// <summary>Localised accessible name and tooltip of the lock button.</summary>
    public string? LockButtonLabel
    {
        get => AutomationProperties.GetName(LockButton);
        set
        {
            AutomationProperties.SetName(LockButton, value ?? string.Empty);
            LockButton.ToolTip = value;
        }
    }

    /// <summary>Width of the caption block in device-independent units; the corner grips change it.</summary>
    public double CaptionWidthDips
    {
        get => _captionWidthDips;
        set
        {
            if (!double.IsFinite(value) || value < OverlayDrag.MinWidthDips)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"Width must be at least {OverlayDrag.MinWidthDips}.");
            }

            _captionWidthDips = value;
            Width = value;
            QueueReposition();
        }
    }

    public void SetLocked(bool locked) => _lock.Set(locked);

    /// <returns>The new lock state.</returns>
    public bool ToggleLock() => _lock.Toggle();

    /// <summary>Moves the overlay to a preset position (the non-drag path) on its current monitor.</summary>
    public void ApplyPreset(OverlayPreset preset)
    {
        _store.SetPreset(preset);
        Reposition();
    }

    /// <summary>Shows the overlay without activating it and starts keeping it on top.</summary>
    public void ShowOverlay()
    {
        bool created = _hwnd != 0;
        Show(); // the first Show creates the handle, and OnSourceInitialized places the window
        _topmost?.Install();
        if (created)
        {
            Reposition();
        }
    }

    /// <summary>Hides the overlay and stops the topmost hook; the window and its handle are kept for the next show.</summary>
    public void HideOverlay()
    {
        EndDrag(save: true);
        _topmost?.Uninstall();
        Hide();
    }

    /// <summary>Places the window from the settings on the current displays.</summary>
    public void Reposition()
    {
        if (_hwnd == 0)
        {
            return;
        }

        if (_drag != DragMode.None)
        {
            _repositionDeferred = true; // the drag owns the position; EndDrag places the window once it is over
            return;
        }

        _repositionDeferred = false;
        _monitors = OverlayMonitorSource.Snapshot();
        if (_monitors.Count == 0)
        {
            return;
        }

        OverlayPlacementResult placement = _store.Resolve(_monitors, _captionWidthDips, CurrentHeightDips());
        LastPlacement = placement;
        CapWidthTo(placement.Monitor);
        _ = OverlayNative.SetWindowPos(_hwnd, 0, placement.Rect.Left, placement.Rect.Top, 0, 0, MoveFlags);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag == DragMode.None || !OverlayNative.GetCursorPos(out OverlayNative.Point cursor))
        {
            return;
        }

        int dx = cursor.X - _dragCursor.X;
        int dy = cursor.Y - _dragCursor.Y;
        if (_drag == DragMode.Move)
        {
            // The monitor under the cursor decides the window's DPI size, snapping and clamping (Per-Monitor-V2).
            OverlayMonitor monitor = OverlayMonitors.FromPoint(_monitors, cursor.X, cursor.Y);
            PixelRect moved = OverlayDrag.MoveWithCursor(
                _dragStart, _dragStartDpi, _dragCursor.X, _dragCursor.Y, cursor.X, cursor.Y, monitor);
            _ = OverlayNative.SetWindowPos(_hwnd, 0, moved.Left, moved.Top, 0, 0, MoveFlags);
            return;
        }

        OverlayMonitor home = OverlayMonitors.FromPoint(_monitors, (int)_dragStart.CenterX, (int)_dragStart.CenterY);
        ResizeEdge edge = _drag == DragMode.ResizeLeft ? ResizeEdge.Left : ResizeEdge.Right;
        PixelRect resized = OverlayDrag.Resize(
            _dragStart, dx, edge, DpiMath.ToPixels(OverlayDrag.MinWidthDips, home.Dpi), home.WorkArea);
        _captionWidthDips = resized.Width * DpiMath.BaseDpi / VisualTreeHelper.GetDpi(this).PixelsPerInchX;
        _ = OverlayNative.SetWindowPos(_hwnd, 0, resized.Left, resized.Top, resized.Width, resized.Height, MoveAndSizeFlags);
        Width = _captionWidthDips;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag(save: true);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndDrag(save: true);
    }

    private double CurrentHeightDips()
    {
        if (ActualHeight > 0)
        {
            return ActualHeight;
        }

        // Before the first layout pass (placing ahead of the first paint): measure the content at the caption width.
        Root.Measure(new Size(_captionWidthDips, double.PositiveInfinity));
        return Root.DesiredSize.Height;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(_hook);
        ApplyExtendedStyle();
        _topmost = new TopmostKeeper(_hwnd);
        Reposition(); // before the first paint, so the overlay never flashes at a default position
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (TryFindResource(DesignTokenKeys.Radii.Card) is CornerRadius radius)
        {
            UnlockedFrame.RadiusX = radius.TopLeft;
            UnlockedFrame.RadiusY = radius.TopLeft;
            UnlockedHitBacking.RadiusX = radius.TopLeft;
            UnlockedHitBacking.RadiusY = radius.TopLeft;
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => QueueReposition();

    private void OnDpiChanged(object? sender, DpiChangedEventArgs e) => QueueReposition();

    private void OnClosed(object? sender, EventArgs e)
    {
        _drag = DragMode.None;
        _topmost?.Dispose();
        _topmost = null;
        _source?.RemoveHook(_hook);
        _source = null;
        _hwnd = 0;
        _lock.Changed -= OnLockChanged;
    }

    private void OnLockChanged(object? sender, bool locked)
    {
        if (locked)
        {
            EndDrag(save: true);
        }

        ApplyChrome(locked);
        ApplyExtendedStyle();
        LockChanged?.Invoke(this, locked);
    }

    private void OnLockButtonClick(object sender, RoutedEventArgs e) => _lock.Set(true);

    private void OnRootMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => BeginDrag(DragMode.Move, e);

    private void OnLeftGripMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => BeginDrag(DragMode.ResizeLeft, e);

    private void OnRightGripMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => BeginDrag(DragMode.ResizeRight, e);

    private void BeginDrag(DragMode mode, MouseButtonEventArgs e)
    {
        if (_lock.Locked || _hwnd == 0 || _drag != DragMode.None
            || !OverlayNative.GetCursorPos(out _dragCursor) || !OverlayNative.GetWindowRect(_hwnd, out OverlayNative.Rect rect))
        {
            return;
        }

        _monitors = OverlayMonitorSource.Snapshot();
        if (_monitors.Count == 0)
        {
            return;
        }

        _dragStart = rect.ToPixelRect();
        _dragStartDpi = (uint)Math.Round(VisualTreeHelper.GetDpi(this).PixelsPerInchX);
        _drag = mode;
        e.Handled = true;
        _ = CaptureMouse();
    }

    private void EndDrag(bool save)
    {
        if (_drag == DragMode.None)
        {
            return;
        }

        _drag = DragMode.None;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture(); // re-enters through OnLostMouseCapture, which now returns at once
        }

        if (save && _hwnd != 0 && OverlayNative.GetWindowRect(_hwnd, out OverlayNative.Rect rect))
        {
            PixelRect final = rect.ToPixelRect();
            if (final != _dragStart) // otherwise a click, not a move: keep the preset
            {
                OverlayMonitor destination = OverlayMonitors.FromPoint(_monitors, (int)final.CenterX, (int)final.CenterY);
                _store.Save(destination, final);
                CapWidthTo(destination);
                PlacementChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        if (_repositionDeferred)
        {
            QueueReposition(); // a display or DPI change arrived during the drag
        }
    }

    /// <summary>Never wider than the work area: a narrow screen gets a narrower caption block, not an off-screen one.</summary>
    private void CapWidthTo(OverlayMonitor monitor)
    {
        double maxWidth = DpiMath.ToDips(monitor.WorkArea.Width, monitor.Dpi);
        if (MaxWidth != maxWidth)
        {
            MaxWidth = maxWidth; // re-layout raises SizeChanged, which places the window again with its final size
        }
    }

    private void ApplyChrome(bool locked)
    {
        Visibility chrome = locked ? Visibility.Hidden : Visibility.Visible;
        UnlockedBar.Visibility = chrome;
        UnlockedFrame.Visibility = chrome;
        UnlockedHitBacking.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        GripTopLeft.Visibility = chrome;
        GripTopRight.Visibility = chrome;
        GripBottomLeft.Visibility = chrome;
        GripBottomRight.Visibility = chrome;
    }

    private void ApplyExtendedStyle()
    {
        if (_hwnd != 0)
        {
            OverlayNative.SetExtendedStyle(_hwnd, OverlayExtendedStyles.Apply(OverlayNative.GetExtendedStyle(_hwnd), _lock.Locked));

            // Some extended styles are cached until the frame is recalculated.
            _ = OverlayNative.SetWindowPos(_hwnd, 0, 0, 0, 0, 0, FrameChangedFlags);
        }
    }

    private void QueueReposition()
    {
        if (_hwnd == 0 || _repositionQueued)
        {
            return;
        }

        _repositionQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, _queuedReposition);
    }

    private void RunQueuedReposition()
    {
        _repositionQueued = false;
        Reposition();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case OverlayWindowMessages.MouseActivate:
                handled = true;
                return OverlayWindowMessages.MouseActivateNoActivate;

            case OverlayWindowMessages.WindowPosChanging when lParam != 0:
                nint insertAfter = Marshal.ReadIntPtr(lParam, WindowPosInsertAfterOffset);
                uint flags = unchecked((uint)Marshal.ReadInt32(lParam, WindowPosFlagsOffset));
                if (OverlayWindowMessages.KeepTopmostAndInactive(ref insertAfter, ref flags))
                {
                    Marshal.WriteIntPtr(lParam, WindowPosInsertAfterOffset, insertAfter);
                    Marshal.WriteInt32(lParam, WindowPosFlagsOffset, unchecked((int)flags));
                }

                break;

            case OverlayWindowMessages.StyleChanging when OverlayWindowMessages.IsExtendedStyleIndex(wParam) && lParam != 0:
                uint requested = unchecked((uint)Marshal.ReadInt32(lParam, StyleStructNewOffset));
                long corrected = OverlayWindowMessages.CorrectExtendedStyle(requested, _lock.Locked);
                if (corrected != requested)
                {
                    Marshal.WriteInt32(lParam, StyleStructNewOffset, unchecked((int)(uint)corrected));
                }

                break;

            default:
                if (OverlayWindowMessages.RequiresReplacement(msg, wParam))
                {
                    QueueReposition();
                }

                break;
        }

        return 0;
    }
}
